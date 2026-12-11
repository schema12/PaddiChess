using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field reproduction from the 20261211-124804 run. At Ply 29 the web board showed a
/// revealed black rook on c5, a red rook on g5, and a red pawn on g4. The web played
/// c5g5 then g4g5 inside ONE settled frame. Baseline ResolvePair unconditionally rejects
/// second.To == first.To, so the legal recapture cannot be proven and the position is
/// forced into a 4096-node continuity search -> ManualResyncRequired -> rebuild.
/// </summary>
public class JieqiFieldRecaptureRegressionTests
{
    // Exact Ply-29 FEN from the field history jsonl (real screenshot bundle
    // 20261211-124804-784-c00c5830ccb5419fa53607620e546b7a).
    private const string FieldPly29 =
        "A1x1kx2x/9/2p1p1n2/4x4/a1r3R1b/1r2P1P2/9/4C3B/9/1C1XKXXB1 b R1A1P2N1c2p2n1b1 2 15";

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static char[,] BoardAfter(string fen, params string[] tokens)
    {
        var game = GameOf(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game.Board;
    }

    [Fact]
    public void TheRealFieldRecaptureIsAValidTwoPlySuccessor()
    {
        var recorded = GameOf(FieldPly29);
        var shown = BoardAfter(FieldPly29, "c5g5", "g4g5");
        var lines = JieqiBoardTracker.LinesTo(recorded, shown);
        Assert.Contains(lines, line => line.Length == 2 &&
            line[0].From.Uci == "c5" && line[0].To.Uci == "g5" &&
            line[1].From.Uci == "g4" && line[1].To.Uci == "g5");
    }
}
