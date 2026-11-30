using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using DshRemote.Core;

namespace DshRemote.App.ViewModels;

/// <summary>
/// App-wide interaction hub: one subscription to <see cref="IInteractionClient"/> for approvals and
/// questions, attributed to the session that produced them.
/// </summary>
/// <remarks>
/// The <c>$events</c> waterfall is process-wide (<c>agentId</c> is the session id), so the hub keeps a
/// per-session view: <see cref="ApprovalFor"/>/<see cref="QuestionFor"/> never fall back to another
/// session, <see cref="PendingGroups"/> feeds the cross-session inbox, and a request settled on the desktop
/// is removed immediately through <see cref="IInteractionCancellationClient"/>.
/// </remarks>
public sealed class InteractionHub : ObservableObject, IAsyncDisposable
{
    private static readonly TimeSpan ApprovalFallbackTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan QuestionFallbackTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ExpiredLinger = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ResolvedLinger = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DetailLookupCooldown = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DetailLookupTimeout = TimeSpan.FromSeconds(8);

    private readonly ObservableCollection<ApprovalViewModel> _approvals = new();
    private readonly ObservableCollection<QuestionViewModel> _questions = new();
    private readonly ObservableCollection<PendingSessionGroup> _pendingGroups = new();
    private readonly Dictionary<string, SessionSummary> _catalog = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _workspaceTitles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionSummary> _detailCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _detailAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolvedApprovalIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolvedQuestionIds = new(StringComparer.Ordinal);
    private readonly EventHandler _tickHandler;

    private IInteractionClient? _client;
    private IInteractionCancellationClient? _cancellationClient;
    private ISessionDetailClient? _detailClient;
    private CancellationTokenSource? _cts;
    private Task? _approvalLoop;
    private Task? _questionLoop;
    private bool _disposed;

    private string? _activeSessionId;
    private string _notice = string.Empty;
    private int _noticeVersion;

    public InteractionHub()
    {
        _tickHandler = (_, _) => OnTick();
        Ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        Ticker.Tick += _tickHandler;
    }

    /// <summary>All approvals, including ones already submitted (they linger briefly so the user sees the result).</summary>
    public ObservableCollection<ApprovalViewModel> Approvals => _approvals;

    /// <summary>All question batches, including ones already answered.</summary>
    public ObservableCollection<QuestionViewModel> Questions => _questions;

    /// <summary>Cross-session inbox: pending requests grouped by the session they belong to.</summary>
    public ObservableCollection<PendingSessionGroup> PendingGroups => _pendingGroups;

    public bool IsAttached => _client is not null;

    public bool HasPendingInteractions => PendingApprovalCount > 0 || PendingQuestionCount > 0;

    /// <summary>The session currently open in the chat page; used for "other sessions" counts and notifications.</summary>
    public string? ActiveSessionId
    {
        get => _activeSessionId;
        set
        {
            if (SetProperty(ref _activeSessionId, value))
            {
                RaiseInteractionStateChanged();
            }
        }
    }

    public int PendingApprovalCount => _approvals.Count(approval => approval.CanRespond);

    public int PendingQuestionCount => _questions.Count(question => !question.IsBusy);

    public string PendingBadgeText
    {
        get
        {
            var parts = new List<string>();
            if (PendingApprovalCount > 0)
            {
                parts.Add($"待审批 {PendingApprovalCount}");
            }

            if (PendingQuestionCount > 0)
            {
                parts.Add($"待回答 {PendingQuestionCount}");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>Transient in-app notice (request handled on the desktop, submit failed, …).</summary>
    public string Notice
    {
        get => _notice;
        private set
        {
            if (SetProperty(ref _notice, value))
            {
                OnPropertyChanged(nameof(HasNotice));
            }
        }
    }

    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

    public int NoticeVersion => _noticeVersion;

    internal DispatcherTimer Ticker { get; }

    /// <summary>Opens a session (wired by the shell; used by the inbox/cards and notification fallbacks).</summary>
    public Func<string, Task>? OpenSessionRequested { get; set; }

    /// <summary>Shows the session list with the pending inbox expanded (wired by the shell).</summary>
    public Func<Task>? ShowPendingInboxRequested { get; set; }

    public event EventHandler? InteractionStateChanged;

    /// <summary>Raised whenever the pending set or one of its session attributions changed.</summary>
    public event EventHandler? PendingChanged;

    /// <summary>Raised when a new approval request arrives (used for local notifications).</summary>
    public event EventHandler<ApprovalViewModel>? ApprovalReceived;

    /// <summary>Raised when a new question batch arrives (used for local notifications).</summary>
    public event EventHandler<QuestionViewModel>? QuestionReceived;

    public void Attach(IInteractionClient client)
    {
        if (ReferenceEquals(_client, client) && _cts is { IsCancellationRequested: false })
        {
            return;
        }

        Detach();
        _client = client;
        _detailClient = client as ISessionDetailClient;
        _cancellationClient = client as IInteractionCancellationClient;
        if (_cancellationClient is not null)
        {
            _cancellationClient.InteractionCancelled += OnInteractionCancelled;
        }

        _cts = new CancellationTokenSource();
        _approvalLoop = Task.Run(() => ApprovalLoopAsync(client, _cts.Token));
        _questionLoop = Task.Run(() => QuestionLoopAsync(client, _cts.Token));
        Ticker.Start();
        RaiseInteractionStateChanged();
    }

    public void Detach()
    {
        Ticker.Stop();
        if (_cancellationClient is not null)
        {
            _cancellationClient.InteractionCancelled -= OnInteractionCancelled;
            _cancellationClient = null;
        }

        _client = null;
        _detailClient = null;
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignored
        }

        _cts?.Dispose();
        _cts = null;
        _approvalLoop = null;
        _questionLoop = null;
        _approvals.Clear();
        _questions.Clear();
        _pendingGroups.Clear();
        _resolvedApprovalIds.Clear();
        _resolvedQuestionIds.Clear();
        _detailCache.Clear();
        _detailAttempts.Clear();
        Notice = string.Empty;
        RaiseInteractionStateChanged();
    }

    /// <summary>
    /// Refreshes the session attribution table. <paramref name="all"/> must include hidden subagent rows
    /// (the caller keeps them before filtering the list); <paramref name="workspaceTitleBySession"/> supplies
    /// the inbox's workspace line.
    /// </summary>
    public void UpdateSessionCatalog(
        IReadOnlyDictionary<string, SessionSummary> all,
        IReadOnlyDictionary<string, string?> workspaceTitleBySession)
    {
        _catalog.Clear();
        foreach (var pair in all)
        {
            _catalog[pair.Key] = pair.Value;
        }

        _workspaceTitles.Clear();
        foreach (var pair in workspaceTitleBySession)
        {
            _workspaceTitles[pair.Key] = pair.Value;
        }

        RefreshSessionInfos();
    }

    /// <summary>The approval belonging to <paramref name="sessionId"/>, or null. Never falls back to another session.</summary>
    public ApprovalViewModel? ApprovalFor(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        return _approvals.FirstOrDefault(approval =>
            approval.CanRespond &&
            string.Equals(approval.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
    }

    /// <summary>The question batch belonging to <paramref name="sessionId"/>, or null.</summary>
    public QuestionViewModel? QuestionFor(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        return _questions.FirstOrDefault(question =>
            !question.IsBusy &&
            string.Equals(question.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
    }

    public int PendingCountFor(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        return _approvals.Count(approval =>
                   approval.CanRespond &&
                   string.Equals(approval.Session.DisplaySessionId, sessionId, StringComparison.Ordinal))
               + _questions.Count(question =>
                   !question.IsBusy &&
                   string.Equals(question.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
    }

    public int PendingElsewhereCount(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        return _approvals.Count(approval =>
                   approval.CanRespond &&
                   !string.Equals(approval.Session.DisplaySessionId, sessionId, StringComparison.Ordinal))
               + _questions.Count(question =>
                   !question.IsBusy &&
                   !string.Equals(question.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
    }

    /// <summary>Short badge for a session row ("待审批" / "待回答" / "待审批 · 待回答"), or empty.</summary>
    public string PendingSummaryFor(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        var approvals = _approvals.Count(approval =>
            approval.CanRespond &&
            string.Equals(approval.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
        var questions = _questions.Count(question =>
            !question.IsBusy &&
            string.Equals(question.Session.DisplaySessionId, sessionId, StringComparison.Ordinal));
        return (approvals > 0, questions > 0) switch
        {
            (true, true) => "待审批 · 待回答",
            (true, false) => "待审批",
            (false, true) => "待回答",
            _ => string.Empty
        };
    }

    /// <summary>One-line description of pending requests outside the open session.</summary>
    public string DescribeElsewhere(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        var others = _pendingGroups
            .Where(group => !string.Equals(group.Session.DisplaySessionId, sessionId, StringComparison.Ordinal))
            .ToList();
        if (others.Count == 0)
        {
            return string.Empty;
        }

        var total = others.Sum(group => group.Count);
        var first = others[0];
        var detail = first.Approvals.Count > 0
            ? $"待审批 {first.Approvals[0].ToolName}"
            : $"待回答 {first.Questions.Count} 个问题";
        return total == 1
            ? $"其他会话有 1 个待处理 · 「{first.Session.Title}」{detail}"
            : $"其他会话有 {total} 个待处理 · 「{first.Session.Title}」{detail}";
    }

    /// <summary>
    /// Opens the only other pending session, or the session list with the inbox when several sessions are
    /// waiting (a single tap must never guess which one the user meant).
    /// </summary>
    public async Task OpenElsewhereAsync(string? sessionId)
    {
        var others = _pendingGroups
            .Where(group => !string.Equals(group.Session.DisplaySessionId, sessionId, StringComparison.Ordinal))
            .ToList();
        if (others.Count == 1)
        {
            await OpenSessionAsync(others[0].Session.DisplaySessionId).ConfigureAwait(true);
            return;
        }

        if (ShowPendingInboxRequested is not null)
        {
            await ShowPendingInboxRequested().ConfigureAwait(true);
        }
    }

    /// <summary>Opens a session through the shell callback; failures stay inside the shell.</summary>
    public async Task OpenSessionAsync(string sessionId)
    {
        var open = OpenSessionRequested;
        if (open is null || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        try
        {
            await open(sessionId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[InteractionHub] open session '{sessionId}' failed: {ex.Message}");
        }
    }

    /// <summary>Called by a session when its turn ends: any pending request for it was handled elsewhere.</summary>
    public void DismissForSession(string sessionId, string notice)
    {
        var removed = false;
        foreach (var approval in _approvals.Where(item => Matches(item.Session, sessionId)).ToList())
        {
            if (approval.IsSubmitted)
            {
                continue;
            }

            _resolvedApprovalIds.Add(approval.RequestId);
            approval.MarkExpired();
            _approvals.Remove(approval);
            removed = true;
        }

        foreach (var question in _questions.Where(item => Matches(item.Session, sessionId)).ToList())
        {
            if (question.IsBusy)
            {
                continue;
            }

            _resolvedQuestionIds.Add(question.RequestId);
            question.MarkExpired();
            _questions.Remove(question);
            removed = true;
        }

        if (removed)
        {
            RebuildGroups();
            RaiseInteractionStateChanged();
            ShowNotice(notice);
        }
    }

    internal async Task<bool> RespondApprovalAsync(ApprovalViewModel approval, DshApprovalOutcome outcome)
    {
        var client = _client;
        if (client is null)
        {
            return false;
        }

        try
        {
            await client.RespondApprovalAsync(approval.RequestId, outcome).ConfigureAwait(true);
            _resolvedApprovalIds.Add(approval.RequestId);
            approval.SetStatus(outcome == DshApprovalOutcome.Rejected ? "已拒绝" : "已允许一次");
            _ = RemoveApprovalAfterAsync(approval, ResolvedLinger);
            RebuildGroups();
            RaiseInteractionStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            approval.SetStatus("提交失败: " + ex.Message);
            ShowNotice("审批提交失败: " + ex.Message);
            return false;
        }
    }

    internal async Task<bool> RespondQuestionAsync(
        QuestionViewModel question,
        IReadOnlyList<DshQuestionAnswerItem> answers,
        bool cancelled)
    {
        var client = _client;
        if (client is null)
        {
            return false;
        }

        try
        {
            await client.RespondQuestionAsync(question.RequestId, answers, cancelled).ConfigureAwait(true);
            _resolvedQuestionIds.Add(question.RequestId);
            _ = RemoveQuestionAfterAsync(question, ResolvedLinger);
            RebuildGroups();
            RaiseInteractionStateChanged();
            return true;
        }
        catch (Exception ex)
        {
            question.SetStatus("提交失败: " + ex.Message);
            ShowNotice("回答提交失败: " + ex.Message);
            return false;
        }
    }

    // ---- $events subscriptions ------------------------------------------------------------------------

    private async Task ApprovalLoopAsync(IInteractionClient client, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var request in client.ApprovalsAsync(cancellationToken).ConfigureAwait(false))
            {
                Dispatcher.UIThread.Post(() => OnApproval(request));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowNotice("审批流已断开: " + ex.Message));
        }
    }

    private async Task QuestionLoopAsync(IInteractionClient client, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var request in client.QuestionsAsync(cancellationToken).ConfigureAwait(false))
            {
                Dispatcher.UIThread.Post(() => OnQuestion(request));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowNotice("问答流已断开: " + ex.Message));
        }
    }

    private void OnApproval(DshApprovalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId) ||
            _resolvedApprovalIds.Contains(request.RequestId) ||
            _approvals.Any(approval => approval.RequestId == request.RequestId))
        {
            return;
        }

        var approval = new ApprovalViewModel(request, this, Resolve(request.SessionId));
        _approvals.Add(approval);
        RebuildGroups();
        RaiseInteractionStateChanged();
        ApprovalReceived?.Invoke(this, approval);
        ShowNotice($"「{approval.SessionTitle}」的 {approval.ToolName} 需要审批");
        EnsureDetailLookup(request.SessionId);
    }

    private void OnQuestion(DshQuestionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId) ||
            _resolvedQuestionIds.Contains(request.RequestId) ||
            _questions.Any(question => question.RequestId == request.RequestId))
        {
            return;
        }

        var question = new QuestionViewModel(request, this, Resolve(request.SessionId));
        _questions.Add(question);
        RebuildGroups();
        RaiseInteractionStateChanged();
        QuestionReceived?.Invoke(this, question);
        ShowNotice($"「{question.SessionTitle}」有问题需要你回答");
        EnsureDetailLookup(request.SessionId);
    }

    private void OnInteractionCancelled(object? sender, string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || _disposed)
        {
            return;
        }

        // Raised on the $events pump thread; all collections below belong to the UI thread.
        Dispatcher.UIThread.Post(() => CancelOnUi(requestId));
    }

    private void CancelOnUi(string requestId)
    {
        if (_disposed)
        {
            return;
        }

        var removed = false;
        var approval = _approvals.FirstOrDefault(item => item.RequestId == requestId);
        if (approval is not null)
        {
            _resolvedApprovalIds.Add(requestId);
            approval.MarkCancelled();
            _approvals.Remove(approval);
            removed = true;
        }

        var question = _questions.FirstOrDefault(item => item.RequestId == requestId);
        if (question is not null)
        {
            _resolvedQuestionIds.Add(requestId);
            question.MarkCancelled();
            _questions.Remove(question);
            removed = true;
        }

        if (removed)
        {
            RebuildGroups();
            RaiseInteractionStateChanged();
            ShowNotice("该请求已在桌面处理");
        }
    }

    // ---- session attribution --------------------------------------------------------------------------

    private InteractionSessionInfo Resolve(string ownerSessionId)
        => InteractionSessionResolver.Resolve(ownerSessionId, Lookup, WorkspaceTitle);

    private SessionSummary? Lookup(string sessionId)
        => _catalog.TryGetValue(sessionId, out var summary)
            ? summary
            : _detailCache.GetValueOrDefault(sessionId);

    private string? WorkspaceTitle(string sessionId) => _workspaceTitles.GetValueOrDefault(sessionId);

    private void RefreshSessionInfos()
    {
        foreach (var approval in _approvals)
        {
            approval.UpdateSession(Resolve(approval.OwnerSessionId));
        }

        foreach (var question in _questions)
        {
            question.UpdateSession(Resolve(question.OwnerSessionId));
        }

        RebuildGroups();
        RaiseInteractionStateChanged();
    }

    /// <summary>
    /// Best-effort lookup for an <c>agentId</c> the list does not know (a subagent hidden by the compact
    /// endpoint). Runs once per id per minute; the request stays answerable while it is in flight.
    /// </summary>
    private void EnsureDetailLookup(string ownerSessionId)
    {
        if (_detailClient is null || string.IsNullOrWhiteSpace(ownerSessionId) ||
            _catalog.ContainsKey(ownerSessionId) || _detailCache.ContainsKey(ownerSessionId))
        {
            return;
        }

        var now = DateTimeOffset.Now;
        if (_detailAttempts.TryGetValue(ownerSessionId, out var attemptedAt) &&
            now - attemptedAt < DetailLookupCooldown)
        {
            return;
        }

        _detailAttempts[ownerSessionId] = now;
        _ = LookupDetailAsync(ownerSessionId);
    }

    private async Task LookupDetailAsync(string ownerSessionId)
    {
        var client = _detailClient;
        if (client is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(DetailLookupTimeout);
            var summary = await client.GetSessionSummaryAsync(ownerSessionId, cts.Token).ConfigureAwait(false);
            if (summary is null || !ReferenceEquals(client, _detailClient))
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed)
                {
                    return;
                }

                _detailCache[summary.SessionId] = summary;
                RefreshSessionInfos();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[InteractionHub] session detail lookup '{ownerSessionId}' failed: {ex.Message}");
        }
    }

    private static bool Matches(InteractionSessionInfo session, string sessionId)
        => string.Equals(session.DisplaySessionId, sessionId, StringComparison.Ordinal) ||
           string.Equals(session.OwnerSessionId, sessionId, StringComparison.Ordinal);

    // ---- pending inbox --------------------------------------------------------------------------------

    private readonly record struct PendingEntry(
        InteractionSessionInfo Session,
        DateTimeOffset At,
        ApprovalViewModel? Approval,
        QuestionViewModel? Question);

    private void RebuildGroups()
    {
        _pendingGroups.Clear();
        var entries = new List<PendingEntry>(_approvals.Count + _questions.Count);
        foreach (var approval in _approvals.Where(item => item.CanRespond))
        {
            entries.Add(new PendingEntry(approval.Session, approval.ReceivedAt, approval, null));
        }

        foreach (var question in _questions.Where(item => !item.IsBusy))
        {
            entries.Add(new PendingEntry(question.Session, question.ReceivedAt, null, question));
        }

        entries.Sort((left, right) => left.At.CompareTo(right.At));
        var groups = new Dictionary<string, PendingSessionGroup>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!groups.TryGetValue(entry.Session.DisplaySessionId, out var group))
            {
                group = new PendingSessionGroup(entry.Session, entry.At);
                groups[entry.Session.DisplaySessionId] = group;
                _pendingGroups.Add(group);
            }

            if (entry.Approval is not null)
            {
                group.Approvals.Add(entry.Approval);
            }

            if (entry.Question is not null)
            {
                group.Questions.Add(entry.Question);
            }
        }
    }

    // ---- timers / removal -----------------------------------------------------------------------------

    private void OnTick()
    {
        var now = DateTimeOffset.Now;
        var dirty = false;
        foreach (var approval in _approvals.ToList())
        {
            if (approval.IsSubmitted || approval.IsExpired)
            {
                continue;
            }

            approval.RefreshCountdown();
            if (now >= approval.ExpiresAt)
            {
                _resolvedApprovalIds.Add(approval.RequestId);
                approval.MarkExpired();
                _ = RemoveApprovalAfterAsync(approval, ExpiredLinger);
                dirty = true;
            }
        }

        foreach (var question in _questions.ToList())
        {
            if (question.IsBusy)
            {
                continue;
            }

            if (now >= question.ExpiresAt)
            {
                _resolvedQuestionIds.Add(question.RequestId);
                question.MarkExpired();
                _ = RemoveQuestionAfterAsync(question, ExpiredLinger);
                dirty = true;
            }
        }

        if (dirty)
        {
            RebuildGroups();
            RaiseInteractionStateChanged();
        }
    }

    private async Task RemoveApprovalAfterAsync(ApprovalViewModel approval, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(true);
        Dispatcher.UIThread.Post(() => RemoveApproval(approval));
    }

    private async Task RemoveQuestionAfterAsync(QuestionViewModel question, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(true);
        Dispatcher.UIThread.Post(() => RemoveQuestion(question));
    }

    private void RemoveApproval(ApprovalViewModel approval)
    {
        if (_approvals.Remove(approval))
        {
            RebuildGroups();
            RaiseInteractionStateChanged();
        }
    }

    private void RemoveQuestion(QuestionViewModel question)
    {
        if (_questions.Remove(question))
        {
            RebuildGroups();
            RaiseInteractionStateChanged();
        }
    }

    private void ShowNotice(string message)
    {
        Notice = message;
        _noticeVersion++;
        OnPropertyChanged(nameof(NoticeVersion));
        var version = _noticeVersion;
        _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (version == _noticeVersion)
            {
                Notice = string.Empty;
            }
        }), TaskScheduler.Default);
    }

    private void RaiseInteractionStateChanged()
    {
        Raise(
            nameof(HasPendingInteractions),
            nameof(PendingApprovalCount),
            nameof(PendingQuestionCount),
            nameof(PendingBadgeText),
            nameof(IsAttached),
            nameof(ActiveSessionId));
        InteractionStateChanged?.Invoke(this, EventArgs.Empty);
        PendingChanged?.Invoke(this, EventArgs.Empty);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        Detach();
        Ticker.Tick -= _tickHandler;
        return ValueTask.CompletedTask;
    }
}

/// <summary>One session's pending approvals/questions, rendered as a row group in the inbox.</summary>
public sealed class PendingSessionGroup
{
    internal PendingSessionGroup(InteractionSessionInfo session, DateTimeOffset firstReceivedAt)
    {
        Session = session;
        FirstReceivedAt = firstReceivedAt;
    }

    public InteractionSessionInfo Session { get; }

    public DateTimeOffset FirstReceivedAt { get; }

    public ObservableCollection<ApprovalViewModel> Approvals { get; } = new();

    public ObservableCollection<QuestionViewModel> Questions { get; } = new();

    public int Count => Approvals.Count + Questions.Count;

    public bool HasApprovals => Approvals.Count > 0;

    public bool HasQuestions => Questions.Count > 0;

    public string CountText => Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public string WorkspaceText => Session.WorkspaceTitle ?? string.Empty;

    public bool HasWorkspace => Session.HasWorkspace;
}
