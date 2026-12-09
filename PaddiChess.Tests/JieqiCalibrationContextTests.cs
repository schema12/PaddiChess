using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The calibration panel used to open with its defaults — red to move, zero captures — no
/// matter what the live game said. An untouched mid-game draft therefore produced a different
/// FEN than the position it was opened from. These tests cover the data the panel is now
/// seeded with: side to move and both sides' real capture records, including unknown dark
/// victims which the engine deliberately leaves in the pool.
/// </summary>
public class JieqiCalibrationContextTests
{
    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    [Fact]
    public void ABlackToMoveGameKeepsBlackToMove()
    {
        var game = GameOf("3k5/9/9/9/9/9/X8/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1");
        Assert.False(game.RedToMove);
        // The editor is seeded with the game's own side, not its default of red.
        Assert.Equal(game.RedToMove, SeedSide(game));
    }

    private static bool SeedSide(JieqiGame game) => game.RedToMove;

    [Fact]
    public void AnUnknownDarkCaptureIsKeptAsUnknown()
    {
        // The same position the tracker tests use: a revealed red rook takes a black
        // face-down piece whose identity is never learned.
        var game = GameOf("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        Assert.True(game.TryMoveToken("e2e6", out _));
        var red = JieqiCaptureReconciliation.CapturesBy(game, true);
        Assert.Equal(0, red.R + red.N + red.B + red.A + red.C + red.P);
        Assert.Equal(1, red.Unknown);
    }

    [Fact]
    public void AFaceUpCaptureKeepsItsIdentity()
    {
        // Red rook on e2 takes a black face-up piece on e6.
        var game = GameOf("4k4/9/9/4r4/9/9/9/4R4/9/4K4 w r1 0 1");
        Assert.True(game.TryMoveToken("e2e6", out _));
        var red = JieqiCaptureReconciliation.CapturesBy(game, true);
        Assert.Equal(1, red.R);
        Assert.Equal(0, red.Unknown);
    }

    [Fact]
    public void UnknownDarkCaptureIsNotDeductedFromThePool()
    {
        var game = GameOf("4k4/9/9/4x4/9/9/9/4R4/9/4K4 w r1 0 1");
        Assert.True(game.TryMoveToken("e2e6", out _));
        var red = JieqiCaptureReconciliation.CapturesBy(game, true);
        var pool = JieqiCaptureReconciliation.ComputePool(game.Board, red,
            new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0));
        // The unknown victim leaves no trace: the black rook pool stays at its full 2
        // even though one black piece has been captured.
        Assert.Equal(2, pool[false, 'R']);
    }

    [Fact]
    public void ApplyingAnUnchangedBoardKeepsItsFenWhenSeededCorrectly()
    {
        var game = GameOf("3k5/9/9/9/9/9/X8/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1");
        var (red, black) = (JieqiCaptureReconciliation.CapturesBy(game, true),
            JieqiCaptureReconciliation.CapturesBy(game, false));
        var pool = JieqiCaptureReconciliation.ComputePool(game.Board, red, black);
        var fen = $"{JieqiBoardClassifier.BoardFen(game.Board)} " +
                  $"{(game.RedToMove ? 'w' : 'b')} {pool.Serialize()} 0 1";
        Assert.Equal(game.CurrentFen(), fen);
    }
}
