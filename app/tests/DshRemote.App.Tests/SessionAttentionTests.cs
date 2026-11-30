using DshRemote.App.Services;
using DshRemote.Core;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Pins the attention state machine (docs/session-states.md): first-seen baselining, the watermark rule,
/// priority between pending/running/failed/finished, and the fact that only host time decides — a phone
/// clock that is wrong must never mark the whole list unread (or keep it read forever).
/// </summary>
public sealed class SessionAttentionTests
{
    private const long Minute = 60_000;

    private static SessionSummary Summary(long updatedAt, bool running = false, string id = "s1")
        => new(
            SessionId: id,
            Title: "会话",
            Cwd: @"D:\Code\VibeCoding\DSHRemote",
            Model: "deepseek-v4.1-flash",
            Running: running,
            AgentAvailable: true,
            Blank: false,
            UpdatedAt: updatedAt,
            LastPromptAt: updatedAt - 5_000);

    [Fact]
    public void FirstSight_IsBaselinedAsRead()
    {
        var summary = Summary(10_000);

        var record = SessionAttention.Observe(summary, record: null, now: 999_999);

        Assert.Equal(10_000, record.LastReadUpdatedAt);
        Assert.Equal(10_000, record.LastSeenUpdatedAt);
        Assert.Equal(SessionAttentionState.Idle, SessionAttention.Evaluate(summary, record, hasPendingInteraction: false));
    }

    [Fact]
    public void NewContentAfterTheBaseline_IsFinishedUnread()
    {
        var baseline = SessionAttention.Observe(Summary(10_000), null, 1);
        var later = Summary(10_000 + Minute);

        var record = SessionAttention.Observe(later, baseline, 2);

        Assert.Equal(SessionAttentionState.Finished, SessionAttention.Evaluate(later, record, false));
    }

    [Fact]
    public void SameUpdatedAt_IsNotUnread()
    {
        var summary = Summary(10_000);
        var record = SessionAttention.Observe(summary, null, 1);

        // Strictly greater: a repeated refresh of an unchanged row must not invent an unread marker.
        Assert.Equal(SessionAttentionState.Idle, SessionAttention.Evaluate(summary, record, false));
    }

    [Fact]
    public void PendingInteractionOutranksEverything()
    {
        var summary = Summary(10_000, running: true);
        var record = SessionAttention.Observe(summary, null, 1);

        Assert.Equal(SessionAttentionState.NeedsInput, SessionAttention.Evaluate(summary, record, hasPendingInteraction: true));
    }

    [Fact]
    public void RunningOutranksUnread()
    {
        var summary = Summary(10_000 + Minute, running: true);
        var record = SessionAttention.Observe(Summary(10_000), null, 1);

        Assert.Equal(SessionAttentionState.Running, SessionAttention.Evaluate(summary, record, false));
    }

    [Fact]
    public void FailedTurnAfterTheWatermark_IsFailedUnread()
    {
        var baseline = SessionAttention.Observe(Summary(10_000), null, 1);
        var record = SessionAttention.NoteTurnEnd(baseline, 20_000, "error", now: 2);
        var later = Summary(20_500);

        Assert.Equal(SessionAttentionState.Failed, SessionAttention.Evaluate(later, record, false));
    }

    [Fact]
    public void FailedTurnAlreadyRead_IsOnlyFinished()
    {
        var baseline = SessionAttention.Observe(Summary(10_000), null, 1);
        var failed = SessionAttention.NoteTurnEnd(baseline, 20_000, "error", now: 2);
        var read = SessionAttention.MarkRead(Summary(20_500), failed, serverWatermark: 20_500);
        var later = Summary(20_500 + Minute);

        // The old failure is before the watermark: new output is a plain finish, not a fresh failure.
        Assert.Equal(SessionAttentionState.Finished, SessionAttention.Evaluate(later, read, false));
    }

    [Fact]
    public void NoteTurnEnd_IgnoresStaleOutOfOrderEvents()
    {
        var record = new SessionAttentionRecord();
        record = SessionAttention.NoteTurnEnd(record, 20_000, "error", 1);
        record = SessionAttention.NoteTurnEnd(record, 10_000, "completed", 2);

        Assert.Equal(20_000, record.LastTurnEndAt);
        Assert.Equal("error", record.LastTurnEndKind);
    }

    [Fact]
    public void MarkRead_MovesTheWatermarkForwardOnly()
    {
        var record = SessionAttention.MarkRead(Summary(50_000), null, serverWatermark: 50_000);
        var again = SessionAttention.MarkRead(Summary(10_000), record, serverWatermark: 10_000);

        Assert.Equal(50_000, again.LastReadUpdatedAt);
    }

    [Fact]
    public void ReadingClearsTheUnreadMarker()
    {
        var baseline = SessionAttention.Observe(Summary(10_000), null, 1);
        var later = Summary(10_000 + Minute);
        var unread = SessionAttention.Observe(later, baseline, 2);
        Assert.Equal(SessionAttentionState.Finished, SessionAttention.Evaluate(later, unread, false));

        var read = SessionAttention.MarkRead(later, unread, serverWatermark: later.UpdatedAt);

        Assert.Equal(SessionAttentionState.Idle, SessionAttention.Evaluate(later, read, false));
    }

    [Fact]
    public void PhoneClock_DoesNotInfluenceTheVerdict()
    {
        var summary = Summary(10_000);
        // A phone clock one year behind, one year ahead: the record's FirstSeenAt/bookkeeping moves, the
        // watermark rule (host updatedAt) does not.
        var behind = SessionAttention.Observe(summary, null, now: 1);
        var ahead = SessionAttention.Observe(summary, null, now: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var later = Summary(20_000);
        Assert.Equal(
            SessionAttention.Evaluate(later, SessionAttention.Observe(later, behind, 2), false),
            SessionAttention.Evaluate(later, SessionAttention.Observe(later, ahead, 3), false));
        Assert.Equal(SessionAttentionState.Finished, SessionAttention.Evaluate(later, behind, false));
    }
}
