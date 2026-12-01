using DshRemote.App.ViewModels;

namespace DshRemote.App.Services;

/// <summary>Where the transcript should be scrolled when a chat page opens.</summary>
public enum ReadingLandingMode
{
    /// <summary>Newest content: the historical behaviour (and the only sane choice for a running turn).</summary>
    Tail = 0,

    /// <summary>Unread session: the newest turn's output, so the answer is read from its beginning.</summary>
    NewestTurn = 1,

    /// <summary>Half-read session: back to the block that was at the top of the viewport last time.</summary>
    Resume = 2
}

/// <summary>
/// How a saved reading position names a transcript block. Turn/Seq are the two durable identities the
/// projection already has: a flat <c>Timeline</c> index would move when an older page is prepended, and the
/// distance from the bottom moves whenever new content lands.
/// </summary>
public enum ReadingAnchorKind
{
    None = 0,

    /// <summary><see cref="ChatTurnViewModel.Turn"/> (a collapsed turn fold).</summary>
    Turn = 1,

    /// <summary><see cref="ChatMessageViewModel.Seq"/> (a user / assistant / system / compaction row).</summary>
    Seq = 2
}

/// <summary>
/// A saved reading position: a block identity plus how far the viewport was scrolled into it.
/// <para>
/// <see cref="Offset"/> is signed, in content pixels, relative to the block's top:
/// <c>Offset = viewportTop - blockTop</c>. Positive means the block starts above the viewport (the row is
/// partly scrolled past), negative means the viewport sits above the block (it starts below the top edge).
/// </para>
/// </summary>
public readonly record struct ReadingAnchor(ReadingAnchorKind Kind, long Value, double Offset)
{
    public static ReadingAnchor None => new(ReadingAnchorKind.None, 0, 0);

    public bool IsUsable => Kind != ReadingAnchorKind.None;
}

/// <summary>The landing decision for one open, plus the saved position it may resume from.</summary>
public readonly record struct LandingPlan(ReadingLandingMode Mode, ReadingAnchor Anchor)
{
    public static LandingPlan Tail => new(ReadingLandingMode.Tail, ReadingAnchor.None);

    public static LandingPlan NewestTurn => new(ReadingLandingMode.NewestTurn, ReadingAnchor.None);

    public static LandingPlan Resume(ReadingAnchor anchor) => new(ReadingLandingMode.Resume, anchor);

    public bool IsTail => Mode == ReadingLandingMode.Tail;
}

/// <summary>
/// Decides where a chat page lands and resolves a saved anchor against the current transcript. Pure logic:
/// no UI, no I/O, no media — the view only measures pixels (docs/session-landing.md).
/// </summary>
public static class ReadingLanding
{
    /// <summary>
    /// Gap left above a freshly landed block. Without it the block's top edge sits exactly on the viewport
    /// edge and looks clipped.
    /// </summary>
    public const double LeadPixels = 8;

    /// <summary>
    /// The landing rule, in priority order:
    /// <list type="number">
    /// <item>running → <see cref="ReadingLandingMode.Tail"/>: there is no finished output to start from, and the
    /// live tail is what the user opened the session to watch (decided 2026-12-01).</item>
    /// <item>unread (finished / failed / waiting on the user) → <see cref="ReadingLandingMode.NewestTurn"/>: the
    /// last answer, or the prompt of a turn that has not produced one yet.</item>
    /// <item>a saved position → <see cref="ReadingLandingMode.Resume"/>.</item>
    /// <item>otherwise → <see cref="ReadingLandingMode.Tail"/>, exactly as before this feature.</item>
    /// </list>
    /// </summary>
    public static LandingPlan Decide(SessionAttentionState state, bool running, ReadingAnchor saved)
    {
        if (running || state == SessionAttentionState.Running)
        {
            return LandingPlan.Tail;
        }

        if (state is SessionAttentionState.Finished or SessionAttentionState.Failed or SessionAttentionState.NeedsInput)
        {
            return LandingPlan.NewestTurn;
        }

        return saved.IsUsable ? LandingPlan.Resume(saved) : LandingPlan.Tail;
    }

    /// <summary>
    /// Anchor for "the last round's output": the newest identified block. That is normally the newest turn
    /// fold, whose header ("已完成 · 1m23s") is immediately followed by the final answer; when a turn has
    /// started but produced no fold yet it is the prompt that opened it.
    /// </summary>
    public static ReadingAnchor NewestTurnAnchor(IReadOnlyList<object> blocks)
    {
        for (var index = blocks.Count - 1; index >= 0; index--)
        {
            if (IdentityOf(blocks[index]) is { } identity)
            {
                return new ReadingAnchor(identity.Kind, identity.Value, -LeadPixels);
            }
        }

        return ReadingAnchor.None;
    }

    /// <summary>
    /// Index of the block a saved anchor refers to, or the nearest earlier one when that exact block is gone
    /// (a compaction rewrote the surface, or the page window starts after it). <c>-1</c> when nothing usable
    /// is in the loaded window.
    /// </summary>
    public static int IndexOf(IReadOnlyList<object> blocks, ReadingAnchor anchor)
    {
        if (!anchor.IsUsable || blocks.Count == 0)
        {
            return -1;
        }

        var earlier = -1;
        for (var index = 0; index < blocks.Count; index++)
        {
            if (IdentityOf(blocks[index]) is not { } identity || identity.Kind != anchor.Kind)
            {
                continue;
            }

            if (identity.Value == anchor.Value)
            {
                return index;
            }

            if (identity.Value < anchor.Value)
            {
                earlier = index;
                continue;
            }

            // Identities ascend with the transcript, so nothing later can match.
            break;
        }

        return earlier;
    }

    /// <summary>Block identity for anchoring, or <c>null</c> for rows without a durable one.</summary>
    public static (ReadingAnchorKind Kind, long Value)? IdentityOf(object block) => block switch
    {
        ChatTurnViewModel turn when turn.Turn > 0 => (ReadingAnchorKind.Turn, turn.Turn),
        ChatMessageViewModel message when message.Seq is > 0 => (ReadingAnchorKind.Seq, message.Seq!.Value),
        _ => null
    };
}
