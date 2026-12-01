using System.Diagnostics;
using System.Reflection;
using DshRemote.App.Services;
using DshRemote.App.ViewModels;
using DshRemote.Core;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Regression tests for the session list's status markers (docs/session-states-ui.md): the row projection
/// the XAML binds to must agree with the attention state machine, and reading a session must clear its
/// marker. Uses the demo client so the whole chain runs without a desktop.
/// </summary>
[Collection(AppHostStateCollection.Name)]
public sealed class SessionStateProjectionTests : IDisposable
{
    private const string IdleSessionId = "sess-demo-d4e5f6";
    private const string SecondIdleSessionId = "sess-demo-7890ab";

    private readonly string _stateDirectory =
        Path.Combine(Path.GetTempPath(), "dshremote-attention-tests-" + Guid.NewGuid().ToString("N"));

    public SessionStateProjectionTests()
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
    public async Task IdleSession_IsNotUnreadAfterTheFirstListing()
    {
        await using var vm = await CreateConnectedAsync();

        var row = Row(vm, IdleSessionId);

        Assert.Equal(SessionAttentionState.Idle, row.State);
        Assert.False(row.IsUnread);
        Assert.False(row.HasStateBadge);
        Assert.False(row.HasAnyState);
    }

    [Fact]
    public async Task UnreadSession_PaintsTheRowAndCounts()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, IdleSessionId);

        await RefreshAsync(vm);

        var row = Row(vm, IdleSessionId);
        Assert.Equal(SessionAttentionState.Finished, row.State);
        Assert.True(row.IsUnread);
        Assert.True(row.IsUnreadFinished);
        Assert.True(row.HasAnyState);
        // Finished-but-unread deliberately does not take the badge: it would eat the title's width.
        Assert.False(row.HasStateBadge);
        Assert.Contains("完成未读", row.AutomationName);

        Assert.Contains(vm.WorkspaceChoices, group => group.UnreadCount >= 1);
        Assert.True(vm.HasUnreadEntry);
        Assert.Contains("待查看", vm.UnreadEntryText);
    }

    [Fact]
    public async Task FailedSession_ShowsTheFailureBadge()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, IdleSessionId, turnEndKind: "error");

        await RefreshAsync(vm);

        var row = Row(vm, IdleSessionId);
        Assert.Equal(SessionAttentionState.Failed, row.State);
        Assert.True(row.IsUnreadFailed);
        Assert.True(row.HasStateBadge);
        Assert.Equal("失败", row.StateBadgeText);
    }

    [Fact]
    public async Task ReadingTheSession_ClearsTheMarker()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, IdleSessionId);
        await RefreshAsync(vm);
        Assert.True(Row(vm, IdleSessionId).IsUnread);

        Invoke(vm, "MarkSessionRead", IdleSessionId, 0L);

        var row = Row(vm, IdleSessionId);
        Assert.Equal(SessionAttentionState.Idle, row.State);
        Assert.False(row.IsUnread);
        Assert.False(vm.HasUnreadEntry);
    }

    [Fact]
    public async Task UnreadOnlyFilter_NarrowsTheRenderedList()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, IdleSessionId);
        SeedUnread(vm, SecondIdleSessionId);
        await RefreshAsync(vm);

        vm.ToggleUnreadOnlyCommand.Execute(null);

        Assert.True(vm.IsUnreadOnly);
        Assert.NotEmpty(vm.VisibleSessions);
        Assert.All(vm.VisibleSessions, session => Assert.True(session.IsUnread));

        vm.ToggleUnreadOnlyCommand.Execute(null);

        Assert.False(vm.IsUnreadOnly);
        Assert.Equal(RowCountForWorkspace(vm), vm.VisibleSessions.Count);
    }

    [Fact]
    public async Task AttentionSurvivesARestart()
    {
        string sessionId;
        await using (var first = await CreateConnectedAsync())
        {
            SeedUnread(first, IdleSessionId);
            await RefreshAsync(first);
            sessionId = IdleSessionId;
            Assert.True(Row(first, sessionId).IsUnread);
        }

        // A second view-model over the same pairing hydrates from the same attention document.
        await using var second = await CreateConnectedAsync();
        await RefreshAsync(second);
        Assert.True(Row(second, sessionId).IsUnread);
    }

    [Fact]
    public async Task UnreadSession_OpensOnItsNewestTurn()
    {
        await using var vm = await CreateConnectedAsync();
        SeedUnread(vm, IdleSessionId);
        await RefreshAsync(vm);

        await OpenAsync(vm, IdleSessionId);

        // The landing decision is taken before MarkSessionRead, i.e. while the session is still unread
        // (docs/session-landing.md). Losing that ordering would silently put the reader at the bottom.
        Assert.NotNull(vm.CurrentSession);
        Assert.Equal(ReadingLandingMode.NewestTurn, vm.CurrentSession!.Landing.Mode);
    }

    [Fact]
    public async Task ReadSessionWithASavedPosition_ResumesThere()
    {
        await using var vm = await CreateConnectedAsync();
        await RefreshAsync(vm);
        SeedAnchor(vm, IdleSessionId, new ReadingAnchor(ReadingAnchorKind.Seq, 7, 96));

        await OpenAsync(vm, IdleSessionId);

        Assert.NotNull(vm.CurrentSession);
        Assert.Equal(ReadingLandingMode.Resume, vm.CurrentSession!.Landing.Mode);
        Assert.Equal(ReadingAnchorKind.Seq, vm.CurrentSession!.Landing.Anchor.Kind);
        Assert.Equal(7, vm.CurrentSession!.Landing.Anchor.Value);
        Assert.Equal(96, vm.CurrentSession!.Landing.Anchor.Offset);
    }

    [Fact]
    public async Task ReportingAReadingPosition_PersistsItAcrossARestart()
    {
        await using (var first = await CreateConnectedAsync())
        {
            await RefreshAsync(first);
            var session = await OpenAsync(first, IdleSessionId);
            session.SetReadingAnchor(new ReadingAnchor(ReadingAnchorKind.Turn, 3, 40));
            AttentionStore(first)?.Save();
        }

        await using var second = await CreateConnectedAsync();
        var restored = AttentionStore(second)?.Get(IdleSessionId)?.GetAnchor();

        Assert.NotNull(restored);
        Assert.Equal(ReadingAnchorKind.Turn, restored!.Value.Kind);
        Assert.Equal(3, restored.Value.Value);
        Assert.Equal(40, restored.Value.Offset);
    }

    [Fact]
    public async Task NewestTurnAnchor_ResolvesAgainstTheRealProjection()
    {
        await using var vm = await CreateConnectedAsync();
        await RefreshAsync(vm);
        var session = await OpenAsync(vm, IdleSessionId);

        // The anchor must name the last fold of the real (folded) timeline, and resolving it must return that
        // very block — otherwise a landing would silently fall back to another turn.
        var anchor = ReadingLanding.NewestTurnAnchor(session.Timeline);
        Assert.True(anchor.IsUsable);
        Assert.Equal(ReadingAnchorKind.Turn, anchor.Kind);

        var newestFoldIndex = session.Timeline
            .Select((block, index) => (block, index))
            .Last(pair => pair.block is ChatTurnViewModel)
            .index;
        Assert.Equal(((ChatTurnViewModel)session.Timeline[newestFoldIndex]).Turn, anchor.Value);
        Assert.Equal(newestFoldIndex, ReadingLanding.IndexOf(session.Timeline, anchor));
    }

    // ---- Helpers -----------------------------------------------------------------------------------

    private static SessionListViewModel Row(MainViewModel vm, string sessionId)
        => vm.Sessions.Single(session => session.SessionId == sessionId);

    private static int RowCountForWorkspace(MainViewModel vm)
        => vm.SelectedWorkspaceGroup?.Sessions.Count ?? 0;

    /// <summary>Pretends the phone read the session before its current content: that is what marks it unread.</summary>
    private static void SeedUnread(MainViewModel vm, string sessionId, string? turnEndKind = null)
    {
        var store = AttentionStore(vm);
        Assert.NotNull(store);
        var record = new SessionAttentionRecord
        {
            FirstSeenAt = 1,
            LastReadUpdatedAt = 1,
            LastSeenUpdatedAt = 1,
            LastSeenRunning = false
        };
        if (turnEndKind is not null)
        {
            // Host time, in the future of the watermark: the failure happened after the last read.
            record.LastTurnEndAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            record.LastTurnEndKind = turnEndKind;
        }

        store!.Put(sessionId, record);
    }

    /// <summary>Seeds a saved reading position on an otherwise read session (watermark at the current content).</summary>
    private static void SeedAnchor(MainViewModel vm, string sessionId, ReadingAnchor anchor)
    {
        var store = AttentionStore(vm);
        Assert.NotNull(store);
        var summary = Row(vm, sessionId).Summary;
        var record = store!.Get(sessionId) ?? new SessionAttentionRecord
        {
            FirstSeenAt = 1,
            LastSeenUpdatedAt = summary.UpdatedAt,
            LastSeenRunning = summary.Running
        };

        // Read up to the newest content, so the only thing left to decide is the saved position.
        record.LastReadUpdatedAt = summary.UpdatedAt;
        record.LastSeenUpdatedAt = summary.UpdatedAt;
        record.LastSeenRunning = summary.Running;
        record.SetAnchor(anchor);
        store.Put(sessionId, record);
    }

    private static async Task<SessionViewModel> OpenAsync(MainViewModel vm, string sessionId)
    {
        await InvokeAsync(vm, "OpenSessionAsync", Row(vm, sessionId));
        return vm.CurrentSession ?? throw new InvalidOperationException("session did not open");
    }

    private static SessionAttentionStore? AttentionStore(MainViewModel vm)
        => (SessionAttentionStore?)typeof(MainViewModel)
            .GetField("_attention", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(vm);

    private static async Task<MainViewModel> CreateConnectedAsync()
    {
        var vm = new MainViewModel();
        vm.DemoPreviewCommand.Execute(null);
        await WaitUntilAsync(
            () => vm.IsConnected && vm.WorkspaceChoices.Count > 0 && !vm.IsListingSessions,
            "demo connection + workspace list");
        return vm;
    }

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
