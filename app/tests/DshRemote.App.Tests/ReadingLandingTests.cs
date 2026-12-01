using DshRemote.App.Services;
using DshRemote.App.ViewModels;
using Xunit;

namespace DshRemote.App.Tests;

/// <summary>
/// Pins the landing rule of docs/session-landing.md: a running session still opens at the bottom (there is no
/// finished output to start from), an unread one opens on the newest turn's output, a read one resumes the
/// saved position, and everything else keeps the historical tail behaviour.
/// <para>
/// Anchors must survive the things that move a transcript: block indices shift when an older page is
/// prepended, so the anchor names a block (turn / seq) and falls back to the nearest earlier one.
/// </para>
/// </summary>
public sealed class ReadingLandingTests
{
    [Fact]
    public void RunningSession_OpensAtTheBottom()
    {
        var plan = ReadingLanding.Decide(
            SessionAttentionState.Finished,
            running: true,
            new ReadingAnchor(ReadingAnchorKind.Turn, 7, 0));

        Assert.Equal(ReadingLandingMode.Tail, plan.Mode);
    }

    [Theory]
    [InlineData(SessionAttentionState.Finished)]
    [InlineData(SessionAttentionState.Failed)]
    [InlineData(SessionAttentionState.NeedsInput)]
    public void UnreadSession_OpensOnTheNewestTurn(SessionAttentionState state)
    {
        // Even a saved position loses to "you have not read this yet": the new answer is what the open is for.
        var plan = ReadingLanding.Decide(state, running: false, new ReadingAnchor(ReadingAnchorKind.Seq, 12, 240));

        Assert.Equal(ReadingLandingMode.NewestTurn, plan.Mode);
    }

    [Fact]
    public void ReadSessionWithAPosition_Resumes()
    {
        var saved = new ReadingAnchor(ReadingAnchorKind.Seq, 42, 128);

        var plan = ReadingLanding.Decide(SessionAttentionState.Idle, running: false, saved);

        Assert.Equal(ReadingLandingMode.Resume, plan.Mode);
        Assert.Equal(saved, plan.Anchor);
    }

    [Fact]
    public void ReadSessionWithoutAPosition_OpensAtTheBottom()
    {
        var plan = ReadingLanding.Decide(SessionAttentionState.Idle, running: false, ReadingAnchor.None);

        Assert.Equal(ReadingLandingMode.Tail, plan.Mode);
    }

    [Fact]
    public void NewestTurnAnchor_PrefersTheNewestFold()
    {
        var blocks = new object[]
        {
            Prompt("第一轮", 10),
            Fold(1),
            Prompt("第二轮", 30),
            Fold(2),
            Prompt("第三轮", 50),
            Fold(3)
        };

        var anchor = ReadingLanding.NewestTurnAnchor(blocks);

        Assert.Equal(ReadingAnchorKind.Turn, anchor.Kind);
        Assert.Equal(3, anchor.Value);
        // A small lead so the fold header is not clipped at the top edge.
        Assert.Equal(-ReadingLanding.LeadPixels, anchor.Offset);
    }

    [Fact]
    public void NewestTurnAnchor_FallsBackToTheNewestIdentifiedRow()
    {
        // A turn has started but produced no fold yet: the prompt that opened it is the newest output.
        var blocks = new object[] { Prompt("第一轮", 10), Fold(1), Prompt("第二轮", 30) };

        var anchor = ReadingLanding.NewestTurnAnchor(blocks);

        Assert.Equal(ReadingAnchorKind.Seq, anchor.Kind);
        Assert.Equal(30, anchor.Value);
    }

    [Fact]
    public void NewestTurnAnchor_IsEmptyWithoutIdentifiedRows()
    {
        var blocks = new object[] { ChatMessageViewModel.CreateUser("只有本地气泡", 1, optimistic: true) };

        Assert.False(ReadingLanding.NewestTurnAnchor(blocks).IsUsable);
    }

    [Fact]
    public void IndexOf_FindsTheExactBlock()
    {
        var blocks = new object[] { Prompt("第一轮", 10), Fold(1), Prompt("第二轮", 30), Fold(2) };

        Assert.Equal(1, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Turn, 1, 0)));
        Assert.Equal(3, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Turn, 2, 0)));
        Assert.Equal(2, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Seq, 30, 0)));
    }

    [Fact]
    public void IndexOf_UsesTheNearestEarlierBlockWhenTheAnchorIsGone()
    {
        // The saved turn was compacted away / trimmed out of the window: the block just before it is the
        // closest honest place to land, never the newest content.
        var blocks = new object[] { Prompt("还在", 10), Fold(4), Fold(5) };

        Assert.Equal(1, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Turn, 4, 0)));
        Assert.Equal(2, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Turn, 9, 0)));
        Assert.Equal(0, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Seq, 999, 0)));
    }

    [Fact]
    public void IndexOf_ReturnsMinusOneWhenNothingIsEarlier()
    {
        var blocks = new object[] { Fold(6), Fold(7) };

        Assert.Equal(-1, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Turn, 2, 0)));
        Assert.Equal(-1, ReadingLanding.IndexOf(blocks, new ReadingAnchor(ReadingAnchorKind.Seq, 5, 0)));
    }

    [Fact]
    public void IndexOf_IgnoresUnusableAnchorsAndEmptyTranscripts()
    {
        var blocks = new object[] { Fold(1) };

        Assert.Equal(-1, ReadingLanding.IndexOf(blocks, ReadingAnchor.None));
        Assert.Equal(-1, ReadingLanding.IndexOf(Array.Empty<object>(), new ReadingAnchor(ReadingAnchorKind.Turn, 1, 0)));
    }

    private static ChatMessageViewModel Prompt(string text, long seq)
    {
        var message = ChatMessageViewModel.CreateUser(text, seq * 1_000);
        message.Seq = seq;
        return message;
    }

    private static ChatTurnViewModel Fold(int turn) => new(turn);
}
