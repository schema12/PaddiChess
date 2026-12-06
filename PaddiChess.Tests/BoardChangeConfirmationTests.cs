using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The game-independent gates every screenshot passes through, checked without any game:
/// a frame states "nothing changed" only once its pixels stopped changing, a candidate
/// move needs two settled sightings, and everything in between is an explicit pending
/// state that carries the time it began.
/// </summary>
public class BoardChangeConfirmationTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly BoardMatch NoMove = new(true, [], 0, "等待落子");
    private static readonly BoardMatch Unrecognized = new(false, [], .2, "局面变化尚不能唯一对应合法着法");

    private static BoardMatch Candidate(string move) => new(true, [move], .01, "已核验合法变化");
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    /// <summary>A rendered board with optionally one piece, so two frames differ in pixels.</summary>
    private static BoardObservation Frame(bool withPiece = false)
    {
        var board = new char[10, 9];
        if (withPiece) board[4, 4] = 'P';
        return BoardObservation.Read(JieqiBoardTrackerTests.RenderBoard(board), Geometry);
    }

    private static Func<bool, Task<BoardMatch>> Always(BoardMatch match) => _ => Task.FromResult(match);

    [Fact]
    public async Task FirstFrameIsNotSettledAgainstNothing()
    {
        var gate = new BoardChangeConfirmation();
        var frame = Frame();

        var first = await gate.ObserveAsync(frame, TimeSpan.Zero, null, Always(NoMove));
        var second = await gate.ObserveAsync(frame, Ms(33), null, Always(NoMove));

        Assert.Equal(BoardChangeState.Pending, first.State);
        Assert.False(first.Settled);
        Assert.Equal(BoardChangeState.NoChange, second.State);
        Assert.True(second.Settled);
        Assert.Null(gate.PendingSince);
    }

    [Fact]
    public async Task ChangingPixelsNeverReportThatNothingChanged()
    {
        // An animation passing over an unchanged board: the reconciler keeps saying "no
        // move", which must not become a statement while the pixels are still moving.
        var gate = new BoardChangeConfirmation();
        var bare = Frame(); var withPiece = Frame(withPiece: true);

        BoardChange Observe(BoardObservation frame, double ms) =>
            gate.ObserveAsync(frame, Ms(ms), null, Always(NoMove)).GetAwaiter().GetResult();

        Assert.Equal(BoardChangeState.Pending, Observe(bare, 0).State);
        Assert.Equal(BoardChangeState.Pending, Observe(withPiece, 40).State);
        var third = Observe(bare, 80);
        Assert.Equal(BoardChangeState.Pending, third.State);
        Assert.NotNull(gate.PendingSince);
        var settled = Observe(bare, 120);
        Assert.Equal(BoardChangeState.NoChange, settled.State);
        Assert.Null(gate.PendingSince);
    }

    [Fact]
    public async Task CandidateIsConfirmedOnItsSecondSettledSighting()
    {
        var gate = new BoardChangeConfirmation();
        var before = Frame(); var after = Frame(withPiece: true);
        await gate.ObserveAsync(before, TimeSpan.Zero, null, Always(NoMove));
        await gate.ObserveAsync(before, Ms(80), null, Always(NoMove));

        var first = await gate.ObserveAsync(after, Ms(160), null, Always(Candidate("e5e4")));
        var tooSoon = await gate.ObserveAsync(after, Ms(190), null, Always(Candidate("e5e4")));
        var confirmed = await gate.ObserveAsync(after, Ms(260), null, Always(Candidate("e5e4")));

        Assert.Equal(BoardChangeState.Pending, first.State);
        Assert.True(gate.HasCandidate);
        Assert.Equal(BoardChangeState.Pending, tooSoon.State); // 30 ms apart: below the 75 ms guard
        Assert.Equal(BoardChangeState.Confirmed, confirmed.State);
        Assert.Equal(new[] { "e5e4" }, confirmed.Match.Moves);
    }

    [Fact]
    public async Task AnotherCandidateStartsItsOwnConfirmation()
    {
        // A sliding piece passes several squares; a shorter destination seen on the way
        // must not borrow the confirmation of the real one.
        var gate = new BoardChangeConfirmation();
        var before = Frame(); var after = Frame(withPiece: true);
        await gate.ObserveAsync(before, TimeSpan.Zero, null, Always(NoMove));
        await gate.ObserveAsync(before, Ms(80), null, Always(NoMove));

        Assert.Equal(BoardChangeState.Pending, (await gate.ObserveAsync(after, Ms(160), null, Always(Candidate("e6e5")))).State);
        var replaced = await gate.ObserveAsync(after, Ms(300), null, Always(Candidate("e6e4")));
        Assert.Equal(BoardChangeState.Pending, replaced.State);
        var confirmed = await gate.ObserveAsync(after, Ms(420), null, Always(Candidate("e6e4")));
        Assert.Equal(BoardChangeState.Confirmed, confirmed.State);
        Assert.Equal(new[] { "e6e4" }, confirmed.Match.Moves);
    }

    [Fact]
    public async Task SubmittedMoveNeedsOnlyAShortSeparationAnOpponentMoveDoesNot()
    {
        var before = Frame(); var after = Frame(withPiece: true);
        var own = new BoardChangeConfirmation();
        await own.ObserveAsync(before, TimeSpan.Zero, null, Always(NoMove));
        await own.ObserveAsync(before, Ms(80), null, Always(NoMove));
        await own.ObserveAsync(after, Ms(160), "e5e4", Always(Candidate("e5e4")));
        Assert.Equal(BoardChangeState.Confirmed, (await own.ObserveAsync(after, Ms(180), "e5e4", Always(Candidate("e5e4")))).State);

        var reply = new BoardChangeConfirmation();
        await reply.ObserveAsync(before, TimeSpan.Zero, null, Always(NoMove));
        await reply.ObserveAsync(before, Ms(80), null, Always(NoMove));
        await reply.ObserveAsync(after, Ms(160), "e5e4", Always(Candidate("a0a1")));
        Assert.Equal(BoardChangeState.Pending, (await reply.ObserveAsync(after, Ms(180), "e5e4", Always(Candidate("a0a1")))).State);
    }

    [Fact]
    public async Task UnrecognizedFramesKeepTheTimeTheWaitBegan()
    {
        var gate = new BoardChangeConfirmation();
        var frame = Frame();
        await gate.ObserveAsync(frame, Ms(100), null, Always(Unrecognized));
        await gate.ObserveAsync(frame, Ms(200), null, Always(Unrecognized));
        var last = await gate.ObserveAsync(frame, Ms(300), null, Always(Unrecognized));

        Assert.Equal(BoardChangeState.Pending, last.State);
        Assert.Equal(Ms(100), gate.PendingSince);
        await gate.ObserveAsync(frame, Ms(400), null, Always(Unrecognized));
        Assert.Equal(Ms(100), gate.PendingSince);
        await gate.ObserveAsync(frame, Ms(500), null, Always(NoMove));
        Assert.Null(gate.PendingSince);
    }

    [Fact]
    public async Task DistrustedPixelsCannotMakeTheNextFrameLookSettled()
    {
        var gate = new BoardChangeConfirmation();
        var frame = Frame();
        await gate.ObserveAsync(frame, TimeSpan.Zero, null, Always(NoMove));
        await gate.ObserveAsync(frame, Ms(80), null, Always(NoMove));

        gate.RequireFreshObservation();
        var after = await gate.ObserveAsync(frame, Ms(160), null, Always(NoMove));

        Assert.Equal(BoardChangeState.Pending, after.State);
        Assert.False(after.Settled);
    }

    [Fact]
    public async Task AfterACommitTheConfirmedFrameStillCountsAsThePreviousOne()
    {
        var gate = new BoardChangeConfirmation();
        var before = Frame(); var after = Frame(withPiece: true);
        await gate.ObserveAsync(before, TimeSpan.Zero, null, Always(NoMove));
        await gate.ObserveAsync(before, Ms(80), null, Always(NoMove));
        await gate.ObserveAsync(after, Ms(160), "e5e4", Always(Candidate("e5e4")));
        await gate.ObserveAsync(after, Ms(180), "e5e4", Always(Candidate("e5e4")));

        gate.Accept();
        var next = await gate.ObserveAsync(after, Ms(300), null, Always(NoMove));

        Assert.Equal(BoardChangeState.NoChange, next.State);
        Assert.False(gate.HasCandidate);
    }

    [Fact]
    public async Task ResetForgetsThePositionEntirely()
    {
        var gate = new BoardChangeConfirmation();
        var frame = Frame();
        await gate.ObserveAsync(frame, TimeSpan.Zero, null, Always(NoMove));
        await gate.ObserveAsync(frame, Ms(80), null, Always(NoMove));

        gate.Reset();

        Assert.Equal(BoardChangeState.Pending, (await gate.ObserveAsync(frame, Ms(160), null, Always(NoMove))).State);
    }

    [Fact]
    public async Task ReconcilerIsToldWhetherTheFrameIsSettled()
    {
        var gate = new BoardChangeConfirmation();
        var seen = new List<bool>();
        Task<BoardMatch> Reconcile(bool settled) { seen.Add(settled); return Task.FromResult(NoMove); }

        await gate.ObserveAsync(Frame(), TimeSpan.Zero, null, Reconcile);
        await gate.ObserveAsync(Frame(), Ms(80), null, Reconcile);
        await gate.ObserveAsync(Frame(withPiece: true), Ms(160), null, Reconcile);

        Assert.Equal(new[] { false, true, false }, seen);
    }
}
