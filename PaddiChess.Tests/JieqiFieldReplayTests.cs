using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Replay of the real 20261211-124804 line. Every position and move here comes from the
/// field history jsonl, not from a synthetic game: the run's opening, its 29 committed
/// plies, and the exact c5g5 + g4g5 pair that the old rule layer refused.
/// </summary>
public class JieqiFieldReplayTests
{
    // Ply 29 board + pool + side, verbatim from the field log.
    private const string Ply29 =
        "A1x1kx2x/9/2p1p1n2/4x4/a1r3R1b/1r2P1P2/9/4C3B/9/1C1XKXXB1 b R1A1P2N1c2p2n1b1 2 15";

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static JieqiGame Played(string fen, params string[] tokens)
    {
        var game = GameOf(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    private static char[,] BoardOf(string fen, params string[] tokens) => Played(fen, tokens).Board;

    [Fact]
    public void ScenarioANormalContinuousPlayIsOneLegalPlyPerSettledFrame()
    {
        // The run's own next move at Ply 29: the black rook on c5 takes the red rook on g5.
        var recorded = GameOf(Ply29);
        Assert.Equal(0, recorded.TotalPly);   // LoadFen starts a fresh line at ply 0
        var afterC5G5 = BoardOf(Ply29, "c5g5");
        var lines = JieqiBoardTracker.LinesTo(recorded, afterC5G5);
        Assert.Contains(lines, line => line.Length == 1 && line[0].From.Uci == "c5" && line[0].To.Uci == "g5");
        // The committed line stays the same game: no restart, no identity guessing.
        var replay = GameOf(Ply29);
        Assert.True(replay.TryMoveToken("c5g5", out var move));
        Assert.Equal('\0', move.RevealedIdentity);
        Assert.Equal(1, replay.TotalPly);
    }

    [Fact]
    public void ScenarioBFastSuccessiveMovesAreProvenAsOnePair()
    {
        // The field's lost pair: c5g5 captures the red rook on g5, g4g5 recaptures there.
        var recorded = GameOf(Ply29);
        var shown = BoardOf(Ply29, "c5g5", "g4g5");
        var lines = JieqiBoardTracker.LinesTo(recorded, shown);
        var pair = Assert.Single(lines, line => line.Length == 2 &&
            line[0].From.Uci == "c5" && line[0].To.Uci == "g5" &&
            line[1].From.Uci == "g4" && line[1].To.Uci == "g5");
        // Both plies are reachable: the black rook was already revealed, so only the red
        // pawn's move carries no reveal identity.
        Assert.Equal('\0', pair[0].RevealedIdentity);
        Assert.Equal('\0', pair[1].RevealedIdentity);
        var replay = GameOf(Ply29);
        foreach (var move in pair)
            Assert.True(replay.TryMove(move.From, move.To,
                move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _));
        Assert.Equal("c5g5 g4g5", replay.UciMoveList);
        Assert.Equal(2, replay.TotalPly);
    }

    [Fact]
    public void ScenarioCRelocateProvesTheTwoPlySuccessorWithinBudget()
    {
        var recorded = GameOf(Ply29);
        var shown = BoardOf(Ply29, "c5g5", "g4g5");
        var result = JieqiContinuity.Check(recorded, shown);
        Assert.True(result.CanResume, result.Reason);
        Assert.Equal("c5g5 g4g5", string.Join(" ", result.Path!));
        Assert.True(result.Explored < JieqiContinuity.MaximumNodes,
            $"explored={result.Explored} must stay below {JieqiContinuity.MaximumNodes}");
    }

    [Fact]
    public void ScenarioDTheFieldReadIsStructurallyInvalidAndMustBeRefused()
    {
        // The real read of the settled frame, straight from the interrupt bundle: it has
        // two red kings. No continuity or ticket logic may adopt this as a position.
        const string fieldRead =
            "A1x1kx2x/9/2p1p1n2/4x4/a5P1b/1r2P4/9/4C3K/9/1C1XKXXB1";
        var board = new JieqiRead(fieldRead, [], 0, null, [], new double[90], false).ToBoard();
        var problem = JieqiBoardClassifier.ValidateBoard(board);
        Assert.NotNull(problem);
        Assert.Contains("帅", problem);
    }
}
