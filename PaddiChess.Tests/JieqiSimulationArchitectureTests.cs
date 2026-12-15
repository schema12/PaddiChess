using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Regression cover for the state-transition rewrite: candidate boards come from a full
/// <see cref="JieqiGame"/> simulation, rule-fixed identities are never vetoed by a model
/// misread, and an identity belongs to the piece rather than to a square.
/// <para>
/// The two field cases are reproduced from their own data:
/// <list type="number">
/// <item>20261214-162735: red e3e4 reveals a red elephant while black answers i6i5. The
/// source square's pixels stayed below the change threshold, and splicing the old dark
/// piece back onto e3 produced a 17-piece red side.</item>
/// <item>20261214-163246: red h0g2 reveals a red elephant and black's confirmed horse g5
/// takes the red horse on i4. The model read i4 as a black elephant; i4 is rule-fixed by
/// the line, and that misread must not reject the move.</item>
/// </list>
/// </para>
/// </summary>
public class JieqiSimulationArchitectureTests
{
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static JieqiGame Played(string fen, params string[] tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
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

    private static BoardObservation FrameOf(char[,] board) =>
        BoardObservation.Read(JieqiTakeoverRendering.Render(board, Geometry), Geometry);

    private static JieqiRead ReadOf(char[,] board, params Square[] uncertain) =>
        new(JieqiBoardClassifier.BoardFen(board), uncertain, 0, null, [], [], false)
        {
            ClassProbabilities = Enumerable.Repeat(Enumerable.Repeat(1d / 16, 16).ToArray(), 90).ToArray()
        };

    // ---------------------------------------------------------------- scenario 1 --------
    // 162735: the source square's pixels did not change; the read still shows the old dark
    // piece there. The simulated board must vacate it instead of keeping the stale piece,
    // so the red side never reaches 17 pieces.
    [Fact]
    public void AStaleSourcePixelDoesNotKeepTheOldPieceAndTheBoardStaysLegal()
    {
        var before = new JieqiGame();
        Assert.True(before.TryMoveToken("e3e4B", out _));
        Assert.True(before.TryMoveToken("i6i5n", out _));
        var after = before.Board;

        // The read of the settled frame: e4 shows B, but e3 is still read as the old X.
        var readBoard = (char[,])after.Clone();
        readBoard[6, 4] = 'X';
        var read = ReadOf(readBoard, [new Square(4, 5)])
            .WithPiece(new Square(4, 5), 'B', JieqiRevealApproval.OcrFusion, "相 81% 融合 B 100%")
            .WithPiece(new Square(8, 4), 'n', JieqiRevealApproval.OcrFusion, "馬 97% 融合 N 99%");

        var game = new JieqiGame();
        var tracker = new JieqiBoardTracker(FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0])), game);
        // The frame pixels only changed on e4 (and i5), exactly the field failure shape.
        var frame = FrameOf(Parse(JieqiGame.InitialFen.Split(' ')[0]));
        var moved = FrameOf(after);
        // e4 = rank 5, file 4; i5 = rank 4, file 8.
        frame.Cells[5 * 9 + 4] = moved.Cells[5 * 9 + 4];
        frame.Cells[4 * 9 + 8] = moved.Cells[4 * 9 + 8];

        var result = tracker.MatchRecognizedPosition(read, game, frame, requireRevealApproval: true);
        var debugPlans = tracker.PlanUnresolved(read, game, frame);
        Assert.True(result.Recognized, result.Message +
            " lines=" + string.Join(";", debugPlans.Select(p => string.Join(" ", p.Line.Select(m => m.Token)))));
        Assert.Equal("e3e4B i6i5n", string.Join(" ", result.Moves.Select(m => m.Token)));

        // The resulting position is legal: 15 dark red pieces + one revealed elephant + the
        // rest is exactly 16 red pieces, never 17.
        var committed = new JieqiGame();
        foreach (var move in result.Moves)
            Assert.True(committed.TryMove(move.From, move.To,
                move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _));
        var redTotal = 0;
        foreach (var piece in committed.Board) if (piece != '\0' && char.IsUpper(piece)) redTotal++;
        Assert.Equal(16, redTotal);
        Assert.Equal('\0', committed.Board[6, 4]);       // e3 vacated
        Assert.Equal('B', committed.Board[5, 4]);        // e4 holds the revealed elephant
    }

    // ---------------------------------------------------------------- scenario 2 --------
    // 163246: the model reads i4 as b, but g5i4 is the confirmed horse capture. The unique
    // line is h0g2B + g5i4; i4 must be rule-fixed and g2 the only evidence cell.
    private const string EightPlies =
        "a3a4P c6c5p i3i4N i6i5b g3g4A h7h4c b0c2A g6g5n";

    [Fact]
    public void TheRuleFixedCaptureSquareIsNotVetoedByAModelMisread()
    {
        var game = Played(JieqiGame.InitialFen, EightPlies.Split(' '));
        var afterBoth = Played(JieqiGame.InitialFen, EightPlies.Split(' ')
            .Append("h0g2B").Append("g5i4").ToArray());
        var shown = afterBoth.Board;
        // The field read named i4 as a black elephant (b); the rules say it is the black
        // horse that just captured there (n).
        var readBoard = (char[,])shown.Clone();
        readBoard[5, 8] = 'b';
        var g2 = new Square(6, 7);
        var read = ReadOf(readBoard, [g2])
            .WithPiece(g2, 'B', JieqiRevealApproval.OcrFusion, "相 98% 融合 B 100%");

        var tracker = new JieqiBoardTracker(FrameOf(game.Board), game);
        var result = tracker.MatchRecognizedPosition(read, game, FrameOf(shown), "h0g2");
        Assert.True(result.Recognized, result.Message);
        Assert.Equal("h0g2B g5i4", string.Join(" ", result.Moves.Select(m => m.Token)));

        var committed = Played(JieqiGame.InitialFen, EightPlies.Split(' '));
        foreach (var move in result.Moves)
            Assert.True(committed.TryMove(move.From, move.To,
                move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out _));
        Assert.Equal('B', committed.Board[7, 6]);   // g2
        Assert.Equal('n', committed.Board[5, 8]);   // i4: black horse, not the model's elephant
        Assert.Equal('\0', committed.Board[4, 6]);  // g5 vacated
        Assert.Equal(1, committed.Pool[true, 'B']);   // one red elephant spent on the reveal
    }

    [Fact]
    public void OnlyTheRevealSquareNeedsEvidence()
    {
        var game = Played(JieqiGame.InitialFen, EightPlies.Split(' '));
        var afterBoth = Played(JieqiGame.InitialFen, EightPlies.Split(' ')
            .Append("h0g2B").Append("g5i4").ToArray());
        var readBoard = (char[,])afterBoth.Board.Clone();
        readBoard[5, 8] = 'b';
        var read = ReadOf(readBoard, [new Square(5, 8)]);
        var frame = FrameOf(afterBoth.Board);

        var plans = new JieqiBoardTracker(FrameOf(game.Board), game)
            .PlanUnresolved(read, game, frame, "h0g2");
        var plan = Assert.Single(plans);
        Assert.Equal(["g2"], plan.NeedsEvidence.Select(c => c.Uci).ToArray());
        Assert.Contains(new Square(5, 8), plan.RuleExplained);   // i4 is rule-fixed
    }

    // ---------------------------------------------------------------- scenario 3 --------
    // Identity belongs to the piece: after i3i4N the red horse moves on and i4 must be
    // empty, with no cached identity left behind.
    [Fact]
    public void AnIdentityMovesWithThePieceAndTheOldSquareIsEmpty()
    {
        var game = Played(JieqiGame.InitialFen, "i3i4N", "a6a5p");
        Assert.Equal('N', game.Board[5, 8]);
        Assert.True(game.TryMoveToken("i4g5", out var move), game.CurrentFen());
        Assert.Equal('\0', move.RevealedIdentity);   // a face-up mover reveals nothing new
        Assert.Equal('\0', game.Board[5, 8]);
        Assert.Equal('N', game.Board[4, 6]);
        Assert.Equal(1, game.Pool[true, 'N']);   // one horse spent on the reveal, one left
    }

    // ---------------------------------------------------------------- scenario 4 --------
    // A revealed piece captured off the board leaves its identity in the tray, never back
    // in the pool, and a later piece entering the old square is not mistaken for it.
    [Fact]
    public void ACapturedIdentityNeverComesBackToItsOldSquare()
    {
        const string fen = "4kx3/R8/9/9/9/9/9/9/9/3K5 b R1A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var game = new JieqiGame();
        game.LoadFen(fen);
        Assert.True(game.TryMove(new Square(5, 0), new Square(4, 1), 'a', null, out _));
        Assert.Equal(1, game.Pool[false, 'A']);
        Assert.True(game.TryMove(new Square(0, 1), new Square(4, 1), null, null, out _));
        Assert.Equal(1, game.Pool[false, 'A']);   // captured, not returned
        Assert.Equal('R', game.Board[1, 4]);      // the rook stands there now
        Assert.Equal(1, game.CapturedBy(true).Known.Count(c => c == 'a'));
    }

    // ---------------------------------------------------------------- scenario 8 --------
    // A unique one-move successor is proven, and its history is the original start plus
    // the missing move — never a new root.
    [Fact]
    public void AUniqueSuccessorExtendsTheOriginalLine()
    {
        var saved = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p");
        var observed = Played(JieqiGame.InitialFen, "a3a4P", "a6a5p", "b2b6C").Board;
        var result = JieqiContinuity.Check(saved, observed);
        Assert.True(result.CanResume, result.Reason);
        Assert.Equal(JieqiGame.InitialFen, result.Reached!.StartFen);
        Assert.Equal("a3a4P a6a5p b2b6C", result.Reached.UciMoveList);
    }

    // --------------------------------------------------------------- simulator units ----
    [Fact]
    public void TheSimulatorNeverMutatesTheCallersGame()
    {
        var game = Played(JieqiGame.InitialFen);
        var before = game.CurrentFen();
        var after = Played(JieqiGame.InitialFen, "a3a4P").Board;
        var candidates = new List<ChessMove[]>
        {
            new[] { new ChessMove(new Square(0, 6), new Square(0, 5)) }
        };
        var line = JieqiLineSimulator.Simulate(game, candidates, after, null, null,
            requireRevealApproval: false, read: null);
        Assert.Equal(before, game.CurrentFen());
        Assert.Single(line.GeometryLines);
        Assert.Equal(0, game.TotalPly);
    }

    [Theory]
    [InlineData("a3a4P a6a5p", "b2b6C", 1)]
    [InlineData("a3a4P", "a6a5p b2b6C", 2)]
    public void ContinuityExtendsRatherThanRestarts(string prefix, string tail, int added)
    {
        var tokenList = prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var saved = Played(JieqiGame.InitialFen, tokenList);
        var observed = Played(JieqiGame.InitialFen,
            tokenList.Concat(tail.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray()).Board;
        var result = JieqiContinuity.Check(saved, observed);
        Assert.True(result.CanResume, result.Reason);
        Assert.Equal(tokenList.Length + added, result.Reached!.TotalPly);
        Assert.Equal(JieqiGame.InitialFen, result.Reached.StartFen);
    }

}
