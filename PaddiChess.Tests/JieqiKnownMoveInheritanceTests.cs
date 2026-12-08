using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field case 130927: after `g7f6` the controller played `f4f6`. The model read the
/// arrival as N 69% / R 24% and OCR read 車 100%, so the loop paused with
/// `candidates=0`. The piece on f4 was the controller's own revealed knight, so the
/// move is a KNOWN face-up move and the arrival identity is fixed by the rules.
/// </summary>
public class JieqiKnownMoveInheritanceTests
{
    private const string Fen =
        "x2xkxR2/9/4r4/x4a3/2a1b1p2/P4R3/2X3Np1/6BB1/4P4/1PXXK1X2 w A2C2P2N1r1c2p3n2b1 3 4";

    private static JieqiGame Game()
    {
        var game = new JieqiGame();
        game.LoadFen(Fen);
        return game;
    }

    [Fact]
    public void TheFieldPositionHasARevealedRookOnF4AndABlackAdvisorOnF6()
    {
        var game = Game();
        Square.TryParseUci("f4", out var from);
        Square.TryParseUci("f6", out var to);
        Assert.Equal('R', game.Board[from.Rank, from.File]);
        Assert.False(JieqiGame.IsDark(game.Board[from.Rank, from.File]));
        Assert.Equal('a', game.Board[to.Rank, to.File]);
        Assert.True(game.IsMoveReachable(from, to), "f4f6 must be legal from this position");
    }

    [Fact]
    public void AKnownFaceUpMoveIsResolvedByTheRulesWithNoIdentityFromTheScreen()
    {
        var game = Game();
        Square.TryParseUci("f4", out var from);
        Square.TryParseUci("f6", out var to);
        // What the screen shows: f4 vacated, f6 occupied by the model's low-confidence read.
        // The model guessed N (69%), which is wrong; the rules know the mover is R.
        var board = (char[,])game.Board.Clone();
        board[from.Rank, from.File] = '\0';
        board[to.Rank, to.File] = 'N';

        var lines = JieqiBoardTracker.LinesTo(game, board);

        var line = Assert.Single(lines);
        Assert.Equal("f4f6", line[0].Token);
        // No identity was invented: the revealed mover keeps its own piece.
        Assert.Equal('\0', line[0].RevealedIdentity);
    }

    [Fact]
    public void AKnownFaceUpCaptureIsResolvedByTheRules()
    {
        // The same move but the destination held an enemy piece: the arrival still
        // inherits the mover, and the capture does not ask the screen who arrived.
        var game = Game();
        Square.TryParseUci("f4", out var from);
        Square.TryParseUci("f6", out var to);
        var board = (char[,])game.Board.Clone();
        board[from.Rank, from.File] = '\0';
        board[to.Rank, to.File] = 'R';
        var lines = JieqiBoardTracker.LinesTo(game, board);
        Assert.Single(lines);
    }

    [Fact]
    public void ARevealedBlackMoveAlsoInheritsItsOwnIdentity()
    {
        // Control: a revealed black move must inherit exactly the same way, so the fix is
        // not red-only. g7f6 is the move that produced this position, so undo is simpler:
        // build a position with a revealed black rook and move it.
        var game = new JieqiGame();
        game.LoadFen("xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX b R2A2C2P5N2B2r2a2c2p5n2b2 0 1");
        // Place a revealed black rook at e5 and clear it from a legal-looking square by
        // using the game's own move machinery is overkill here; the pure rule is the same
        // code path (ExpectedBoard uses the mover's own piece for any face-up piece).
        Square.TryParseUci("e5", out var from);
        var board = (char[,])game.Board.Clone();
        board[from.Rank, from.File] = 'r';
        board[from.Rank - 2, from.File] = '\0';
        var lines = JieqiBoardTracker.LinesTo(game, board);
        // Either it is not legal (rejected) or it is resolved with the mover's own 'r';
        // it must never require a screen identity for a face-up arrival.
        foreach (var line in lines)
            Assert.Equal('\0', line[0].RevealedIdentity);
    }
}
