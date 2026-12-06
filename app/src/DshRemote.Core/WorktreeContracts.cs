namespace DshRemote.Core;

/// <summary>
/// One Git worktree managed by the desktop's <c>@cerbur/clutch-dsh-worktree</c> plugin
/// (<c>worktreeManager/listWorktrees</c> / <c>readWorkspaceNavigation</c>).
/// </summary>
/// <remarks>
/// The phone only renders this data: creating/cleaning/importing worktrees stays on the desktop.
/// <see cref="Health"/> is runtime-only and may be missing; the plugin's own creation preflight treats a
/// defined non-<c>ready</c> health as unavailable, so <see cref="IsAvailable"/> mirrors that rule.
/// </remarks>
public sealed record DshWorktree(
    string WorktreeId,
    string WorkspaceId,
    string Path,
    string Branch,
    string Status,
    string Source = "plugin",
    string? BaseBranch = null,
    string? Health = null,
    bool DiskCleaned = false,
    string? CurrentBranch = null)
{
    /// <summary>Record still represents a live checkout (<c>status === 'active'</c>).</summary>
    public bool IsActive => string.Equals(Status, "active", StringComparison.Ordinal);

    /// <summary>Disk cleanup completed; the record is kept for history and must not be offered for creation.</summary>
    public bool IsCleaned => DiskCleaned;

    /// <summary>Active, not cleaned up, and not reported unhealthy. Matches the plugin's preflight.</summary>
    public bool IsAvailable =>
        IsActive && !IsCleaned && (Health is null || string.Equals(Health, "ready", StringComparison.Ordinal));

    /// <summary>Branch to show on the phone; the live branch wins when the plugin reported one.</summary>
    public string DisplayBranch => string.IsNullOrWhiteSpace(CurrentBranch) ? Branch : CurrentBranch!;
}

/// <summary>
/// One branch offered by the desktop's worktree manager (<c>worktreeManager/listBranches</c> /
/// <c>fetchRemoteBranches</c>). Remote entries can seed a Worktree only together with a new local branch.
/// </summary>
public sealed record DshBranch(
    string Name,
    string? Ref = null,
    string? Kind = null,
    string? Remote = null,
    bool IsCurrent = false,
    bool CheckedOut = false)
{
    public bool IsRemote => string.Equals(Kind, "remote", StringComparison.Ordinal);

    /// <summary>"main" for local branches, "origin/main" for a fetched remote branch.</summary>
    public string DisplayName => IsRemote && !string.IsNullOrWhiteSpace(Remote) && !Name.StartsWith(Remote + "/", StringComparison.Ordinal)
        ? Remote + "/" + Name
        : Name;

    /// <summary>Small label shown beside the branch in the picker.</summary>
    public string StateLabel => IsCurrent ? "当前" : IsRemote ? "远端" : CheckedOut ? "已检出" : "本地";
}

/// <summary>One Session → Worktree relation (<c>worktreeManager/listBindings</c>).</summary>
public sealed record DshWorktreeBinding(
    string WorkspaceId,
    string WorktreeId,
    string SessionId,
    string Status)
{
    public bool IsActive => string.Equals(Status, "active", StringComparison.Ordinal);
}

/// <summary>
/// The worktree slice of one Workspace, as returned by <c>worktreeManager/readWorkspaceNavigation</c>.
/// <paramref name="CheckoutPath"/> is the workspace's main Git checkout (not the Worktree); <paramref name="MainBranch"/>
/// is the branch checked out there when the plugin could read it.
/// </summary>
public sealed record DshWorkspaceWorktrees(
    string WorkspaceId,
    IReadOnlyList<DshWorktree> Worktrees,
    IReadOnlyList<DshWorktreeBinding> Bindings,
    string? CheckoutPath = null,
    string? WorkspacePath = null,
    string? MainBranch = null)
{
    public static DshWorkspaceWorktrees Empty(string workspaceId) =>
        new(workspaceId, Array.Empty<DshWorktree>(), Array.Empty<DshWorktreeBinding>());
}

/// <summary>
/// Outcome of <c>worktreeManager/createWorktreeSession</c>. A session can exist while the checkout entry
/// failed (<see cref="Bound"/> false); <see cref="RetryCreation"/> tells the caller the host kept the
/// request id usable, so a retry must reuse it.
/// </summary>
public sealed record DshWorktreeSessionCreation(
    string? SessionId,
    bool Bound,
    bool RetryCreation = false,
    string? Error = null,
    string? CauseCode = null);

/// <summary>
/// Read-only worktree navigation plus the one write the phone is allowed to perform (create a Session in
/// an existing managed worktree). Implemented by <see cref="DshClient"/> when the desktop has the plugin;
/// callers feature-detect with <c>is IWorktreeClient</c> and must degrade to cwd-only labels otherwise.
/// </summary>
public interface IWorktreeClient
{
    /// <summary>
    /// Reads the Worktrees and Session bindings of one Workspace. Hosts without the plugin answer
    /// <c>gateway/endpoint-unavailable</c>; non-Git Workspaces surface the plugin's own domain code
    /// (<c>WORKSPACE_NOT_GIT_REPOSITORY</c>, <c>GIT_NOT_INSTALLED</c>, ...).
    /// </summary>
    Task<DshWorkspaceWorktrees> GetWorkspaceWorktreesAsync(
        string workspaceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a Session inside an existing managed Worktree. <paramref name="requestId"/> is the plugin's
    /// idempotency key for one user action: retries must reuse it.
    /// </summary>
    Task<DshWorktreeSessionCreation> CreateWorktreeSessionAsync(
        string workspaceId,
        string worktreeId,
        string requestId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the base branches a new Worktree can start from. With <paramref name="fetchRemote"/> the plugin
    /// fetches the configured remotes first (<c>worktreeManager/fetchRemoteBranches</c>), which needs network
    /// access on the desktop and can take seconds.
    /// </summary>
    Task<IReadOnlyList<DshBranch>> ListWorktreeBranchesAsync(
        string workspaceId,
        bool fetchRemote = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new managed Worktree at <paramref name="newBranch"/> from <paramref name="baseBranch"/>.
    /// The plugin creates the checkout; the caller then creates its first Session with
    /// <see cref="CreateWorktreeSessionAsync"/>.
    /// </summary>
    Task<DshWorktree> CreateWorktreeAsync(
        string workspaceId,
        string baseBranch,
        string newBranch,
        CancellationToken cancellationToken = default);
}
