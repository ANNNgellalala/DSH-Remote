using System.Globalization;
using System.Windows.Input;
using Arc.Avalonia.Controls;
using Arc.Avalonia.Media.Controls;
using DshRemote.App.Services;
using DshRemote.Core;

namespace DshRemote.App.ViewModels;

/// <summary>
/// One row of the session list: a projection of <see cref="SessionSummary"/> plus the local
/// <see cref="SessionAttentionState"/> that drives the row's status marker.
/// </summary>
public sealed class SessionListViewModel : ObservableObject
{
    private readonly ICommand? _archiveCommand;
    private readonly ICommand? _unarchiveCommand;
    private SessionSummary _summary;
    private SessionAttentionState _state = SessionAttentionState.Idle;
    private string _pendingText = string.Empty;
    private string? _workspacePath;
    private DshWorktree? _worktree;

    public SessionListViewModel(
        SessionSummary summary,
        ICommand openCommand,
        ICommand? archiveCommand = null,
        ICommand? unarchiveCommand = null,
        bool isArchived = false)
    {
        _summary = summary;
        _archiveCommand = archiveCommand;
        _unarchiveCommand = unarchiveCommand;
        OpenCommand = openCommand;
        IsArchived = isArchived;
        SwipeActions = archiveCommand is null
            ? null
            : new List<ArcSwipeAction>
            {
                new("归档", "archive", ArcSwipeActionTone.Danger, () => archiveCommand.Execute(this))
            };
    }

    public ICommand OpenCommand { get; }

    public ICommand? UnarchiveCommand => _unarchiveCommand;

    /// <summary>Archive action for the row's revealed swipe button (null when archiving is unavailable).</summary>
    public ICommand? ArchiveCommand => _archiveCommand;

    public bool CanArchive => _archiveCommand is not null && !IsArchived;

    public bool IsArchived { get; }

    /// <summary>
    /// Left-swipe actions for the list row (archive); null for archived rows. Bound to
    /// <c>ArcSwipeActions.Trailing</c> — the component owns the horizontal gesture and only paints the
    /// action stack while the row is being revealed.
    /// </summary>
    public IList<ArcSwipeAction>? SwipeActions { get; }

    public SessionSummary Summary => _summary;

    public string SessionId => _summary.SessionId;

    public string Title => string.IsNullOrWhiteSpace(_summary.Title)
        ? (_summary.Blank ? "(空白会话)" : "(未命名会话)")
        : _summary.Title!;

    public bool IsBlank => _summary.Blank;

    /// <summary>Server truth: the host says a turn is running. Counts and ordering use this.</summary>
    public bool Running => _summary.Running;

    public bool IsIdle => !_summary.Running;

    // ---- Status marker (see docs/session-states-ui.md) ----------------------------------------------

    /// <summary>What the row's status marker should say right now.</summary>
    public SessionAttentionState State => _state;

    /// <summary>Finished or failed since the last read: the row carries the unread marker.</summary>
    public bool IsUnread => _state is SessionAttentionState.Finished or SessionAttentionState.Failed;

    public bool IsUnreadFinished => _state == SessionAttentionState.Finished;

    public bool IsUnreadFailed => _state == SessionAttentionState.Failed;

    public bool IsRailRunning => _state == SessionAttentionState.Running;

    public bool IsRailPending => _state == SessionAttentionState.NeedsInput;

    /// <summary>Anything but idle paints the 3dp status rail.</summary>
    public bool HasAnyState => _state != SessionAttentionState.Idle;

    /// <summary>The badge slot is used by running / needs-input / failed — never by a plain unread finish.</summary>
    public bool HasStateBadge => _state is SessionAttentionState.Running
        or SessionAttentionState.NeedsInput
        or SessionAttentionState.Failed;

    /// <summary>"运行中" / "待审批" / "待回答" / "失败"; empty when no badge is shown.</summary>
    public string StateBadgeText => _state switch
    {
        SessionAttentionState.Running => "运行中",
        SessionAttentionState.NeedsInput => HasPending ? PendingText : "待处理",
        SessionAttentionState.Failed => "失败",
        _ => string.Empty
    };

    public ArcBadgeTone StateBadgeTone => _state switch
    {
        SessionAttentionState.Running => ArcBadgeTone.Success,
        SessionAttentionState.NeedsInput => ArcBadgeTone.Warning,
        SessionAttentionState.Failed => ArcBadgeTone.Danger,
        _ => ArcBadgeTone.Neutral
    };

    /// <summary>Unread rows get a SemiBold title; everything else keeps the existing Medium.</summary>
    public Avalonia.Media.FontWeight TitleFontWeight => IsUnread
        ? Avalonia.Media.FontWeight.SemiBold
        : Avalonia.Media.FontWeight.Medium;

    /// <summary>Accessibility: the row is announced with its state, not only its colour.</summary>
    public string AutomationName
    {
        get
        {
            var state = _state switch
            {
                SessionAttentionState.Running => "运行中",
                SessionAttentionState.NeedsInput => StateBadgeText,
                SessionAttentionState.Finished => "完成未读",
                SessionAttentionState.Failed => "失败未读",
                _ => string.Empty
            };
            var updated = UpdatedText;
            var parts = new List<string> { Title };
            if (HasLocationBadge)
            {
                parts.Add(LocationBadgeText);
            }

            if (state.Length > 0)
            {
                parts.Add(state);
            }

            if (updated.Length > 0)
            {
                parts.Add(updated);
            }

            return string.Join("，", parts);
        }
    }

    /// <summary>
    /// Re-points the row at fresh data. Called by the quiet refresh: the instance stays the same, so the
    /// list does not rebuild (no scroll jump, no picker flicker) while numbers and markers update.
    /// </summary>
    internal bool Update(SessionSummary summary, SessionAttentionState state)
    {
        var summaryChanged = !SameProjection(_summary, summary);
        var stateChanged = _state != state;
        if (!summaryChanged && !stateChanged)
        {
            return false;
        }

        _summary = summary;
        _state = state;
        Raise(
            nameof(Summary),
            nameof(Title),
            nameof(IsBlank),
            nameof(Running),
            nameof(IsIdle),
            nameof(State),
            nameof(IsUnread),
            nameof(IsUnreadFinished),
            nameof(IsUnreadFailed),
            nameof(IsRailRunning),
            nameof(IsRailPending),
            nameof(HasAnyState),
            nameof(HasStateBadge),
            nameof(StateBadgeText),
            nameof(StateBadgeTone),
            nameof(TitleFontWeight),
            nameof(AutomationName),
            nameof(AgentAvailable),
            nameof(HasCwd),
            nameof(CwdText),
            nameof(CwdFull),
            nameof(HasModel),
            nameof(ModelText),
            nameof(UpdatedText),
            nameof(PendingText),
            nameof(HasPending),
            nameof(IsInWorktree),
            nameof(IsOutsidePrimary),
            nameof(HasLocationBadge),
            nameof(LocationBadgeText),
            nameof(LocationTooltip),
            nameof(WorktreeId),
            nameof(WorktreeBranch));
        return true;
    }

    /// <summary>Only the fields the row renders: a record-equality check would also follow projection objects.</summary>
    private static bool SameProjection(SessionSummary left, SessionSummary right)
        => string.Equals(left.SessionId, right.SessionId, StringComparison.Ordinal) &&
           string.Equals(left.Title, right.Title, StringComparison.Ordinal) &&
           string.Equals(left.Cwd, right.Cwd, StringComparison.Ordinal) &&
           string.Equals(left.Model, right.Model, StringComparison.Ordinal) &&
           left.Running == right.Running &&
           left.Blank == right.Blank &&
           left.AgentAvailable == right.AgentAvailable &&
           left.UpdatedAt == right.UpdatedAt &&
           left.LastPromptAt == right.LastPromptAt;

    /// <summary>"待审批" / "待回答" / "待审批 · 待回答" while this session blocks on the user; empty otherwise.</summary>
    public string PendingText => _pendingText;

    public bool HasPending => _pendingText.Length > 0;

    internal void UpdatePending(string text)
    {
        if (string.Equals(_pendingText, text, StringComparison.Ordinal))
        {
            return;
        }

        _pendingText = text ?? string.Empty;
        Raise(nameof(PendingText), nameof(HasPending), nameof(StateBadgeText), nameof(StateBadgeTone), nameof(AutomationName));
    }

    public bool AgentAvailable => _summary.AgentAvailable;

    public bool HasCwd => !string.IsNullOrWhiteSpace(_summary.Cwd);

    public string CwdText => ShortenPath(_summary.Cwd);

    public string CwdFull => _summary.Cwd ?? string.Empty;

    // ---- Where the session actually runs -----------------------------------------------------------------
    // A worktree Session keeps its Workspace id but runs in a different checkout, so the flat list must say
    // so; without the plugin (or for an unmanaged directory) the same warning is derived from cwd alone.

    /// <summary>Attaches the current workspace path and, when known, the managed worktree of this session.</summary>
    public void SetLocation(string? workspacePath, DshWorktree? worktree)
    {
        var pathChanged = !string.Equals(_workspacePath, workspacePath, StringComparison.Ordinal);
        var worktreeChanged = !string.Equals(_worktree?.WorktreeId, worktree?.WorktreeId, StringComparison.Ordinal) ||
                              !string.Equals(_worktree?.DisplayBranch, worktree?.DisplayBranch, StringComparison.Ordinal);
        if (!pathChanged && !worktreeChanged)
        {
            return;
        }

        _workspacePath = workspacePath;
        _worktree = worktree;
        RaiseLocation();
    }

    public bool IsInWorktree => _worktree is not null;

    public string? WorktreeId => _worktree?.WorktreeId;

    public string WorktreeBranch => _worktree?.DisplayBranch ?? string.Empty;

    /// <summary>cwd is not the Workspace directory and the plugin did not attribute it to a worktree.</summary>
    public bool IsOutsidePrimary =>
        !IsInWorktree &&
        !string.IsNullOrWhiteSpace(_workspacePath) &&
        !string.IsNullOrWhiteSpace(_summary.Cwd) &&
        !WorkspacePath.Same(_summary.Cwd, _workspacePath);

    /// <summary>Rows outside the main checkout get a badge even on hosts without the worktree plugin.</summary>
    public bool HasLocationBadge => IsInWorktree || IsOutsidePrimary;

    /// <summary>"工作树 · dsh/login" / "非主目录". Kept short: the branch is the useful part on a phone.</summary>
    public string LocationBadgeText
    {
        get
        {
            if (IsInWorktree)
            {
                return WorktreeBranch.Length == 0 ? "工作树" : "工作树 · " + WorktreeBranch;
            }

            return IsOutsidePrimary ? "非主目录" : string.Empty;
        }
    }

    public string LocationTooltip => IsInWorktree
        ? (_worktree!.Path.Length == 0 ? LocationBadgeText : _worktree!.Path)
        : CwdFull;

    private void RaiseLocation() => Raise(
        nameof(IsInWorktree),
        nameof(IsOutsidePrimary),
        nameof(HasLocationBadge),
        nameof(LocationBadgeText),
        nameof(LocationTooltip),
        nameof(WorktreeId),
        nameof(WorktreeBranch),
        nameof(AutomationName));

    public bool HasModel => !string.IsNullOrWhiteSpace(_summary.Model);

    public string ModelText => _summary.Model ?? string.Empty;

    public string UpdatedText => FormatTimestamp(_summary.UpdatedAt);

    public string ShortId => _summary.SessionId.Length <= 10
        ? _summary.SessionId
        : _summary.SessionId[..10];

    /// <summary>Shows the last two path segments, which is what disambiguates workspaces on a phone.</summary>
    public static string ShortenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path!.TrimEnd('\\', '/');
        var parts = normalized.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
        {
            return normalized;
        }

        return parts[^2] + "\\" + parts[^1];
    }

    public static string FormatTimestamp(long value)
    {
        if (value <= 0)
        {
            return string.Empty;
        }

        var time = value > 100_000_000_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(value)
            : DateTimeOffset.FromUnixTimeSeconds(value);
        var local = time.ToLocalTime();
        var delta = DateTimeOffset.Now - local;
        if (delta.TotalMinutes < 1)
        {
            return "刚刚";
        }

        if (delta.TotalHours < 1)
        {
            return $"{(int)delta.TotalMinutes} 分钟前";
        }

        if (delta.TotalDays < 1)
        {
            return local.ToString("HH:mm", CultureInfo.CurrentCulture);
        }

        return local.ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
    }
}
