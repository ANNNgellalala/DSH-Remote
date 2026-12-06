namespace DshRemote.Core;

/// <summary>
/// Remote surface of the desktop's worktree plugin (<c>worktreeManager</c> Typert namespace).
/// </summary>
/// <remarks>
/// The phone is an owner client, so the namespace is reachable through the same
/// <c>POST /api/&lt;ns&gt;/&lt;method&gt;</c> hop as the core endpoints; no relay change is needed. Hosts without
/// the plugin answer HTTP 404 and <see cref="DshClient"/> reports
/// <see cref="DshRemoteException.Codes.EndpointUnavailable"/>, which callers must treat as "feature
/// absent", not as a lost connection.
/// </remarks>
public sealed partial class DshClient
{
    /// <inheritdoc />
    public async Task<DshWorkspaceWorktrees> GetWorkspaceWorktreesAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("workspaceId is required", nameof(workspaceId));
        }

        var value = await CallAsync(
            "worktreeManager/readWorkspaceNavigation",
            DshArgs.WorktreeNavigation(workspaceId),
            cancellationToken).ConfigureAwait(false);
        return WorktreeParsing.ParseNavigation(workspaceId, value);
    }

    /// <inheritdoc />
    public async Task<DshWorktreeSessionCreation> CreateWorktreeSessionAsync(
        string workspaceId,
        string worktreeId,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("workspaceId is required", nameof(workspaceId));
        }

        if (string.IsNullOrWhiteSpace(worktreeId))
        {
            throw new ArgumentException("worktreeId is required", nameof(worktreeId));
        }

        if (string.IsNullOrWhiteSpace(requestId))
        {
            throw new ArgumentException("requestId is required", nameof(requestId));
        }

        var value = await CallAsync(
            "worktreeManager/createWorktreeSession",
            DshArgs.CreateWorktreeSession(workspaceId, worktreeId, requestId),
            cancellationToken).ConfigureAwait(false);
        return WorktreeParsing.ParseCreation(value);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DshBranch>> ListWorktreeBranchesAsync(
        string workspaceId,
        bool fetchRemote = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("workspaceId is required", nameof(workspaceId));
        }

        // fetchRemoteBranches contacts the configured remotes on the desktop; listing is read-only.
        var method = fetchRemote
            ? "worktreeManager/fetchRemoteBranches"
            : "worktreeManager/listBranches";
        var value = await CallAsync(method, DshArgs.WorktreeBranches(workspaceId), cancellationToken)
            .ConfigureAwait(false);
        return WorktreeParsing.ParseBranches(value);
    }

    /// <inheritdoc />
    public async Task<DshWorktree> CreateWorktreeAsync(
        string workspaceId,
        string baseBranch,
        string newBranch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            throw new ArgumentException("workspaceId is required", nameof(workspaceId));
        }

        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            throw new ArgumentException("baseBranch is required", nameof(baseBranch));
        }

        if (string.IsNullOrWhiteSpace(newBranch))
        {
            throw new ArgumentException("newBranch is required", nameof(newBranch));
        }

        var value = await CallAsync(
            "worktreeManager/createWorktree",
            DshArgs.CreateWorktree(workspaceId, baseBranch, newBranch),
            cancellationToken).ConfigureAwait(false);
        return WorktreeParsing.ParseCreatedWorktree(value);
    }
}
