using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The web client draws exactly ONE "last move origin" marker, the same for both sides.
/// These tests pin the two properties that make it usable as a hint and safe to ignore:
/// it never becomes game state, and it never decides a move — it can only remove candidates
/// that the marker says cannot be the one, with a full-board fallback whenever it is wrong.
/// </summary>
public class JieqiStartMarkerTests
{
    private static StartMarkerDetection At(Square? square, double confidence = .8, bool ambiguous = false) =>
        square is { } s
            ? new StartMarkerDetection(true, s, confidence, [], $"唯一候选 {s.Uci}", ambiguous)
            : new StartMarkerDetection(false, null, 0, [], "没有标记", ambiguous);

    [Fact]
    public void BaselineNeverReportsAMove()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(8, 5)));
        Assert.Equal(new Square(8, 5), state.CurrentMarker);
        Assert.False(state.MarkerChanged);
        // The marker already on screen belongs to a move from before the takeover: feeding
        // the same square again must still not produce a move.
        Assert.Null(state.Observe(At(new Square(8, 5))));
        Assert.False(state.MarkerChanged);
    }

    [Fact]
    public void AMarkerThatVanishesForAFrameIsNotAMove()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(2, 3)));
        Assert.Null(state.Observe(At(null)));
        Assert.Equal(StartMarkerStatus.Absent, state.Status);
        // The square is unchanged when it comes back: still not a move.
        Assert.Null(state.Observe(At(new Square(2, 3))));
        Assert.False(state.MarkerChanged);
    }

    [Fact]
    public void ANewSquareMustHoldBeforeItBecomesAChange()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(2, 3)));
        var moved = new Square(6, 4);
        Assert.Null(state.Observe(At(moved)));              // first sighting: not yet
        Assert.Equal(StartMarkerStatus.Changing, state.Status);
        Assert.Equal(moved, state.Observe(At(moved)));      // held: now a change
        Assert.True(state.MarkerChanged);
        Assert.Equal(moved, state.CurrentMarker);
        Assert.Equal(new Square(2, 3), state.PreviousMarker);
    }

    [Fact]
    public void AFlickerToAnotherSquareAndBackChangesNothing()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(2, 3)));
        Assert.Null(state.Observe(At(new Square(7, 7)))); // one frame elsewhere
        Assert.Null(state.Observe(At(new Square(2, 3)))); // back where it was
        Assert.False(state.MarkerChanged);
        Assert.Equal(new Square(2, 3), state.CurrentMarker);
    }

    [Fact]
    public void AConfirmedChangeIsReportedOnce()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(0, 0)));
        var moved = new Square(4, 4);
        Assert.Null(state.Observe(At(moved)));
        Assert.Equal(moved, state.Observe(At(moved)));
        // Holding the same square afterwards is not a new move, however many frames pass.
        for (var i = 0; i < 5; i++) Assert.Null(state.Observe(At(moved)));
        Assert.True(state.MarkerChanged);
    }

    [Fact]
    public void TwoDifferentSquaresDoNotConfirmAsOneChange()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(0, 0)));
        Assert.Null(state.Observe(At(new Square(1, 1))));
        // A different square restarts the count instead of completing the first one.
        Assert.Null(state.Observe(At(new Square(2, 2))));
        Assert.Equal(new Square(2, 2), state.Observe(At(new Square(2, 2))));
        Assert.Equal(new Square(2, 2), state.CurrentMarker);
    }

    [Fact]
    public void AnAmbiguousFrameIsReportedAsAmbiguousAndTrustsNothing()
    {
        var state = new StartMarkerState();
        state.Baseline(At(new Square(3, 3)));
        Assert.Null(state.Observe(At(null, ambiguous: true)));
        Assert.Equal(StartMarkerStatus.Ambiguous, state.Status);
        Assert.False(state.MarkerChanged);
    }

    // ---- candidate narrowing -------------------------------------------------------

    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    // Red has a face-down piece on a3 that can step to a4, and a face-up rook on e3 that
    // can step to e5. Either one moving is a legal single ply, so the marker is what
    // separates them — and nothing else may.
    private const string TwoChoices = "3k5/9/9/9/9/9/X3R4/9/9/4K4 w " + Pool + " 0 1";

    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    /// <summary>A board reached by playing a real move. A face-down piece can only stand on
    /// its starting square in a FEN, so the position after a face-down step has to be
    /// replayed rather than written down.</summary>
    private static char[,] Played(string fen, string token)
    {
        var game = GameOf(fen);
        Assert.True(game.TryMoveToken(token, out _), token);
        return game.Board;
    }

    private static JieqiRead ReadOf(char[,] board) =>
        new(JieqiBoardClassifier.BoardFen(board), [], 0, null, [],
            Enumerable.Repeat(.99, 90).ToArray(), false);

    private static BoardObservation FrameOf(char[,] board) =>
        BoardObservation.Read(JieqiTakeoverRendering.Render(board, Geometry), Geometry);

    private static char[,] ParseBoard(string field)
    {
        var game = new JieqiGame();
        game.LoadFen($"{field} w {Pool} 0 1");
        return game.Board;
    }

    [Fact]
    public void AMarkerNarrowsTheLineToTheMoveThatStartedThere()
    {
        var game = GameOf(TwoChoices);
        var shown = Played(TwoChoices, "a3a4P");
        var tracker = new JieqiBoardTracker(FrameOf(game.Board), game);
        var read = ReadOf(shown);
        var frame = FrameOf(shown);

        // The marker on the dark piece's square admits exactly that move.
        var narrowed = tracker.MatchRecognizedPosition(read, game, frame, null, new Square(0, 6), requireRevealApproval: false);
        Assert.True(narrowed.Recognized, narrowed.Message);
        Assert.Equal("a3a4", Assert.Single(narrowed.Moves).Base.Uci);

        // The marker on the rook's square cannot explain a board where the dark piece moved.
        var wrong = tracker.MatchRecognizedPosition(read, game, frame, null, new Square(4, 6), requireRevealApproval: false);
        Assert.False(wrong.Recognized);
    }

    [Fact]
    public void TheMarkerNeverOverridesTheBoard_AFullMatchStillFindsTheMove()
    {
        var game = GameOf(TwoChoices);
        var shown = Played(TwoChoices, "e3e5");
        var tracker = new JieqiBoardTracker(FrameOf(game.Board), game);
        var read = ReadOf(shown);
        var frame = FrameOf(shown);

        // The marker points at the dark piece, which did not move. The narrowed match
        // fails; the unfiltered match is what the session falls back to.
        Assert.False(tracker.MatchRecognizedPosition(read, game, frame, null, new Square(0, 6), requireRevealApproval: false).Recognized);
        var full = tracker.MatchRecognizedPosition(read, game, frame, requireRevealApproval: false);
        Assert.True(full.Recognized, full.Message);
        Assert.Equal("e3e5", Assert.Single(full.Moves).Base.Uci);
    }

    [Fact]
    public void AnUnknownMarkerSquareLeavesTheBoardUnresolvedRatherThanGuessing()
    {
        var game = GameOf(TwoChoices);
        var shown = Played(TwoChoices, "e3e5");
        var tracker = new JieqiBoardTracker(FrameOf(game.Board), game);
        // A square no piece stands on cannot start a legal move, so the narrowed set is
        // empty — and an empty set must not be reported as a match.
        var narrowed = tracker.MatchRecognizedPosition(ReadOf(shown), game, FrameOf(shown), null,
            new Square(7, 7), requireRevealApproval: false);
        Assert.False(narrowed.Recognized);
        Assert.Empty(narrowed.Moves);
    }
}
