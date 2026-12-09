using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Recovery asks one question with two possible answers: is the board on screen reliably
/// confirmed as a successor of the last confirmed position? Anything that cannot be settled
/// by an identical board or ONE fully verified legal move is a manual resync — including a
/// multi-move gap, a budget hit, a pool conflict, or disagreeing paths.
/// </summary>
public class JieqiContinuityTests
{
    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static char[,] After(string fen, params string[] tokens)
    {
        var game = GameOf(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game.Board;
    }

    [Fact]
    public void AnUnchangedBoardIsConfirmed()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var result = JieqiContinuity.Check(game, game.Board);
        Assert.Equal(JieqiContinuityVerdict.ContinuousConfirmed, result.Verdict);
        Assert.Empty(result.Path!);
        Assert.Equal(0, result.Explored);   // no search at all
    }

    [Fact]
    public void OneLegalMoveIsConfirmed()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var board = After(JieqiGame.InitialFen, "a3a4P");
        var result = JieqiContinuity.Check(game, board);
        Assert.Equal(JieqiContinuityVerdict.ContinuousConfirmed, result.Verdict);
        Assert.Equal("a3a4P", Assert.Single(result.Path!));
    }

    [Fact]
    public void AVisibleOpponentMoveIsConfirmed()
    {
        const string fen = "r2k5/9/9/9/9/9/9/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var game = GameOf(fen);
        var board = After(fen, "a9b9");
        var result = JieqiContinuity.Check(game, board);
        Assert.Equal(JieqiContinuityVerdict.ContinuousConfirmed, result.Verdict);
    }

    [Fact]
    public void AnImpossibleBoardRequiresManualResync()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var board = After(JieqiGame.InitialFen, "a3a4P");
        board[5, 4] = 'R';
        var result = JieqiContinuity.Check(game, board);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
        Assert.Contains("一步合法揭棋着法", result.Reason);
    }

    [Fact]
    public void AMultiMoveGapRequiresManualResync_NotADeeperSearch()
    {
        var game = GameOf(JieqiGame.InitialFen);
        // Two plies from the saved position: exactly what the old search tried to
        // reconstruct. The new policy refuses it instead of searching deeper.
        var board = After(JieqiGame.InitialFen, "a3a4P", "i6i5p");
        var result = JieqiContinuity.Check(game, board);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
        Assert.Contains("一步合法揭棋着法", result.Reason);
    }

    [Fact]
    public void AMarkerContradictionRequiresManualResync()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var board = After(JieqiGame.InitialFen, "a3a4P");
        // The board IS a legal successor, but the marker names an impossible origin.
        var result = JieqiContinuity.Check(game, board, new Square(8, 8));
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
    }

    [Fact]
    public void AMarkerAtTheRealOriginStillConfirms()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var board = After(JieqiGame.InitialFen, "a3a4P");
        var result = JieqiContinuity.Check(game, board, new Square(0, 6));
        Assert.Equal(JieqiContinuityVerdict.ContinuousConfirmed, result.Verdict);
    }

    [Fact]
    public void LogicalBaselineRestoresAPlayableGame()
    {
        var game = GameOf(JieqiGame.InitialFen);
        game.TryMoveToken("a3a4P", out _);
        var baseline = new JieqiLogicalBaseline(game.StartFen, game.UciMoveList, game.RedToMove,
            game.Pool.Serialize(), game.TotalPly, game.CurrentFen(), null, null, null);
        var restored = baseline.Restore();
        Assert.NotNull(restored);
        Assert.Equal(game.CurrentFen(), restored!.CurrentFen());
        Assert.Equal(game.Pool.Serialize(), restored.Pool.Serialize());
    }

    [Fact]
    public void ACorruptedBaselineIsRejectedRatherThanGuessed()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var baseline = new JieqiLogicalBaseline(game.StartFen, "not-a-move", true,
            game.Pool.Serialize(), 1, game.CurrentFen(), null, null, null);
        Assert.Null(baseline.Restore());
    }
}
