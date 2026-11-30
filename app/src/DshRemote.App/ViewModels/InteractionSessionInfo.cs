using DshRemote.App.Services;
using DshRemote.Core;

namespace DshRemote.App.ViewModels;

/// <summary>
/// Where one approval/question belongs. <see cref="OwnerSessionId"/> is the waterfall <c>agentId</c> (the
/// session or subagent that produced the request); <see cref="DisplaySessionId"/> is the nearest session the
/// phone can actually open (a subagent is shown under its parent, because the phone hides subagent rows).
/// </summary>
public sealed record InteractionSessionInfo(
    string OwnerSessionId,
    string DisplaySessionId,
    string Title,
    string? ParentSessionId,
    bool IsSubagent,
    bool IsOpenable,
    string? WorkspaceTitle)
{
    /// <summary>Short id used when the title is missing ("会话 ab12cd").</summary>
    public string ShortId => DisplaySessionId.Length <= 10
        ? DisplaySessionId
        : DisplaySessionId[..10];

    /// <summary>Source badge shown next to the title; empty for a normal, openable session.</summary>
    public string BadgeText => IsSubagent ? "子代理会话" : !IsOpenable ? "未知会话" : string.Empty;

    public bool HasBadge => BadgeText.Length > 0;

    public bool HasWorkspace => !string.IsNullOrWhiteSpace(WorkspaceTitle);

    /// <summary>Fallback for an <c>agentId</c> the client has never seen.</summary>
    public static InteractionSessionInfo Unknown(string ownerSessionId, string? parentSessionId = null)
    {
        var title = "会话 " + (ownerSessionId.Length <= 10 ? ownerSessionId : ownerSessionId[..10]);
        return new InteractionSessionInfo(
            ownerSessionId,
            ownerSessionId,
            title,
            parentSessionId,
            IsSubagent: false,
            IsOpenable: false,
            WorkspaceTitle: null);
    }
}

/// <summary>
/// Resolves a waterfall <c>agentId</c> against the session catalog (including hidden subagent rows) and maps
/// it to the nearest visible session. Kept pure so the attribution rules are unit-testable without a UI.
/// </summary>
internal static class InteractionSessionResolver
{
    private const int MaxParentDepth = 8;

    public static InteractionSessionInfo Resolve(
        string ownerSessionId,
        Func<string, SessionSummary?> lookup,
        Func<string, string?> workspaceTitle)
    {
        var owner = lookup(ownerSessionId);
        if (owner is null)
        {
            return InteractionSessionInfo.Unknown(ownerSessionId);
        }

        var current = owner;
        var isSubagent = false;
        for (var depth = 0; depth < MaxParentDepth && IsSubagent(current); depth++)
        {
            isSubagent = true;
            if (string.IsNullOrWhiteSpace(current.ParentSessionId) ||
                lookup(current.ParentSessionId!) is not { } parent)
            {
                break;
            }

            current = parent;
        }

        var displayId = current.SessionId;
        var title = string.IsNullOrWhiteSpace(current.Title)
            ? "会话 " + (displayId.Length <= 10 ? displayId : displayId[..10])
            : current.Title!;

        return new InteractionSessionInfo(
            OwnerSessionId: ownerSessionId,
            DisplaySessionId: displayId,
            Title: title,
            ParentSessionId: owner.ParentSessionId,
            IsSubagent: isSubagent || !string.Equals(ownerSessionId, displayId, StringComparison.Ordinal),
            IsOpenable: !IsSubagent(current),
            WorkspaceTitle: workspaceTitle(displayId));
    }

    private static bool IsSubagent(SessionSummary summary) => SessionFilter.IsSubagent(summary);
}
