using System.Diagnostics;
using System.Reflection;
using DshRemote.App.Services;
using DshRemote.App.ViewModels;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Regression tests for the session list's row-area surface (docs/session-states.md §6.5). The list used
/// to have three independent visibility flags: the unread filter repointed the rows at every workspace
/// while the "this workspace is empty" hint kept reading the selected workspace, so an empty workspace
/// showed the hint on top of the cross-workspace unread rows. The surface is now one computed value, and
/// these tests pin both the pure matrix and the state that used to desync.
/// </summary>
[Collection(AppHostStateCollection.Name)]
public sealed class SessionListSurfaceTests : IDisposable
{
    /// <summary>Belongs to the demo's ws-demo-arc workspace.</summary>
    private const string UnreadSessionId = "sess-demo-d4e5f6";

    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "dshremote-surface-tests-" + Guid.NewGuid().ToString("N"));

    public SessionListSurfaceTests()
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

    [Theory]
    [InlineData(false, 0, false, SessionListSurface.WorkspaceEmpty)]
    [InlineData(false, 0, true, SessionListSurface.Content)]
    [InlineData(false, 4, false, SessionListSurface.Content)]
    [InlineData(true, 0, false, SessionListSurface.UnreadEmpty)]
    [InlineData(true, 0, true, SessionListSurface.UnreadEmpty)]
    [InlineData(true, 7, false, SessionListSurface.Content)]
    public void Resolve_CoversEveryCombination(
        bool unreadOnly,
        int visibleCount,
        bool hasArchived,
        SessionListSurface expected)
    {
        Assert.Equal(expected, SessionListSurfacePolicy.Resolve(unreadOnly, visibleCount, hasArchived));
    }

    [Fact]
    public async Task UnreadFilterOnAnEmptyWorkspace_ShowsOnlyTheRows()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, UnreadSessionId);
        await RefreshAsync(vm);

        SelectEmptyWorkspace(vm);
        Assert.Equal(SessionListSurface.WorkspaceEmpty, vm.ListSurface);
        Assert.True(vm.ShowWorkspaceEmpty);

        // The reported repro: open "N 个待查看" while the selected workspace has no sessions.
        vm.ToggleUnreadOnlyCommand.Execute(null);

        Assert.True(vm.IsUnreadOnly);
        Assert.NotEmpty(vm.VisibleSessions);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);
        Assert.True(vm.ShowSessionList);
        Assert.False(vm.ShowWorkspaceEmpty);
        Assert.False(vm.ShowUnreadFilterEmpty);
        AssertExactlyOneSurface(vm);
    }

    [Fact]
    public async Task SwitchingPages_DoesNotResurrectTheWorkspaceEmptyState()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, UnreadSessionId);
        await RefreshAsync(vm);
        SelectEmptyWorkspace(vm);
        vm.ToggleUnreadOnlyCommand.Execute(null);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);

        // A page round-trip must not re-evaluate the old workspace-scoped predicate.
        vm.OpenSettingsCommand.Execute(null);
        Assert.Equal(AppPage.Settings, vm.Page);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);
        Assert.False(vm.ShowWorkspaceEmpty);

        vm.CloseSettingsCommand.Execute(null);
        Assert.Equal(AppPage.Sessions, vm.Page);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);
        Assert.True(vm.ShowSessionList);
        AssertExactlyOneSurface(vm);
    }

    [Fact]
    public async Task WhenTheLastUnreadIsRead_TheFilterShowsItsOwnEmptySurface()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, UnreadSessionId);
        await RefreshAsync(vm);
        vm.ToggleUnreadOnlyCommand.Execute(null);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);

        Invoke(vm, "MarkSessionRead", UnreadSessionId, 0L);

        Assert.Empty(vm.VisibleSessions);
        Assert.Equal(SessionListSurface.UnreadEmpty, vm.ListSurface);
        Assert.True(vm.ShowUnreadFilterEmpty);
        Assert.False(vm.ShowWorkspaceEmpty);
        Assert.False(vm.ShowSessionList);
        AssertExactlyOneSurface(vm);
    }

    [Fact]
    public async Task LeavingTheUnreadFilter_RestoresTheEmptyWorkspaceSurface()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, UnreadSessionId);
        await RefreshAsync(vm);
        SelectEmptyWorkspace(vm);

        vm.ToggleUnreadOnlyCommand.Execute(null);
        Assert.Equal(SessionListSurface.Content, vm.ListSurface);

        vm.ToggleUnreadOnlyCommand.Execute(null);

        Assert.False(vm.IsUnreadOnly);
        Assert.Equal(SessionListSurface.WorkspaceEmpty, vm.ListSurface);
        Assert.True(vm.ShowWorkspaceEmpty);
        AssertExactlyOneSurface(vm);
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    /// <summary>A host workspace with no sessions at all, like the one in the report.</summary>
    private static void SelectEmptyWorkspace(MainViewModel vm)
    {
        var empty = new WorkspaceGroupViewModel("ws-test-empty", "空工作区", @"W:\empty");
        vm.WorkspaceChoices.Add(empty);
        vm.SelectedWorkspaceGroup = empty;
    }

    private static void AssertExactlyOneSurface(MainViewModel vm)
    {
        var visible = new[] { vm.ShowSessionList, vm.ShowWorkspaceEmpty, vm.ShowUnreadFilterEmpty };
        Assert.Single(visible, flag => flag);
    }

    private static async Task<MainViewModel> CreateConnectedAsync()
    {
        var vm = new MainViewModel();
        vm.DemoPreviewCommand.Execute(null);
        await WaitUntilAsync(
            () => vm.IsConnected && vm.WorkspaceChoices.Count > 0 && !vm.IsListingSessions,
            "demo connection + workspace list");
        return vm;
    }

    /// <summary>Pretends the phone read the session before its current content: that is what marks it unread.</summary>
    private static void SeedUnread(MainViewModel vm, string sessionId)
    {
        var store = AttentionStore(vm);
        Assert.NotNull(store);
        store!.Put(
            sessionId,
            new SessionAttentionRecord
            {
                FirstSeenAt = 1,
                LastReadUpdatedAt = 1,
                LastSeenUpdatedAt = 1,
                LastSeenRunning = false
            });
    }

    private static SessionAttentionStore? AttentionStore(MainViewModel vm)
        => (SessionAttentionStore?)typeof(MainViewModel)
            .GetField("_attention", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(vm);

    private static Task RefreshAsync(MainViewModel vm) => InvokeAsync(vm, "LoadSessionsAsync", false);

    private static Task InvokeAsync(MainViewModel vm, string methodName, params object?[] arguments)
    {
        var method = typeof(MainViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException($"{nameof(MainViewModel)}.{methodName} was not found");
        return (Task)(method.Invoke(vm, arguments)
                      ?? throw new InvalidOperationException($"{methodName} returned null"));
    }

    private static void Invoke(MainViewModel vm, string methodName, params object?[] arguments)
    {
        var method = typeof(MainViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException($"{nameof(MainViewModel)}.{methodName} was not found");
        method.Invoke(vm, arguments);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMs = 15_000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"Timed out waiting for: {description}");
            }

            await Task.Delay(20);
        }
    }
}
