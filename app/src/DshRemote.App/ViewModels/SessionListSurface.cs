namespace DshRemote.App.ViewModels;

/// <summary>
/// What the session list's row area shows. A single value instead of independent visibility flags, so
/// exactly one of the rows / empty-workspace / empty-unread layers can ever be visible. It is derived
/// from the *rendered* rows and never from <see cref="MainViewModel.Page"/> or the listing state: a page
/// switch or a refresh re-evaluates the same projection instead of resurrecting a stale empty state.
/// </summary>
public enum SessionListSurface
{
    /// <summary>The scroll area has content: session rows and/or the archived bucket.</summary>
    Content,

    /// <summary>The selected workspace has neither visible sessions nor archived sessions.</summary>
    WorkspaceEmpty,

    /// <summary>The cross-workspace unread filter is on and nothing is unread.</summary>
    UnreadEmpty
}

/// <summary>Pure rule behind <see cref="SessionListSurface"/>; kept separate so the whole matrix is testable.</summary>
internal static class SessionListSurfacePolicy
{
    public static SessionListSurface Resolve(bool unreadOnly, int visibleCount, bool hasArchived)
    {
        if (visibleCount > 0)
        {
            return SessionListSurface.Content;
        }

        // The unread view is cross-workspace: the selected workspace's archived bucket is out of scope and
        // must not turn an empty filter result into "content".
        if (unreadOnly)
        {
            return SessionListSurface.UnreadEmpty;
        }

        return hasArchived ? SessionListSurface.Content : SessionListSurface.WorkspaceEmpty;
    }
}
