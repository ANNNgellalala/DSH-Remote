using System.Text.Json;

namespace DshRemote.Core;

/// <summary>
/// Parsers for the worktree plugin's Typert remote results. Every method returns a
/// <c>RemoteResult&lt;WorktreeRemoteResult&lt;T&gt;&gt;</c>, i.e. up to two <c>{ok,value}</c> envelopes around the
/// domain payload; a domain failure is <c>{ok:false,error:{code,message,details}}</c> and is surfaced as a
/// <see cref="DshRemoteException"/> that keeps the plugin's code (for example
/// <c>WORKTREE_FORGE_UNAVAILABLE</c>) so the UI can explain it.
/// </summary>
internal static class WorktreeParsing
{
    public static DshWorkspaceWorktrees ParseNavigation(string workspaceId, JsonElement value)
    {
        var navigation = Unwrap(value, "worktreeManager/readWorkspaceNavigation");
        if (navigation.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("worktree navigation must be an object");
        }

        var worktrees = ParseArray(navigation, "worktrees", ParseWorktree);
        var bindings = ParseArray(navigation, "bindings", ParseBinding);

        string? checkoutPath = null;
        string? workspacePath = null;
        if (navigation.TryGetProperty("checkout", out var checkout) && checkout.ValueKind == JsonValueKind.Object)
        {
            checkoutPath = DshParsing.GetString(checkout, "gitRootPath");
            workspacePath = DshParsing.GetString(checkout, "workspacePath");
        }

        // `gitState` is itself a domain result: a non-Git workspace still returns the navigation with
        // gitState.ok=false, and that must not fail the whole read (the list only loses the main branch).
        string? mainBranch = null;
        if (navigation.TryGetProperty("gitState", out var gitState))
        {
            try
            {
                var state = Unwrap(gitState, "worktreeManager/readWorkspaceNavigation#gitState");
                if (state.ValueKind == JsonValueKind.Object)
                {
                    mainBranch = DshParsing.GetString(state, "currentBranch");
                }
            }
            catch (DshRemoteException)
            {
                // Expected for a non-Git Workspace; navigation.worktrees is still authoritative.
            }
        }

        return new DshWorkspaceWorktrees(workspaceId, worktrees, bindings, checkoutPath, workspacePath, mainBranch);
    }

    public static DshWorktreeSessionCreation ParseCreation(JsonElement value)
    {
        var payload = Unwrap(value, "worktreeManager/createWorktreeSession");
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("worktree session result must be an object");
        }

        var sessionId = DshParsing.GetString(payload, "sessionId");
        var bound = DshParsing.GetBool(payload, "bound") ?? false;
        var retryCreation = DshParsing.GetBool(payload, "retryCreation") ?? false;
        var error = DshParsing.GetString(payload, "error");
        var causeCode = DshParsing.GetString(payload, "causeCode");

        if (string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(error) && string.IsNullOrWhiteSpace(causeCode))
        {
            throw Invalid("worktree session result has neither sessionId nor error");
        }

        return new DshWorktreeSessionCreation(sessionId, bound, retryCreation, error, causeCode);
    }

    public static IReadOnlyList<DshBranch> ParseBranches(JsonElement value)
    {
        var payload = Unwrap(value, "worktreeManager/listBranches");
        if (payload.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("worktree branch list must be an array");
        }

        var branches = new List<DshBranch>();
        foreach (var item in payload.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = DshParsing.GetString(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            branches.Add(new DshBranch(
                name!,
                DshParsing.GetString(item, "ref"),
                DshParsing.GetString(item, "kind"),
                DshParsing.GetString(item, "remote"),
                DshParsing.GetBool(item, "isCurrent") ?? false,
                DshParsing.GetBool(item, "checkedOut") ?? false));
        }

        return branches;
    }

    public static DshWorktree ParseCreatedWorktree(JsonElement value)
    {
        var payload = Unwrap(value, "worktreeManager/createWorktree");
        if (payload.ValueKind != JsonValueKind.Object || ParseWorktree(payload) is not { } worktree)
        {
            throw Invalid("createWorktree result is not a Worktree record");
        }

        return worktree;
    }

    private static DshWorktree? ParseWorktree(JsonElement item)
    {
        var worktreeId = DshParsing.GetString(item, "worktreeId");
        var workspaceId = DshParsing.GetString(item, "workspaceId");
        if (string.IsNullOrWhiteSpace(worktreeId) || string.IsNullOrWhiteSpace(workspaceId))
        {
            return null;
        }

        return new DshWorktree(
            WorktreeId: worktreeId!,
            WorkspaceId: workspaceId!,
            Path: DshParsing.GetString(item, "absolutePath") ?? string.Empty,
            Branch: DshParsing.GetString(item, "branch") ?? string.Empty,
            Status: DshParsing.GetString(item, "status") ?? string.Empty,
            Source: DshParsing.GetString(item, "source") ?? "plugin",
            BaseBranch: DshParsing.GetString(item, "baseBranch"),
            Health: DshParsing.GetString(item, "health"),
            DiskCleaned: string.Equals(
                DshParsing.GetString(item, "diskCleanup"),
                "completed",
                StringComparison.Ordinal),
            CurrentBranch: DshParsing.GetString(item, "currentBranch"));
    }

    private static DshWorktreeBinding? ParseBinding(JsonElement item)
    {
        var sessionId = DshParsing.GetString(item, "sessionId");
        var worktreeId = DshParsing.GetString(item, "worktreeId");
        var workspaceId = DshParsing.GetString(item, "workspaceId");
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(worktreeId) ||
            string.IsNullOrWhiteSpace(workspaceId))
        {
            return null;
        }

        return new DshWorktreeBinding(
            workspaceId!,
            worktreeId!,
            sessionId!,
            DshParsing.GetString(item, "status") ?? "active");
    }

    private static List<T> ParseArray<T>(JsonElement parent, string property, Func<JsonElement, T?> parse)
        where T : class
    {
        var result = new List<T>();
        if (!parent.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && parse(item) is { } parsed)
            {
                result.Add(parsed);
            }
        }

        return result;
    }

    /// <summary>
    /// Peels the Typert <c>{ok,value}</c> envelopes (at most two) until the domain payload. A failed envelope
    /// throws with the plugin's own error code preserved.
    /// </summary>
    private static JsonElement Unwrap(JsonElement value, string what)
    {
        for (var depth = 0; depth < 3; depth++)
        {
            if (value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("ok", out var ok) ||
                (ok.ValueKind != JsonValueKind.True && ok.ValueKind != JsonValueKind.False))
            {
                return value;
            }

            if (ok.ValueKind == JsonValueKind.False)
            {
                throw RpcWire.CreateError(value);
            }

            if (!value.TryGetProperty("value", out var inner))
            {
                throw Invalid($"{what} result is missing value");
            }

            value = inner;
        }

        return value;
    }

    private static DshRemoteException Invalid(string message) =>
        new(DshRemoteException.Codes.ResultInvalid, message);
}
