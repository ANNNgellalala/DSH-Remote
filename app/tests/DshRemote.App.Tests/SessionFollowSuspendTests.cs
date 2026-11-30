using System.Runtime.CompilerServices;
using System.Threading.Channels;
using DshRemote.App.Platform;
using DshRemote.App.ViewModels;
using DshRemote.Core;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Regression tests for backgrounding a chat: the live <c>session/follow</c> subscription must close
/// while the app is not visible (nobody reads it, and streaming a whole agent run into the phone's
/// WebSocket is what produced the backlog / starved heartbeat reported in
/// <c>docs/issue-20261130-live-stream-heartbeat.md</c>), then re-open on return without spending the
/// retry budget and without declaring the chat abandoned.
/// </summary>
[Collection("Avalonia")]
public sealed class SessionFollowSuspendTests : IDisposable
{
    public SessionFollowSuspendTests()
    {
        // Other suites assume a foreground app; start each test from a known state.
        PlatformServices.AppForeground = true;
    }

    public void Dispose() => PlatformServices.AppForeground = true;

    /// <summary>
    /// A host that never reports lifecycle state (desktop, generic head, tests) must keep streaming: the
    /// default is "visible", so a missing <c>OnResume</c> cannot silently suspend live updates. Regression
    /// for a default-false flag that made <see cref="SessionViewModel"/> pause its subscription on every
    /// non-Android head.
    /// </summary>
    [Fact]
    public void ForegroundHasAFieldInitializerOfTrue()
    {
        // Static state is shared with the other cases in this class, so assert the *declaration* rather
        // than the current value: a regression to `private static bool _appForeground;` (implicit false)
        // would make every non-Android head pause its live subscription.
        var field = typeof(PlatformServices).GetField(
            "_appForeground",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(field);
        Assert.True((bool)field!.GetValue(null)!, "AppForeground must default to true (visible)");
    }

    [Fact]
    public async Task DefaultVisible_KeepsTheSubscriptionOpen()
    {
        PlatformServices.AppForeground = true;
        var client = new SuspendProbeClient();
        await using var session = await OpenAsync(client);
        await session.LoadAsync();

        await WaitUntilAsync(() => client.ActiveFollowStreams == 1);
        Assert.False(session.IsFollowSuspended);
        Assert.Equal(1, client.FollowCalls);
    }

    [Fact]
    public async Task Backgrounding_ClosesTheLiveSubscription_WithoutSpendingRetries()
    {
        var client = new SuspendProbeClient();
        await using var session = await OpenAsync(client);
        await session.LoadAsync();
        await WaitUntilAsync(() => client.FollowCalls >= 1);
        await WaitUntilAsync(() => client.ActiveFollowStreams == 1);

        PlatformServices.AppForeground = false;

        // The pass is cancelled and its enumerator disposed: the server-side subscription is released.
        await WaitUntilAsync(() => client.ActiveFollowStreams == 0);
        Assert.True(session.IsFollowSuspended);
        Assert.Equal(0, session.FollowRetryCount);
        Assert.False(session.IsFollowAbandoned);
        Assert.Equal(1, client.FollowCalls);
    }

    [Fact]
    public async Task ReturningToForeground_Resubscribes()
    {
        var client = new SuspendProbeClient();
        await using var session = await OpenAsync(client);
        await session.LoadAsync();
        await WaitUntilAsync(() => client.ActiveFollowStreams == 1);

        PlatformServices.AppForeground = false;
        await WaitUntilAsync(() => client.ActiveFollowStreams == 0);

        PlatformServices.AppForeground = true;

        await WaitUntilAsync(() => client.FollowCalls >= 2);
        await WaitUntilAsync(() => client.ActiveFollowStreams == 1);
        Assert.False(session.IsFollowSuspended);
        Assert.Equal(0, session.FollowRetryCount);
        Assert.False(session.IsFollowAbandoned);
    }

    [Fact]
    public async Task BackgroundedSubscription_IsNotCountedAsAFailure()
    {
        var client = new SuspendProbeClient();
        await using var session = await OpenAsync(client);
        session.FollowAbandoned += (_, _) => throw new Xunit.Sdk.XunitException("backgrounding must not abandon the chat");
        await session.LoadAsync();
        await WaitUntilAsync(() => client.ActiveFollowStreams == 1);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            PlatformServices.AppForeground = false;
            await WaitUntilAsync(() => client.ActiveFollowStreams == 0);
            PlatformServices.AppForeground = true;
            await WaitUntilAsync(() => client.ActiveFollowStreams == 1);
        }

        Assert.Equal(0, session.FollowRetryCount);
        Assert.Equal(4, client.FollowCalls);
    }

    private static async Task<SessionViewModel> OpenAsync(IDshClient client)
    {
        var summary = new SessionSummary(
            "sess-suspend",
            "后台暂停测试",
            @"D:\Code\VibeCoding\DSHRemote",
            "deepseek-v4.1-flash",
            Running: false,
            AgentAvailable: true,
            Blank: false,
            UpdatedAt: 0,
            LastPromptAt: 0);
        var session = new SessionViewModel(
            client,
            summary,
            new RelayCommand(() => { }),
            new InteractionHub(),
            new SettingsViewModel())
        {
            FollowRetryDelayOverride = (_, _) => Task.CompletedTask
        };
        await Task.Yield();
        return session;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var started = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - started > timeoutMs)
            {
                throw new TimeoutException("condition was not reached in time");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>Host whose follow stream stays open until its token is cancelled, like the real mux stream.</summary>
    private sealed class SuspendProbeClient : IDshClient, ISessionFollowClient
    {
        private readonly Channel<SessionEventRecord> _live = Channel.CreateUnbounded<SessionEventRecord>();
        private int _followCalls;
        private int _active;
        private long _seq;

        public int FollowCalls => Volatile.Read(ref _followCalls);

        public int ActiveFollowStreams => Volatile.Read(ref _active);

        public DshConnectionState State => DshConnectionState.Connected;

        public DshPairingInfo? Pairing => null;

#pragma warning disable CS0067 // connection state changes are not scripted
        public event EventHandler<DshConnectionState>? StateChanged;
#pragma warning restore CS0067

        public Task ConnectAsync(DshPairingInfo pairing, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync() => Task.CompletedTask;

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SessionSummary>>(Array.Empty<SessionSummary>());

        public Task<SessionHistoryPage> GetHistoryAsync(
            string sessionId,
            long? beforeSeq = null,
            int maxMessages = 80,
            CancellationToken cancellationToken = default)
            => Task.FromResult(EmptyPage());

        public Task<SessionHistoryPage> GetLatestHistoryAsync(
            string sessionId,
            int maxMessages = 30,
            CancellationToken cancellationToken = default)
            => Task.FromResult(EmptyPage());

        public Task<SessionSnapshot> OpenSessionAsync(
            string sessionId,
            int maxMessages = 80,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionSnapshot(Array.Empty<SessionEventRecord>(), 0, false, StateSnapshot()));

        public Task<SessionRuntimeState> GetStateAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(StateSnapshot());

        public Task<string> SendPromptAsync(string sessionId, string text, bool steer = false, CancellationToken cancellationToken = default)
            => Task.FromResult("req-1");

        public Task<string> SendPromptAsync(
            string sessionId,
            string text,
            IReadOnlyList<DshImageAttachment>? images,
            bool steer = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult("req-1");

        public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<SessionEventRecord> FollowEventsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _followCalls);
            Interlocked.Increment(ref _active);
            try
            {
                yield return new SessionEventRecord(
                    Interlocked.Increment(ref _seq),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    "turn/start",
                    default,
                    "{}");

                await foreach (var record in _live.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return record;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async IAsyncEnumerable<SessionEventRecord> ObserveEventsAsync(
            string sessionId,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // The chat under test runs in follow mode; the observe fallback just stays idle.
            await Task.CompletedTask;
            yield break;
        }

        public Task SteerAsync(string sessionId, string text, CancellationToken cancellationToken = default)
            => Task.CompletedTask;        public Task UpdateQueueAsync(
            string sessionId,
            string itemId,
            QueueEditAction action,
            string? text = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static SessionHistoryPage EmptyPage() => new(Array.Empty<SessionEventRecord>(), 0, false, false, null);

        private static SessionRuntimeState StateSnapshot() => new(
            Cursor: 0,
            Active: false,
            Running: false,
            Queue: Array.Empty<QueuedPrompt>(),
            PendingInput: Array.Empty<string>());
    }
}
