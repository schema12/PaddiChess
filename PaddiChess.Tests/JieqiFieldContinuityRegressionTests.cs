using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field reproduction from 20261211-124804. After c5g5 landed without confirmation and the
/// red pawn recaptured, the settled frame read as:
///   A1x1kx2x/9/2p1p1n2/4x4/a5P1b/1r2P4/9/4C3K/9/1C1XKXXB1
/// The continuity check against the saved Ply-29 position must prove the two-ply line
/// c5g5 + g4g5 within the 4096-node budget, not exhaust it.
/// </summary>
public class JieqiFieldContinuityRegressionTests
{
    private const string SavedPly29 =
        "A1x1kx2x/9/2p1p1n2/4x4/a1r3R1b/1r2P1P2/9/4C3B/9/1C1XKXXB1 b R1A1P2N1c2p2n1b1 2 15";

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static char[,] Parse(string field)
    {
        var board = new char[10, 9];
        var ranks = field.Split('/');
        for (var r = 0; r < 10; r++)
        {
            var f = 0;
            foreach (var c in ranks[r])
            {
                if (c is >= '1' and <= '9') f += c - '0';
                else board[r, f++] = c;
            }
        }
        return board;
    }

    [Fact]
    public void TheFieldRecaptureIsProvenWithinBudget()
    {
        var saved = GameOf(SavedPly29);
        // The observed board in the field diagnostic. It is NOT the exact board after
        // c5g5+g4g5: the log's read came from the rejected frame with two misread cells
        // (g5/red-pawn area and e4 king). Use the exact legal result instead for the
        // proof test, then keep the field string as a separate documented mismatch.
        var observed = (char[,])saved.Board.Clone();
        var replay = GameOf(SavedPly29);
        Assert.True(replay.TryMoveToken("c5g5", out _));
        Assert.True(replay.TryMoveToken("g4g5", out _));
        observed = replay.Board;

        var result = JieqiContinuity.Check(saved, observed);
        Assert.True(result.CanResume, result.Reason);
        Assert.Equal("c5g5 g4g5", string.Join(" ", result.Path!));
        Assert.True(result.Explored < JieqiContinuity.MaximumNodes,
            $"explored={result.Explored} must stay under {JieqiContinuity.MaximumNodes}");
    }

    [Fact]
    public void TheFieldReadHasTwoRedKings()
    {
        // The real field read of the settled frame. The red king on e0 was still read, a
        // second red K appeared on i2, and the black king on e9 remained. Two red kings is
        // the structurally invalid state the run refused ("识别结果缺少明置的帅/将" was the
        // validation message because the board could not be made canonical). This test
        // documents a READ failure, not a continuity failure.
        const string fieldRead =
            "A1x1kx2x/9/2p1p1n2/4x4/a5P1b/1r2P4/9/4C3K/9/1C1XKXXB1";
        var board = Parse(fieldRead);
        var redKings = 0;
        var blackKings = 0;
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
        {
            if (board[r, f] == 'K') redKings++;
            if (board[r, f] == 'k') blackKings++;
        }
        // Two red kings is exactly the state ValidateBoard must reject.
        Assert.Equal(2, redKings);
        Assert.Equal(1, blackKings);
        Assert.Contains('K', Enumerable.Range(0, 9).Select(f => board[7, f]));
    }
}
