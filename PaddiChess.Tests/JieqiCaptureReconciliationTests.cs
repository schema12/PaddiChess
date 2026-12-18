using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The review window's identity pool must follow jieqi rules, not UI bookkeeping.
/// These tests pin the two defects found in the audit: capture restoration ran
/// before the chips existed, and each side's chips were deducted from its own pool.
/// </summary>
public class JieqiCaptureReconciliationTests
{
    private static char[,] StartBoard()
    {
        var board = new char[10, 9];
        const string back = "RNBAKABNR";
        for (var f = 0; f < 9; f++)
        {
            board[9, f] = back[f] == 'K' ? 'K' : 'X';
            board[0, f] = back[f] == 'K' ? 'k' : 'x';
            if (f is 1 or 7) { board[7, f] = 'X'; board[2, f] = 'x'; }
            if (f % 2 == 0) { board[6, f] = 'X'; board[3, f] = 'x'; }
        }
        board[9, 4] = 'K';
        board[0, 4] = 'k';
        return board;
    }

    private static JieqiCaptureState None => new(0, 0, 0, 0, 0, 0, 0);

    [Fact]
    public void StartBoardWithNoCaptures_YieldsFullPools()
    {
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), None, None);
        Assert.Equal("R2A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r2a2c2p5n2b2", pool.SerializeSide(false));
    }

    [Fact]
    public void RedCapturedBlackRook_ReducesBlackPoolOnly()
    {
        // Red captured a black rook: one black rook is gone from the board entirely.
        var red = new JieqiCaptureState(R: 1, N: 0, B: 0, A: 0, C: 0, P: 0, Unknown: 0);
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), red, None);
        Assert.Equal("R2A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r1a2c2p5n2b2", pool.SerializeSide(false));
        Assert.Equal(1, pool[false, 'R']);
        Assert.Equal(2, pool[true, 'R']);
    }

    [Fact]
    public void BlackCapturedRedPawn_ReducesRedPoolOnly()
    {
        var black = new JieqiCaptureState(R: 0, N: 0, B: 0, A: 0, C: 0, P: 2, Unknown: 0);
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), None, black);
        Assert.Equal("R2A2C2P3N2B2", pool.SerializeSide(true));
        Assert.Equal("r2a2c2p5n2b2", pool.SerializeSide(false));
    }

    [Fact]
    public void RevealedPieceOnBoard_IsDeductedFromItsOwner()
    {
        // A revealed red rook on the board left red's pool; the start board's X on
        // that square is replaced by the revealed R.
        var board = StartBoard();
        board[9, 0] = 'R';
        var pool = JieqiCaptureReconciliation.ComputePool(board, None, None);
        Assert.Equal("R1A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r2a2c2p5n2b2", pool.SerializeSide(false));
    }

    [Fact]
    public void UnknownDarkCapture_LeavesBothPoolsUntouched()
    {
        // The engine writes a 4-character token for an unknown face-down victim and
        // does not deduct the pool, so our reconciliation must agree.
        var red = new JieqiCaptureState(0, 0, 0, 0, 0, 0, Unknown: 3);
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), red, None);
        Assert.Equal("R2A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r2a2c2p5n2b2", pool.SerializeSide(false));
    }

    [Fact]
    public void BothSidesCapture_ReducesEachPoolIndependently()
    {
        var red = new JieqiCaptureState(R: 1, N: 1, B: 0, A: 0, C: 0, P: 0, Unknown: 0);
        var black = new JieqiCaptureState(R: 0, N: 0, B: 0, A: 1, C: 1, P: 1, Unknown: 0);
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), red, black);
        Assert.Equal("R2A1C1P4N2B2", pool.SerializeSide(true));
        Assert.Equal("r1a2c2p5n1b2", pool.SerializeSide(false));
    }

    [Fact]
    public void CaptureChipsNeverPushAPoolNegative()
    {
        var red = new JieqiCaptureState(R: 2, N: 2, B: 2, A: 2, C: 2, P: 5, Unknown: 0);
        var black = new JieqiCaptureState(R: 2, N: 2, B: 2, A: 2, C: 2, P: 5, Unknown: 0);
        var pool = JieqiCaptureReconciliation.ComputePool(StartBoard(), red, black);
        Assert.Equal("-", pool.Serialize());
        Assert.All(pool.Red, count => Assert.Equal(0, count));
        Assert.All(pool.Black, count => Assert.Equal(0, count));
    }

    [Fact]
    public void ReconciliationMatchesJieqiGameInvariant()
    {
        // The computed pool must satisfy the same "pool covers face-down count" rule
        // the FEN loader enforces, otherwise the review window could accept a board
        // that ConnectAsync then rejects.
        //
        // Red reveals its a0 rook: one red dark and one red pool identity leave.
        // Black reveals its a9 rook and red captured one black knight, so black is
        // down one dark cell (removed) and one pool identity (the captured knight).
        var board = StartBoard();
        board[9, 0] = 'R';
        board[0, 0] = 'r';
        board[0, 8] = '\0'; // captured black piece is gone from the board
        Assert.Equal(14, JieqiGame.CountDark(board, true));
        Assert.Equal(13, JieqiGame.CountDark(board, false));

        var red = new JieqiCaptureState(R: 0, N: 1, B: 0, A: 0, C: 0, P: 0, Unknown: 0);
        var pool = JieqiCaptureReconciliation.ComputePool(board, red, None);
        Assert.Equal("R1A2C2P5N2B2", pool.SerializeSide(true));
        Assert.Equal("r1a2c2p5n1b2", pool.SerializeSide(false));
        Assert.Equal(14, pool.Total(true));
        Assert.Equal(13, pool.Total(false));

        var fen = $"{JieqiBoardClassifier.BoardFen(board)} w {pool.Serialize()} 0 1";
        var game = new JieqiGame();
        game.LoadFen(fen);
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void StandardOpening_HasThirtyFaceDownPiecesAndTwoRevealedKings()
    {
        var board = StartBoard();
        Assert.Equal(15, JieqiGame.CountDark(board, true));
        Assert.Equal(15, JieqiGame.CountDark(board, false));
        Assert.NotNull(JieqiGame.FindKing(board, true));
        Assert.NotNull(JieqiGame.FindKing(board, false));
        // Standard jieqi start loads through the shared FEN path.
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        Assert.Equal(JieqiBoardClassifier.BoardFen(board), JieqiBoardClassifier.BoardFen(game.Board));
    }

    [Fact]
    public void StandardOpening_IsPlayableAsJieqi()
    {
        var game = new JieqiGame();
        game.LoadFen(JieqiGame.InitialFen);
        Assert.NotEmpty(game.AllLegalMoves());
        // A face-down move must supply a reveal identity, proving it is a face-down reveal move.
        Assert.All(game.AllLegalMoves().Where(m => JieqiGame.IsDark(game.Board[m.From.Rank, m.From.File])),
            move => Assert.NotEqual('\0', move.RevealedIdentity));
    }
}
