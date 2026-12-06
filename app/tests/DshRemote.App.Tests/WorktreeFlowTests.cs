using System.Reflection;
using System.Runtime.CompilerServices;
using DshRemote.App.Services;
using DshRemote.App.ViewModels;
using DshRemote.Core;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// L1/L2 worktree behaviour on the phone: labels derived from the plugin data (and the cwd-only fallback),
/// the target picker, the plugin's idempotent creation call, partial success and the Forge refusal.
/// </summary>
[Collection(AppHostStateCollection.Name)]
public sealed class WorktreeFlowTests : IDisposable
{
    private const string WorkspaceId = "ws-1";
    private const string WorktreeSessionId = "session-wt";
    private const string MainSessionId = "session-main";

    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "dshremote-worktree-tests-" + Guid.NewGuid().ToString("N"));

    public WorktreeFlowTests()
    {
        Directory.CreateDirectory(_stateDirectory);
        AppHost.StateDirectoryProvider = () => _stateDirectory;
    }

    public void Dispose()
    {
        AppHost.StateDirectoryProvider = null;
        try
        {
            Directory.Delete(_stateDirectory, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    [Fact]
    public async Task WorktreeNavigation_LabelsTheBoundRowAndOffersTheCheckoutAsATarget()
    {
        var fake = new FakeWorktreeClient();
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);

        await RefreshWorktreesAsync(vm, group);

        var worktreeRow = group.Sessions.Single(session => session.SessionId == WorktreeSessionId);
        var mainRow = group.Sessions.Single(session => session.SessionId == MainSessionId);
        Assert.True(worktreeRow.IsInWorktree);
        Assert.Equal("dsh/login", worktreeRow.WorktreeBranch);
        Assert.Equal("工作树 · dsh/login", worktreeRow.LocationBadgeText);
        Assert.False(mainRow.IsInWorktree);
        Assert.False(mainRow.HasLocationBadge);

        Assert.Equal(2, group.SessionTargets.Count);
        Assert.True(group.SessionTargets[0].IsMain);
        Assert.Equal("dsh/login", group.SessionTargets[1].Title);
        Assert.True(group.HasWorktreeTargets);
        Assert.Equal("1 个工作树", group.WorktreeSummaryText);
        Assert.True(vm.HasWorktreeTargets);
    }

    [Fact]
    public async Task WithoutThePlugin_ADifferingCwdStillGetsTheNonPrimaryLabel()
    {
        // A host without the worktree namespace: the row must still say it is not the main checkout.
        var fake = new FakePlainClient();
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);

        var row = group.Sessions.Single(session => session.SessionId == WorktreeSessionId);
        Assert.False(row.IsInWorktree);
        Assert.True(row.IsOutsidePrimary);
        Assert.Equal("非主目录", row.LocationBadgeText);
        Assert.False(vm.HasWorktreeTargets);
    }

    [Fact]
    public async Task CreatingInAWorktree_UsesThePluginCallAndShowsTheBoundToast()
    {
        var fake = new FakeWorktreeClient();
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        group.SelectedTarget = group.SessionTargets.Single(target => !target.IsMain);

        await InvokeAsync(vm, "CreateSessionInGroupAsync", group);

        var call = Assert.Single(fake.CreateCalls);
        Assert.Equal(WorkspaceId, call.WorkspaceId);
        Assert.Equal("wt_1", call.WorktreeId);
        Assert.False(string.IsNullOrWhiteSpace(call.RequestId));
        Assert.Equal("已在工作树中创建会话", vm.ToastText);
        Assert.Empty(vm.ErrorMessage);
    }

    [Fact]
    public async Task TransportFailure_KeepsTheRequestIdSoTheRetryIsTheSameAction()
    {
        var fake = new FakeWorktreeClient { TransportFailuresRemaining = 1 };
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        group.SelectedTarget = group.SessionTargets.Single(target => !target.IsMain);

        await InvokeAsync(vm, "CreateSessionInGroupAsync", group);
        Assert.Contains("新建会话失败", vm.ErrorMessage);

        await InvokeAsync(vm, "CreateSessionInGroupAsync", group);
        Assert.Equal(2, fake.CreateCalls.Count);
        Assert.Equal(fake.CreateCalls[0].RequestId, fake.CreateCalls[1].RequestId);
        Assert.Empty(vm.ErrorMessage);
    }

    [Fact]
    public async Task ForgeRefusal_IsExplainedWithTheDesktopFix()
    {
        var fake = new FakeWorktreeClient
        {
            CreateError = new DshRemoteException("WORKTREE_FORGE_UNAVAILABLE", "forge is off")
        };
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        group.SelectedTarget = group.SessionTargets.Single(target => !target.IsMain);

        await InvokeAsync(vm, "CreateSessionInGroupAsync", group);

        Assert.Contains("Forge 未启用", vm.ErrorMessage);
    }

    [Fact]
    public async Task PartialSuccess_OpensTheSessionButKeepsTheWarning()
    {
        var fake = new FakeWorktreeClient
        {
            CreateResult = new DshWorktreeSessionCreation(
                "session-created",
                Bound: false,
                RetryCreation: true,
                Error: "directory entry failed",
                CauseCode: "WORKTREE_DIRECTORY_ENTRY_NOT_STARTED")
        };
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        group.SelectedTarget = group.SessionTargets.Single(target => !target.IsMain);

        await InvokeAsync(vm, "CreateSessionInGroupAsync", group);

        Assert.Contains("会话已创建，但未进入工作树", vm.ToastText);
        Assert.Contains("未能进入工作树", vm.ErrorMessage);
        Assert.Contains("可再点一次", vm.ErrorMessage);
    }

    [Fact]
    public async Task CreateWorktreeDialog_UsesTheCurrentBranchAndCreatesTheFirstSession()
    {
        var fake = new FakeWorktreeClient();
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);

        await InvokeAsync(vm, "OpenCreateWorktreeAsync");

        Assert.True(vm.IsCreateWorktreeOpen);
        Assert.Equal(3, vm.CreateWorktreeBranches.Count);
        Assert.Equal("main", vm.SelectedCreateWorktreeBranch?.DisplayName);
        Assert.StartsWith("dsh/", vm.NewWorktreeBranchName);

        var newBranch = vm.NewWorktreeBranchName;
        await InvokeAsync(vm, "CreateWorktreeAndSessionAsync");

        var created = Assert.Single(fake.CreateWorktreeCalls);
        Assert.Equal(WorkspaceId, created.WorkspaceId);
        Assert.Equal("refs/heads/main", created.BaseBranch);
        Assert.Equal(newBranch, created.NewBranch);

        Assert.Equal("wt_new", Assert.Single(fake.CreateCalls).WorktreeId);
        Assert.False(vm.IsCreateWorktreeOpen);
        Assert.Contains("已在工作树中创建会话", vm.ToastText);
        Assert.Empty(vm.ErrorMessage);
    }

    [Fact]
    public async Task CreateWorktreeDialog_BranchConflictStaysOpenWithGuidance()
    {
        var fake = new FakeWorktreeClient
        {
            CreateWorktreeError = new DshRemoteException("WORKTREE_BRANCH_CONFLICT", "exists")
        };
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        await InvokeAsync(vm, "OpenCreateWorktreeAsync");

        await InvokeAsync(vm, "CreateWorktreeAndSessionAsync");

        Assert.True(vm.IsCreateWorktreeOpen);
        Assert.Contains("分支已存在", vm.CreateWorktreeError);
        Assert.Empty(fake.CreateCalls);
    }

    [Fact]
    public async Task CreateWorktreeDialog_RejectsInvalidNamesLocally()
    {
        var fake = new FakeWorktreeClient();
        await using var vm = await LoadAsync(fake);
        var group = vm.WorkspaceChoices.Single(item => item.WorkspaceId == WorkspaceId);
        await RefreshWorktreesAsync(vm, group);
        await InvokeAsync(vm, "OpenCreateWorktreeAsync");

        vm.NewWorktreeBranchName = "bad branch~name";
        await InvokeAsync(vm, "CreateWorktreeAndSessionAsync");

        Assert.True(vm.IsCreateWorktreeOpen);
        Assert.Contains("分支名不合法", vm.CreateWorktreeError);
        Assert.Empty(fake.CreateWorktreeCalls);
        Assert.False(vm.CanSubmitWorktree);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static async Task<MainViewModel> LoadAsync(IDshClient client)
    {
        var vm = new MainViewModel();
        typeof(MainViewModel)
            .GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, client);
        await InvokeAsync(vm, "LoadSessionsAsync", false);
        return vm;
    }

    private static Task RefreshWorktreesAsync(MainViewModel vm, WorkspaceGroupViewModel group)
    {
        var method = typeof(MainViewModel)
            .GetMethod("RefreshWorktreesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(vm, new object[] { group, true })!;
    }

    private static Task InvokeAsync(MainViewModel vm, string methodName, params object?[] arguments)
    {
        var method = typeof(MainViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException($"{nameof(MainViewModel)}.{methodName} was not found");
        return (Task)method.Invoke(vm, arguments)!;
    }

    // ---- fakes -----------------------------------------------------------------------------------

    private class FakePlainClient : IDshClient, IWorkspaceClient
    {
        private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public DshConnectionState State => DshConnectionState.Connected;

        public DshPairingInfo? Pairing => new("demo", 1, "token");

        public event EventHandler<DshConnectionState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(DshPairingInfo pairing, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SessionSummary>>(new[]
            {
                new SessionSummary(MainSessionId, "主会话", @"D:\repo", "m", false, true, false, _now, _now),
                new SessionSummary(WorktreeSessionId, "工作树会话", @"D:\repo\.worktrees\wt_1", "m", false, true, false, _now, _now)
            });

        public Task<SessionHistoryPage> GetHistoryAsync(
            string sessionId,
            long? beforeSeq = null,
            int maxMessages = 80,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionHistoryPage(Array.Empty<SessionEventRecord>(), Cursor: 0, HasMore: false));

        public Task<SessionRuntimeState> GetStateAsync(string sessionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionRuntimeState(0, false, false, Array.Empty<QueuedPrompt>(), Array.Empty<string>()));

        public Task<string> SendPromptAsync(string sessionId, string text, bool steer = false, CancellationToken cancellationToken = default) =>
            Task.FromResult("request-1");

        public Task<string> SendPromptAsync(
            string sessionId,
            string text,
            IReadOnlyList<DshImageAttachment>? images,
            bool steer = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult("request-1");

        public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<SessionEventRecord> ObserveEventsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<DshWorkspaceState> GetWorkspaceStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DshWorkspaceState(
                new[]
                {
                    new DshWorkspace(WorkspaceId, @"D:\repo", "Repo", new[] { MainSessionId, WorktreeSessionId }, _now, _now)
                },
                Array.Empty<string>(),
                Array.Empty<string>()));

        public Task<DshWorkspaceState> ArchiveSessionAsync(string sessionId, bool stopActivity = false, CancellationToken cancellationToken = default) =>
            GetWorkspaceStateAsync(cancellationToken);

        public Task<DshWorkspaceState> UnarchiveSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
            GetWorkspaceStateAsync(cancellationToken);

        public Task<string> CreateSessionAsync(string? workspaceId = null, string? cwd = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("session-new");
    }

    private sealed class FakeWorktreeClient : FakePlainClient, IWorktreeClient
    {
        public List<(string WorkspaceId, string WorktreeId, string RequestId)> CreateCalls { get; } = new();

        public List<(string WorkspaceId, string BaseBranch, string NewBranch)> CreateWorktreeCalls { get; } = new();

        public int TransportFailuresRemaining { get; set; }

        public Exception? CreateError { get; set; }

        public Exception? CreateWorktreeError { get; set; }

        public DshWorktreeSessionCreation CreateResult { get; set; } = new("session-new", Bound: true);

        public Task<IReadOnlyList<DshBranch>> ListWorktreeBranchesAsync(
            string workspaceId,
            bool fetchRemote = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DshBranch>>(new[]
            {
                new DshBranch("main", "refs/heads/main", "local", null, IsCurrent: true, CheckedOut: true),
                new DshBranch("feature/x", "refs/heads/feature/x", "local", null, false, false),
                new DshBranch("main", "refs/remotes/origin/main", "remote", "origin", false, false)
            });

        public Task<DshWorktree> CreateWorktreeAsync(
            string workspaceId,
            string baseBranch,
            string newBranch,
            CancellationToken cancellationToken = default)
        {
            if (CreateWorktreeError is not null)
            {
                throw CreateWorktreeError;
            }

            CreateWorktreeCalls.Add((workspaceId, baseBranch, newBranch));
            return Task.FromResult(new DshWorktree(
                "wt_new",
                workspaceId,
                @"D:\repo\.agents\worktrees\clutch\wt_new",
                newBranch,
                "active",
                "plugin",
                baseBranch,
                "ready"));
        }

        public Task<DshWorkspaceWorktrees> GetWorkspaceWorktreesAsync(
            string workspaceId,
            CancellationToken cancellationToken = default)
        {
            var worktree = new DshWorktree(
                "wt_1",
                WorkspaceId,
                @"D:\repo\.worktrees\wt_1",
                "dsh/login",
                "active",
                "plugin",
                "main",
                "ready");
            var navigation = new DshWorkspaceWorktrees(
                WorkspaceId,
                new[] { worktree },
                new[] { new DshWorktreeBinding(WorkspaceId, "wt_1", WorktreeSessionId, "active") },
                @"D:\repo",
                @"D:\repo",
                "main");
            return Task.FromResult(navigation);
        }

        public Task<DshWorktreeSessionCreation> CreateWorktreeSessionAsync(
            string workspaceId,
            string worktreeId,
            string requestId,
            CancellationToken cancellationToken = default)
        {
            CreateCalls.Add((workspaceId, worktreeId, requestId));
            if (TransportFailuresRemaining > 0)
            {
                TransportFailuresRemaining--;
                throw new DshRemoteException(DshRemoteException.Codes.Transport, "socket reset");
            }

            if (CreateError is not null)
            {
                throw CreateError;
            }

            return Task.FromResult(CreateResult);
        }
    }
}
