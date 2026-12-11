using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Regressions from the 20261211-124804 run: a revealed black rook moved c5->g5 capturing a
/// red rook, then the red pawn immediately recaptured it g4->g5. Both plies appeared in ONE
/// settled frame. ResolvePair used to reject any pair with second.To == first.To, which made
/// this fully legal "capture the just-moved piece" sequence unprovable.
/// </summary>
public class JieqiImmediateRecaptureTests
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
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token + " on " + fen);
        return game.Board;
    }

    // A revealed black rook on c5, red rook on g5, red pawn on g4, black to move.
    // Rooks: c5 -> g5 captures the red rook; then red pawn g4 -> g5 recaptures.
    private const string Before =
        "3k5/9/9/9/2r3R2/6P2/9/9/9/4K4 b - 0 1";

    [Fact]
    public void ARevealedPieceCanBeCapturedOnItsArrivalSquare()
    {
        var game = GameOf(Before);
        var after = After(Before, "c5g5", "g4g5");
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiTakeoverRendering.Render(game.Board),
                new BoardCalibration(40, 40, 440, 490, false)), game);
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(after), [], 0, null, [],
            Enumerable.Repeat(.99, 90).ToArray(), false);

        var lines = JieqiBoardTracker.LinesTo(game, after);
        Assert.Contains(lines, line => line.Length == 2 &&
            line[0].From.Uci == "c5" && line[0].To.Uci == "g5" &&
            line[1].From.Uci == "g4" && line[1].To.Uci == "g5");
        // And the read must also match as a legal two-ply successor.
        var match = tracker.MatchRecognizedPosition(read, game,
            BoardObservation.Read(JieqiTakeoverRendering.Render(after),
                new BoardCalibration(40, 40, 440, 490, false)));
        Assert.True(match.Recognized, match.Message + " / " + match.Diagnostics);
    }

    [Fact]
    public void TheRecaptureIsPlayableThroughNormalRules()
    {
        var game = GameOf(Before);
        Assert.True(game.TryMoveToken("c5g5", out var first));
        Assert.True(game.TryMoveToken("g4g5", out var second));
        Assert.Equal('\0', first.RevealedIdentity); // the black rook was already revealed
        Assert.True(JieqiGame.IsRed(game.Board[4, 6])); // the red pawn recaptured on g5
    }

    [Fact]
    public void ADarkMoverCapturedOnArrivalIsStillRejectedWithoutIdentityEvidence()
    {
        // A dark pawn on a6 turns up on a5 (a red rook is there and captures it). The
        // reveal is unobservable from the settled board, so no legal line may be invented.
        const string before = "3k5/9/9/x8/1R7/9/9/9/9/4K4 b R2A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var game = GameOf(before);
        var after = After(before, "a6a5p", "b5a5");
        var lines = JieqiBoardTracker.LinesTo(game, after);
        Assert.DoesNotContain(lines, line => line.Length == 2 &&
            line[0].From.Uci == "a6" && line[0].To.Uci == "a5" &&
            line[1].From.Uci == "b5" && line[1].To.Uci == "a5");
    }
}
