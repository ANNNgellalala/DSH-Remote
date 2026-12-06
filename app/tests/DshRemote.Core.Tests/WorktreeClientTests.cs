using System.Net;
using System.Text.Json;
using DshRemote.Core;
using Xunit;

namespace DshRemote.Core.Tests;

/// <summary>
/// Pins the worktree plugin's Typert wire: the <c>input</c> wrapper on requests, the two nested
/// <c>{ok,value}</c> envelopes on responses, and the "domain failure keeps its code" rule that lets the UI
/// tell Forge-not-enabled from a transport failure.
/// </summary>
public sealed class WorktreeClientTests
{
    private static readonly DshPairingInfo Pairing = new("127.0.0.1", 18090, "test-token");

    private const string NavigationJson = """
    {"ok":true,"value":{"ok":true,"value":{
      "worktrees":[
        {"worktreeId":"wt_1","workspaceId":"ws-1","absolutePath":"D:\\repo\\.agents\\worktrees\\clutch\\wt_1",
         "branch":"dsh/login","status":"active","source":"plugin","baseBranch":"main","health":"ready"},
        {"worktreeId":"wt_2","workspaceId":"ws-1","absolutePath":"D:\\repo\\.agents\\worktrees\\clutch\\wt_2",
         "branch":"dsh/other","status":"removed","source":"external","diskCleanup":"completed"}
      ],
      "bindings":[
        {"workspaceId":"ws-1","worktreeId":"wt_1","sessionId":"session-1","status":"active"},
        {"workspaceId":"ws-1","worktreeId":"wt_2","sessionId":"session-2","status":"detached"}
      ],
      "mainInstructions":"",
      "gitState":{"ok":true,"value":{"currentBranch":"main"}},
      "checkout":{"gitRootPath":"D:\\repo","workspacePath":"D:\\repo","linkedHeads":[{"path":"D:\\repo\\.agents\\worktrees\\clutch\\wt_1"}]}
    }}}
    """;

    private static DshClientOptions Options(FakeLauncher launcher, HttpMessageHandler handler) =>
        new()
        {
            Launcher = launcher,
            HttpHandlerFactory = () => handler,
            Delay = (_, _) => Task.CompletedTask,
            ClientTimeZone = "Asia/Shanghai"
        };

    private static async Task<DshClient> ConnectedAsync(RecordingHttpHandler handler)
    {
        var launcher = new FakeLauncher();
        launcher.Enqueue(new FakeRemoteSocket());
        var client = new DshClient(Options(launcher, handler));
        await client.ConnectAsync(Pairing);
        return client;
    }

    [Fact]
    public async Task GetWorkspaceWorktrees_PostsTheInputWrapperAndParsesNavigation()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(request.Body, NavigationJson))
        };

        await using var client = await ConnectedAsync(handler);
        var state = await client.GetWorkspaceWorktreesAsync("ws-1");

        Assert.Equal("/api/worktreeManager/readWorkspaceNavigation", handler.Requests[0].Uri.AbsolutePath);
        using (var body = JsonDocument.Parse(handler.Requests[0].Body))
        {
            Assert.Equal("worktreeManager/readWorkspaceNavigation", body.RootElement.GetProperty("method").GetString());
            var input = body.RootElement.GetProperty("payload").GetProperty("args").GetProperty("input");
            Assert.Equal("ws-1", input.GetProperty("workspaceId").GetString());
        }

        Assert.Equal(2, state.Worktrees.Count);
        var first = state.Worktrees[0];
        Assert.Equal("wt_1", first.WorktreeId);
        Assert.Equal("dsh/login", first.Branch);
        Assert.True(first.IsAvailable);
        Assert.False(state.Worktrees[1].IsAvailable); // removed
        Assert.True(state.Worktrees[1].IsCleaned);
        Assert.Equal("main", state.MainBranch);
        Assert.Equal(@"D:\repo", state.CheckoutPath);
        Assert.Equal(2, state.Bindings.Count);
        Assert.True(state.Bindings[0].IsActive);
        Assert.False(state.Bindings[1].IsActive);
    }

    [Fact]
    public async Task GetWorkspaceWorktrees_ToleratesANonGitGitState()
    {
        const string nonGit = """
        {"ok":true,"value":{"ok":true,"value":{
          "worktrees":[],"bindings":[],
          "gitState":{"ok":false,"error":{"code":"WORKSPACE_NOT_GIT_REPOSITORY","message":"not git","details":{}}}
        }}}
        """;
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(request.Body, nonGit))
        };

        await using var client = await ConnectedAsync(handler);
        var state = await client.GetWorkspaceWorktreesAsync("ws-1");

        Assert.Empty(state.Worktrees);
        Assert.Null(state.MainBranch);
    }

    [Fact]
    public async Task GetWorkspaceWorktrees_PreservesThePluginErrorCode()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(
                request.Body,
                """{"ok":true,"value":{"ok":false,"error":{"code":"WORKSPACE_NOT_GIT_REPOSITORY","message":"not git","details":{}}}}"""))
        };

        await using var client = await ConnectedAsync(handler);
        var exception = await Assert.ThrowsAsync<DshRemoteException>(() => client.GetWorkspaceWorktreesAsync("ws-1"));
        Assert.Equal("WORKSPACE_NOT_GIT_REPOSITORY", exception.Code);
    }

    [Fact]
    public async Task GetWorkspaceWorktrees_UnknownEndpointIsACapabilitySignal()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = _ => RecordingHttpHandler.JsonResponse("{}", HttpStatusCode.NotFound)
        };

        await using var client = await ConnectedAsync(handler);
        var exception = await Assert.ThrowsAsync<DshRemoteException>(() => client.GetWorkspaceWorktreesAsync("ws-1"));
        Assert.Equal(DshRemoteException.Codes.EndpointUnavailable, exception.Code);
    }

    [Fact]
    public async Task CreateWorktreeSession_SendsTheStableRequestIdAndParsesPartialSuccess()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(
                request.Body,
                """{"ok":true,"value":{"ok":true,"value":{"sessionId":"session-9","bound":false,"retryCreation":true,"causeCode":"WORKTREE_DIRECTORY_ENTRY_NOT_STARTED","error":"directory entry failed"}}}"""))
        };

        await using var client = await ConnectedAsync(handler);
        var result = await client.CreateWorktreeSessionAsync("ws-1", "wt_1", "req-123");

        using (var body = JsonDocument.Parse(handler.Requests[0].Body))
        {
            Assert.Equal("worktreeManager/createWorktreeSession", body.RootElement.GetProperty("method").GetString());
            var input = body.RootElement.GetProperty("payload").GetProperty("args").GetProperty("input");
            Assert.Equal(new[] { "workspaceId", "worktreeId", "requestId" }, input.EnumerateObject().Select(p => p.Name));
            Assert.Equal("ws-1", input.GetProperty("workspaceId").GetString());
            Assert.Equal("wt_1", input.GetProperty("worktreeId").GetString());
            Assert.Equal("req-123", input.GetProperty("requestId").GetString());
        }

        Assert.Equal("session-9", result.SessionId);
        Assert.False(result.Bound);
        Assert.True(result.RetryCreation);
        Assert.Equal("WORKTREE_DIRECTORY_ENTRY_NOT_STARTED", result.CauseCode);
    }

    [Fact]
    public async Task CreateWorktreeSession_ForgeUnavailableKeepsItsCode()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(
                request.Body,
                """{"ok":true,"value":{"ok":false,"error":{"code":"WORKTREE_FORGE_UNAVAILABLE","message":"forge is off","details":{}}}}"""))
        };

        await using var client = await ConnectedAsync(handler);
        var exception = await Assert.ThrowsAsync<DshRemoteException>(
            () => client.CreateWorktreeSessionAsync("ws-1", "wt_1", "req-1"));
        Assert.Equal("WORKTREE_FORGE_UNAVAILABLE", exception.Code);
        Assert.Contains("forge is off", exception.Message);
    }

    [Fact]
    public async Task CreateWorktreeSession_RejectsMissingInputsBeforeTheCall()
    {
        var handler = new RecordingHttpHandler();
        await using var client = await ConnectedAsync(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateWorktreeSessionAsync("", "wt_1", "req-1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateWorktreeSessionAsync("ws-1", "", "req-1"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateWorktreeSessionAsync("ws-1", "wt_1", " "));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ListWorktreeBranches_ParsesLocalAndRemoteRows()
    {
        const string branches = """
        {"ok":true,"value":{"ok":true,"value":[
          {"name":"main","ref":"refs/heads/main","kind":"local","isCurrent":true,"checkedOut":true},
          {"name":"feature/x","kind":"local","isCurrent":false,"checkedOut":false},
          {"name":"main","ref":"refs/remotes/origin/main","kind":"remote","remote":"origin",
           "isCurrent":false,"checkedOut":false}
        ]}}
        """;
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(request.Body, branches))
        };

        await using var client = await ConnectedAsync(handler);
        var rows = await client.ListWorktreeBranchesAsync("ws-1");

        Assert.Equal("/api/worktreeManager/listBranches", handler.Requests[0].Uri.AbsolutePath);
        using (var body = JsonDocument.Parse(handler.Requests[0].Body))
        {
            var input = body.RootElement.GetProperty("payload").GetProperty("args").GetProperty("input");
            Assert.Equal("ws-1", input.GetProperty("workspaceId").GetString());
        }

        Assert.Equal(3, rows.Count);
        Assert.True(rows[0].IsCurrent);
        Assert.False(rows[1].CheckedOut);
        Assert.True(rows[2].IsRemote);
        Assert.Equal("origin/main", rows[2].DisplayName);
    }

    [Fact]
    public async Task ListWorktreeBranches_FetchRemoteUsesTheFetchEndpoint()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(
                TestJson.SuccessFromRequest(request.Body, """{"ok":true,"value":{"ok":true,"value":[]}}"""))
        };

        await using var client = await ConnectedAsync(handler);
        var rows = await client.ListWorktreeBranchesAsync("ws-1", fetchRemote: true);

        Assert.Empty(rows);
        Assert.Equal("/api/worktreeManager/fetchRemoteBranches", handler.Requests[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task CreateWorktree_SendsBaseAndNewBranchAndParsesTheRecord()
    {
        const string created = """
        {"ok":true,"value":{"ok":true,"value":{
          "worktreeId":"wt_new","workspaceId":"ws-1",
          "absolutePath":"D:\\repo\\.agents\\worktrees\\clutch\\wt_new",
          "branch":"feature/new","status":"active","source":"plugin","baseBranch":"main","health":"ready"
        }}}
        """;
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(request.Body, created))
        };

        await using var client = await ConnectedAsync(handler);
        var worktree = await client.CreateWorktreeAsync("ws-1", "main", "feature/new");

        Assert.Equal("/api/worktreeManager/createWorktree", handler.Requests[0].Uri.AbsolutePath);
        using (var body = JsonDocument.Parse(handler.Requests[0].Body))
        {
            Assert.Equal("worktreeManager/createWorktree", body.RootElement.GetProperty("method").GetString());
            var input = body.RootElement.GetProperty("payload").GetProperty("args").GetProperty("input");
            Assert.Equal(new[] { "workspaceId", "branch", "newBranch" }, input.EnumerateObject().Select(p => p.Name));
            Assert.Equal("main", input.GetProperty("branch").GetString());
            Assert.Equal("feature/new", input.GetProperty("newBranch").GetString());
        }

        Assert.Equal("wt_new", worktree.WorktreeId);
        Assert.Equal("feature/new", worktree.DisplayBranch);
        Assert.True(worktree.IsAvailable);
    }

    [Fact]
    public async Task CreateWorktree_PreservesBranchConflictCode()
    {
        var handler = new RecordingHttpHandler
        {
            Responder = request => RecordingHttpHandler.JsonResponse(TestJson.SuccessFromRequest(
                request.Body,
                """{"ok":true,"value":{"ok":false,"error":{"code":"WORKTREE_BRANCH_CONFLICT","message":"plot twist","details":{}}}}"""))
        };

        await using var client = await ConnectedAsync(handler);
        var exception = await Assert.ThrowsAsync<DshRemoteException>(
            () => client.CreateWorktreeAsync("ws-1", "main", "feature/new"));
        Assert.Equal("WORKTREE_BRANCH_CONFLICT", exception.Code);
    }
}
