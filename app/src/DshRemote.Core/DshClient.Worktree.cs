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
}
