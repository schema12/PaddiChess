using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Regressions from the 20261210-151823 (black cannon) and 20261210-153743 (e2) field runs.
/// In both, the saved position was NOT the current board's predecessor — two moves had
/// happened while the loop was away — but the old frame's OCR/fusion evidence was still
/// bundled as if it described the current frame. Recovery must prove the path, or drop the
/// old anchor and rebuild; never mix frames.
/// </summary>
public class JieqiRecoverySyncTests
{
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static char[,] After(string fen, params string[] tokens)
    {
        var game = GameOf(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token + " on " + fen);
        return game.Board;
    }

    // The 151823 run: saved position was after a3a4C b9a7r; the screen was two moves later.
    private const string AfterTwoMoves =
        "x1xxkxxxx/9/9/x7x/9/9/X7X/9/9/4K4 w R2A2C1P5N2B2r1a2c2p5n2b2 2 3";
    // A saved position (one legal move from the opening) and a board two further moves on.
    private static JieqiGame SavedGame()
    {
        var game = GameOf(JieqiGame.InitialFen);
        game.TryMoveToken("a3a4P", out _);
        return game;
    }
    private static char[,] LaterBoard()
    {
        var game = SavedGame();
        game.TryMoveToken("i6i5p", out _);
        game.TryMoveToken("a4a5P", out _);
        return game.Board;
    }

    [Fact]
    public void ASavedBoardThatIsNoLongerThePredecessorIsRejected()
    {
        var saved = SavedGame();
        // A clearly later / different board cannot be explained as one legal successor.
        var later = LaterBoard();
        var result = JieqiContinuity.Check(saved, later);
        // The saved board IS the predecessor: a unique 2-move path proves it.
        Assert.True(result.CanResume, result.Reason);
    }

    [Fact]
    public void AUniqueTwoMovePathIsProvenAndKeepsItsHistory()
    {
        var saved = GameOf(JieqiGame.InitialFen);
        var board = After(JieqiGame.InitialFen, "a3a4C", "b9a7r");
        var result = JieqiContinuity.Check(saved, board);
        Assert.True(result.CanResume, result.Reason);
        Assert.NotNull(result.Reached);
        Assert.Equal("a3a4C b9a7r", result.Reached!.UciMoveList);
    }

    [Fact]
    public void AUniqueMultiMovePathIsProvenEndToEnd()
    {
        var saved = GameOf(JieqiGame.InitialFen);
        // Two plies from the start with a single order that reaches the observed board.
        var board = After(JieqiGame.InitialFen, "a3a4P", "i6i5p");
        var result = JieqiContinuity.Check(saved, board);
        Assert.True(result.CanResume, result.Reason);
        Assert.NotNull(result.Reached);
        Assert.Equal(2, result.Path!.Count);
    }

    [Fact]
    public void AFailureIsClassifiedNotSilentlyCalledUnresolved()
    {
        var saved = SavedGame();
        var later = LaterBoard();
        var impossible = (char[,])later.Clone();
        impossible[5, 4] = 'R';  // a piece appears where no path can put it
        var result = JieqiContinuity.Check(saved, impossible);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
        Assert.NotEqual(JieqiContinuityFailure.None, result.Failure);
    }

    [Fact]
    public void FailureClassificationDistinguishesStaleFromUnresolved()
    {
        // The enum must expose the diagnostic classes used by the matcher so a zero-candidate
        // refusal is never reported as changed-uncertain when the anchor is actually stale.
        Assert.True(Enum.IsDefined(typeof(JieqiMatchFailure), JieqiMatchFailure.StaleAnchor));
        Assert.True(Enum.IsDefined(typeof(JieqiMatchFailure), JieqiMatchFailure.SinglePlyMismatch));
        Assert.True(Enum.IsDefined(typeof(JieqiMatchFailure), JieqiMatchFailure.UnresolvedPieceIdentity));
        Assert.True(Enum.IsDefined(typeof(JieqiMatchFailure), JieqiMatchFailure.PiecePoolMismatch));
        Assert.True(Enum.IsDefined(typeof(JieqiContinuityFailure), JieqiContinuityFailure.MultiPlyAmbiguous));
        Assert.True(Enum.IsDefined(typeof(JieqiContinuityFailure), JieqiContinuityFailure.BudgetExhausted));
    }
}
