using System.Collections.ObjectModel;
using System.Windows.Input;
using DshRemote.App.Services;
using DshRemote.Core;

namespace DshRemote.App.ViewModels;

/// <summary>One workspace section in the grouped session list (or the "其他"/"已归档" buckets).</summary>
public sealed class WorkspaceGroupViewModel : ObservableObject
{
    private bool _isExpanded = true;
    private DshWorkspaceWorktrees? _navigation;
    private IReadOnlyList<DshWorktree> _worktrees = Array.Empty<DshWorktree>();
    private Dictionary<string, DshWorktree> _worktreeBySession = new(StringComparer.Ordinal);
    private Dictionary<string, DshWorktree> _worktreeByPath = new(StringComparer.OrdinalIgnoreCase);
    private SessionTargetViewModel? _selectedTarget;

    public WorkspaceGroupViewModel(
        string? workspaceId,
        string title,
        string? path,
        bool isArchived = false,
        bool isUngrouped = false,
        ICommand? createSessionCommand = null)
    {
        WorkspaceId = workspaceId;
        Title = title;
        Path = path;
        IsArchived = isArchived;
        IsUngrouped = isUngrouped;
        CreateSessionCommand = createSessionCommand ?? new RelayCommand(() => { });
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        _isExpanded = !isArchived;
        RebuildTargets();
    }

    public ICommand ToggleCommand { get; }

    public string? WorkspaceId { get; }

    public string Title { get; }

    public string? Path { get; }

    public string PathText => Path ?? string.Empty;

    public bool HasPath => !string.IsNullOrWhiteSpace(Path);

    public bool IsArchived { get; }

    public bool IsUngrouped { get; }

    public bool CanCreateSession => !IsArchived && !IsUngrouped && !string.IsNullOrWhiteSpace(WorkspaceId);

    public ICommand CreateSessionCommand { get; }

    public ObservableCollection<SessionListViewModel> Sessions { get; } = new();

    public int Count => Sessions.Count;

    public bool HasSessions => Sessions.Count > 0;

    // ---- Worktrees (desktop plugin; absent on older hosts) ------------------------------------------

    /// <summary>Targets offered by 「＋ 新建会话」: main checkout first, then usable worktrees.</summary>
    public ObservableCollection<SessionTargetViewModel> SessionTargets { get; } = new();

    /// <summary>
    /// Where the next new Session goes. Main is the default; a Worktree is offered only when the plugin
    /// reported it active and healthy (the same preflight the plugin applies on creation).
    /// </summary>
    public SessionTargetViewModel? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            // Rebuilding the target list clears the picker, which makes Avalonia write null back through the
            // TwoWay binding. Ignoring that transient null keeps the user's worktree choice across refreshes.
            if (value is null && SessionTargets.Count > 0)
            {
                return;
            }

            if (SetProperty(ref _selectedTarget, value))
            {
                OnPropertyChanged(nameof(HasWorktreeTargets));
            }
        }
    }

    public IReadOnlyList<DshWorktree> Worktrees => _worktrees;

    public bool HasWorktrees => _worktrees.Count > 0;

    public int WorktreeCount => _worktrees.Count;

    /// <summary>True when the new-session target picker is worth a row (main-only stays implicit).</summary>
    public bool HasWorktreeTargets => SessionTargets.Count > 1;

    /// <summary>"2 个工作树"; empty when the plugin reported none.</summary>
    public string WorktreeSummaryText => _worktrees.Count == 0
        ? string.Empty
        : $"{_worktrees.Count} 个工作树";

    /// <summary>Workspace path line: "D:\repo · 2 个工作树".</summary>
    public string WorkspaceSubtitle => string.IsNullOrWhiteSpace(Path)
        ? WorktreeSummaryText
        : (WorktreeSummaryText.Length == 0 ? PathText : PathText + " · " + WorktreeSummaryText);

    /// <summary>
    /// Replaces the worktree facts of this Workspace. <c>null</c> means "no data" (plugin absent, not a Git
    /// repository, or the read failed): rows then fall back to the cwd-only "非主目录" label.
    /// </summary>
    public void ApplyWorktrees(DshWorkspaceWorktrees? navigation)
    {
        _navigation = navigation;
        _worktrees = navigation is null
            ? Array.Empty<DshWorktree>()
            : navigation.Worktrees
                .Where(worktree => worktree.IsActive && !worktree.IsCleaned)
                .GroupBy(worktree => worktree.WorktreeId, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(worktree => worktree.DisplayBranch, StringComparer.OrdinalIgnoreCase)
                .ToList();

        _worktreeBySession = new Dictionary<string, DshWorktree>(StringComparer.Ordinal);
        if (navigation is not null)
        {
            var byId = _worktrees.ToDictionary(worktree => worktree.WorktreeId, StringComparer.Ordinal);
            foreach (var binding in navigation.Bindings.Where(binding => binding.IsActive))
            {
                if (byId.TryGetValue(binding.WorktreeId, out var worktree))
                {
                    _worktreeBySession[binding.SessionId] = worktree;
                }
            }
        }

        _worktreeByPath = new Dictionary<string, DshWorktree>(StringComparer.OrdinalIgnoreCase);
        foreach (var worktree in _worktrees)
        {
            var key = WorkspacePath.Normalize(worktree.Path);
            if (key.Length > 0)
            {
                _worktreeByPath[key] = worktree;
            }
        }

        RebuildTargets();
        RefreshRowLocations();
        Raise(
            nameof(Worktrees),
            nameof(HasWorktrees),
            nameof(WorktreeCount),
            nameof(WorktreeSummaryText),
            nameof(WorkspaceSubtitle),
            nameof(HasWorktreeTargets));
    }

    /// <summary>The managed worktree of one Session, by binding first and by cwd second.</summary>
    public DshWorktree? FindWorktree(string? sessionId, string? cwd)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) && _worktreeBySession.TryGetValue(sessionId!, out var bound))
        {
            return bound;
        }

        var key = WorkspacePath.Normalize(cwd);
        return key.Length > 0 && _worktreeByPath.TryGetValue(key, out var byPath) ? byPath : null;
    }

    /// <summary>
    /// Re-applies the workspace path + worktree label to every row. Called after the rows are built, so the
    /// plugin-absent fallback works even when no worktree read ever ran.
    /// </summary>
    public void RefreshRowLocations()
    {
        foreach (var session in Sessions)
        {
            session.SetLocation(Path, FindWorktree(session.SessionId, session.Summary.Cwd));
        }
    }

    private void RebuildTargets()
    {
        var previous = _selectedTarget?.WorktreeId;
        SessionTargets.Clear();
        SessionTargets.Add(SessionTargetViewModel.Main(Path, _navigation?.MainBranch));
        foreach (var worktree in _worktrees.Where(worktree => worktree.IsAvailable))
        {
            SessionTargets.Add(SessionTargetViewModel.ForWorktree(worktree));
        }

        _selectedTarget = SessionTargets.FirstOrDefault(target =>
                              string.Equals(target.WorktreeId, previous, StringComparison.Ordinal))
                          ?? SessionTargets[0];
        Raise(nameof(SelectedTarget), nameof(HasWorktreeTargets));
    }

    /// <summary>
    /// True while at least one visible session of this workspace is running. Drives the quiet green dot
    /// in the workspace picker (both the dropdown rows and the collapsed selection).
    /// </summary>
    public bool HasRunningSessions => Sessions.Any(session => session.Running);

    /// <summary>Visible sessions finished/failed since this phone last read them.</summary>
    public int UnreadCount => Sessions.Count(session => session.IsUnread);

    public bool HasUnreadSessions => UnreadCount > 0;

    /// <summary>Badge text for the picker pill ("2", "12"); empty when nothing is unread.</summary>
    public string UnreadText => UnreadCount.ToString(System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Rows blocked on the user (approval / question), across this workspace.</summary>
    public int NeedsInputCount => Sessions.Count(session => session.State == SessionAttentionState.NeedsInput);

    public bool HasNeedsInputSessions => NeedsInputCount > 0;

    public string CountText => Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(Chevron));
            }
        }
    }

    public string Chevron => IsExpanded ? "▾" : "▸";

    public string HeaderText => IsArchived ? $"已归档（{Count}）" : Title;

    /// <summary>Used by ComboBox's default item text; otherwise it shows the CLR type name.</summary>
    public override string ToString() => HeaderText;

    public void RefreshCounters()
    {
        Raise(
            nameof(Count),
            nameof(HasSessions),
            nameof(HasRunningSessions),
            nameof(UnreadCount),
            nameof(HasUnreadSessions),
            nameof(UnreadText),
            nameof(NeedsInputCount),
            nameof(HasNeedsInputSessions),
            nameof(CountText),
            nameof(HeaderText));
    }
}

