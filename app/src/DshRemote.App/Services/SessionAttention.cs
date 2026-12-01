using System.Text.Json;
using System.Text.Json.Serialization;
using DshRemote.Core;

namespace DshRemote.App.Services;

/// <summary>
/// What the phone should say about a session at a glance. Ordered by display priority: the first state
/// that applies wins (see <see cref="SessionAttention.Evaluate"/>).
/// </summary>
public enum SessionAttentionState
{
    /// <summary>Read and idle: no marker at all.</summary>
    Idle = 0,

    /// <summary>The host says a turn is running.</summary>
    Running = 1,

    /// <summary>The agent blocks on the user (approval / question). Wins over running.</summary>
    NeedsInput = 2,

    /// <summary>Finished since the last read: the unread marker.</summary>
    Finished = 3,

    /// <summary>Finished with an error since the last read.</summary>
    Failed = 4
}

/// <summary>
/// Per-session reading state kept by this phone. The host has no notion of "read", so unread is derived
/// from a watermark on the server's own <c>updatedAt</c>: never from the phone clock, which may be wrong
/// (that would either mark everything unread or nothing ever again).
/// </summary>
public sealed class SessionAttentionRecord
{
    /// <summary>When this phone first saw the session (phone clock; housekeeping only).</summary>
    public long FirstSeenAt { get; set; }

    /// <summary>Server <c>updatedAt</c> at the last read. Everything newer is unread.</summary>
    public long LastReadUpdatedAt { get; set; }

    /// <summary>Optional finer watermark (follow / state cursor); 0 when unknown.</summary>
    public long LastReadSeq { get; set; }

    /// <summary><c>running</c> as of the last observation, used to detect "finished while away".</summary>
    public bool LastSeenRunning { get; set; }

    /// <summary>Server <c>updatedAt</c> as of the last observation.</summary>
    public long LastSeenUpdatedAt { get; set; }

    /// <summary>Server time of the last <c>turn/end</c> this phone witnessed (0 when never).</summary>
    public long LastTurnEndAt { get; set; }

    /// <summary>"completed" or "error" for <see cref="LastTurnEndAt"/>; null when unknown.</summary>
    public string? LastTurnEndKind { get; set; }

    /// <summary>
    /// Where the transcript was left last time (<see cref="ReadingLanding"/>): the block identity
    /// (<see cref="ReadingAnchorKind"/>) and how far the viewport was scrolled into it. <see cref="ReadingAnchorKind.None"/>
    /// when this session was never scrolled (or the position could not be captured).
    /// </summary>
    public ReadingAnchorKind AnchorKind { get; set; }

    /// <summary>Turn number or event seq for <see cref="AnchorKind"/>; 0 when unset.</summary>
    public long AnchorValue { get; set; }

    /// <summary>Signed pixels from the anchor block's top to the viewport top (see <see cref="ReadingAnchor"/>).</summary>
    public double AnchorOffset { get; set; }

    /// <summary>Unknown fields written by a newer build survive a round-trip through this one.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>The saved reading position, or <see cref="ReadingAnchor.None"/>.</summary>
    public ReadingAnchor GetAnchor() => AnchorKind == ReadingAnchorKind.None
        ? ReadingAnchor.None
        : new ReadingAnchor(AnchorKind, AnchorValue, AnchorOffset);

    /// <summary>Records a reading position; a no-op for an unusable one so a capture failure cannot erase
    /// the previous position.</summary>
    public void SetAnchor(ReadingAnchor anchor)
    {
        if (!anchor.IsUsable)
        {
            return;
        }

        AnchorKind = anchor.Kind;
        AnchorValue = anchor.Value;
        AnchorOffset = anchor.Offset;
    }

    internal SessionAttentionRecord Clone() => new()
    {
        FirstSeenAt = FirstSeenAt,
        LastReadUpdatedAt = LastReadUpdatedAt,
        LastReadSeq = LastReadSeq,
        LastSeenRunning = LastSeenRunning,
        LastSeenUpdatedAt = LastSeenUpdatedAt,
        LastTurnEndAt = LastTurnEndAt,
        LastTurnEndKind = LastTurnEndKind,
        AnchorKind = AnchorKind,
        AnchorValue = AnchorValue,
        AnchorOffset = AnchorOffset,
        Extra = Extra
    };
}

/// <summary>
/// Pure decision rules for <see cref="SessionAttentionState"/>. Kept free of UI and I/O so the state
/// machine can be unit-tested directly, including its clock-independence.
/// </summary>
public static class SessionAttention
{
    /// <summary>
    /// Decides how a list row should be marked.
    /// <para>
    /// Priority: <see cref="SessionAttentionState.NeedsInput"/> &gt; <see cref="SessionAttentionState.Running"/>
    /// &gt; <see cref="SessionAttentionState.Failed"/> &gt; <see cref="SessionAttentionState.Finished"/>
    /// &gt; <see cref="SessionAttentionState.Idle"/>.
    /// </para>
    /// </summary>
    public static SessionAttentionState Evaluate(
        SessionSummary summary,
        SessionAttentionRecord? record,
        bool hasPendingInteraction)
    {
        if (hasPendingInteraction)
        {
            return SessionAttentionState.NeedsInput;
        }

        if (summary.Running)
        {
            return SessionAttentionState.Running;
        }

        // Never seen before: whatever the session already contains is history, not news. Without this
        // baseline a fresh install (or a new desktop) would mark every historical session unread.
        if (record is null)
        {
            return SessionAttentionState.Idle;
        }

        if (summary.UpdatedAt <= record.LastReadUpdatedAt)
        {
            return SessionAttentionState.Idle;
        }

        return IsFailedSince(record, record.LastReadUpdatedAt)
            ? SessionAttentionState.Failed
            : SessionAttentionState.Finished;
    }

    /// <summary>True when the recorded turn end is an error that happened after <paramref name="watermark"/>.</summary>
    public static bool IsFailedSince(SessionAttentionRecord record, long watermark)
        => record.LastTurnEndAt > watermark &&
           string.Equals(record.LastTurnEndKind, "error", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Refreshes the observation fields after a list refresh and returns the record to persist. A missing
    /// record is baselined as already read (see <see cref="Evaluate"/>).
    /// </summary>
    public static SessionAttentionRecord Observe(SessionSummary summary, SessionAttentionRecord? record, long now)
    {
        if (record is null)
        {
            return new SessionAttentionRecord
            {
                FirstSeenAt = now,
                LastReadUpdatedAt = summary.UpdatedAt,
                LastSeenUpdatedAt = summary.UpdatedAt,
                LastSeenRunning = summary.Running
            };
        }

        record.LastSeenUpdatedAt = summary.UpdatedAt;
        record.LastSeenRunning = summary.Running;
        return record;
    }

    /// <summary>Remembers a <c>turn/end</c> this phone witnessed, so a later list refresh can say "failed".</summary>
    public static SessionAttentionRecord NoteTurnEnd(
        SessionAttentionRecord? record,
        long serverTime,
        string? reasonKind,
        long now)
    {
        record ??= new SessionAttentionRecord { FirstSeenAt = now };

        // Events carry server time, so this stays comparable with `updatedAt`; a stale out-of-order turn
        // end must not overwrite a newer one.
        if (serverTime >= record.LastTurnEndAt)
        {
            record.LastTurnEndAt = serverTime;
            record.LastTurnEndKind = string.IsNullOrWhiteSpace(reasonKind) ? "completed" : reasonKind;
        }

        return record;
    }

    /// <summary>
    /// Marks everything up to <paramref name="serverWatermark"/> as read. The watermark only ever moves
    /// forward, and never to phone time (see the class comment).
    /// </summary>
    public static SessionAttentionRecord MarkRead(
        SessionSummary? summary,
        SessionAttentionRecord? record,
        long serverWatermark,
        long seq = 0)
    {
        record ??= new SessionAttentionRecord
        {
            FirstSeenAt = serverWatermark,
            LastSeenUpdatedAt = summary?.UpdatedAt ?? 0
        };

        var watermark = Math.Max(record.LastReadUpdatedAt, Math.Max(summary?.UpdatedAt ?? 0, serverWatermark));
        record.LastReadUpdatedAt = watermark;
        if (seq > record.LastReadSeq)
        {
            record.LastReadSeq = seq;
        }

        if (summary is not null)
        {
            record.LastSeenUpdatedAt = Math.Max(record.LastSeenUpdatedAt, summary.UpdatedAt);
            record.LastSeenRunning = summary.Running;
        }

        return record;
    }
}
