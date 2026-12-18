using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261213-005016 field failure, reproduced from its own data. A black advisor had
/// already been captured, the board uncovered the second one, and confirming it by hand was
/// refused with a pool-count error. Two advisors exist, so the confirmation was correct.
/// <para>
/// The rejection came from the manual path's historical rebuild: it assembled the STARTING
/// board with the CURRENT pool. Those two never belong to the same position — the current
/// pool has already paid for every reveal since the start — so LoadFen refused the pair with
/// "身份池总数必须不少于该方面上的暗子数" before any identity cell was examined. Confirming
/// a legal second advisor was therefore impossible no matter which identity was picked.
/// </para>
/// <para>
/// The invariant these tests pin: for every identity,
/// initial count = on-board revealed + captured known + pool remainder.
/// </para>
/// </summary>
public class JieqiCapturedIdentityLedgerTests
{
    /// <summary>The game's real starting FEN from the field log.</summary>
    private const string StartFen =
        "xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX w R2A2C2P5N2B2r2a2c2p5n2b2 0 1";

    /// <summary>Every move the field log confirmed before the interrupted d5e7, verbatim.</summary>
    private const string ConfirmedLine =
        "a3a4R c6c5p i3i4P b9c7n b0c2N g6g5p h2h9C i9h9r b2b6B h7h1c a4f4 g9e7n f4f5 h9h5 " +
        "f5c5 c7e8 g0e2P b7c7r c5c7 e8c7 e3e4P h5h4 c3c4N h4e4 c2e3 c7d5 c4d2 e4f4 e3d5 e6e5b";

    /// <summary>The four moves continuity recovered after the interruption (d5e7 f4f5 f0e1C c9e7a).</summary>
    private const string RecoveredPath = "d5e7 f4f5 f0e1C c9e7a";

    /// <summary>The recovered position the log adopted at 00:54:44.</summary>
    private const string RecoveredFen =
        "x2xkx3/9/4a4/xB6x/4brp2/8P/6X2/3NP4/4C2c1/X1XXK2XX w R1A2P2B1a1c1p3b1 0 18";

    private static JieqiGame Played(string startFen, string tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(startFen);
        foreach (var token in tokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    /// <summary>Black advisors counted three ways. Red captures black pieces, so red's chip
    /// tray is where a taken advisor is recorded.</summary>
    private static (int OnBoard, int Captured, int Pool) Advisors(JieqiGame game)
    {
        var onBoard = 0;
        foreach (var piece in game.Board) if (piece == 'a') onBoard++;
        var (known, _) = game.CapturedBy(true);
        return (onBoard, known.Count(c => c == 'a'), game.Pool[false, 'A']);
    }

    // ---------------------------------------------------------------- root cause ----------
    // The defect itself, on the field data: the manual path's rebuild pairs the starting
    // board with the current pool, which is not a position and cannot load.
    [Fact]
    public void TheManualPathRebuildThatCausedTheRefusalIsNotAPosition()
    {
        var game = Played(StartFen, ConfirmedLine);
        var currentPool = game.Pool.Serialize();
        // The starting board alone has 15 face-down red pieces and 15 face-down black pieces;
        // the current pool has already paid for every reveal, so it covers far fewer.
        var broken = $"{StartFen.Split(' ')[0]} {(game.RedToMove ? 'w' : 'b')} {currentPool} 0 1";
        // The old code rejected this board with "身份池总数必须不少于暗子数" before any
        // identity was examined — the exact field failure this change removes. Board facts
        // now load; only engine knowledge is flagged.
        var reloaded = new JieqiGame();
        reloaded.LoadFen(broken);
        Assert.NotNull(reloaded.UrnDiagnostic);
        Assert.Null(reloaded.ValidateBoardStructure());
    }

    // The fixed rebuild: the starting FEN replayed reproduces the field's own recovered
    // position, including its pool and its advisor count.
    [Fact]
    public void TheFixedRebuildReproducesTheFieldPosition()
    {
        var game = Played(StartFen, ConfirmedLine);
        Assert.True(JieqiTakeoverSession.RebuildHistoricalPosition(StartFen, ConfirmedLine,
            game.Pool.Serialize(), game.RedToMove, out var rebuilt, out var problem), problem);
        Assert.Equal(game.CurrentFen(), rebuilt.CurrentFen());
        // Before the recovered path, no advisor stands on the board and the pool still holds
        // both: 0 + 0 + 2 = 2. Both are therefore available, which is why confirming an advisor
        // on the next uncovered square is legal rather than a third advisor.
        Assert.Equal((0, 0, 2), Advisors(rebuilt));
    }

    // ---------------------------------------------------------------- scenario 1 ----------
    // One advisor already captured and the second uncovered on the board accounts for both.
    // This is the confirmation the field user made, at the exact position it was made.
    [Fact]
    public void OneCapturedAdvisorPlusOneRevealedAdvisorAccountForBoth()
    {
        // The pending frame's board holds no revealed advisor: the four-ply recovery path is
        // what uncovers one. Both are still available before it.
        var game = Played(StartFen, ConfirmedLine);
        Assert.Equal((0, 0, 2), Advisors(game));

        // The recovered path's last move c9e7a uncovers one advisor: the pool spends exactly
        // one slot for it (2 -> 1) and the board gains exactly that piece. One advisor is now
        // on the board, one is still available, none was captured: 1 + 0 + 1 = 2.
        foreach (var token in RecoveredPath.Split(' '))
            Assert.True(game.TryMoveToken(token, out _), token);
        Assert.Equal(RecoveredFen, game.CurrentFen());
        Assert.Equal((1, 0, 1), Advisors(game));
        // Which is exactly why confirming the OTHER advisor next is legal, not a third advisor:
        // the pool still holds it. The blocking defect was the historical rebuild, not the count.
        Assert.Equal(JieqiIdentityPool.InitialCount('A'),
            Advisors(game).OnBoard + Advisors(game).Captured + Advisors(game).Pool);
        Assert.Null(game.ValidateIdentityBookkeeping());
    }

    // ---------------------------------------------------------------- scenario 3 ----------
    // A genuinely exhausted stock is still refused: a third advisor can never be assigned.
    [Fact]
    public void AThirdAdvisorIsStillRefusedWhenBothAreAccountedFor()
    {
        var pool = JieqiIdentityPool.TryParse("R2A2C2P5N2B2r2a2c2p5n2b2")!;
        Assert.True(pool.Deduct(false, 'A'));
        Assert.True(pool.Deduct(false, 'A'));
        Assert.Equal(0, pool[false, 'A']);
        Assert.False(pool.Deduct(false, 'A'));
        Assert.Equal(0, pool[false, 'A']);
    }

    // ---------------------------------------------------------------- scenario 4 ----------
    // A captured advisor keeps its identity and never returns to the pool.
    [Fact]
    public void ACapturedAdvisorStaysInTheCaptureRecordAndNeverReturnsToThePool()
    {
        // A real reveal-then-capture sequence. Black's face-down advisor on f9 uncovers
        // diagonally onto e8; red's rook on a8 shares that rank and takes it in one run.
        // The tray keeps the identity and the pool never gets the slot back.
        const string fen = "4kx3/R8/9/9/9/9/9/9/9/3K5 b R1A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var game = new JieqiGame();
        game.LoadFen(fen);
        Assert.Equal((0, 0, 2), Advisors(game));

        // The reveal spends one slot; nothing is captured yet.
        Assert.True(game.TryMove(new Square(5, 0), new Square(4, 1), 'a', null, out _));
        Assert.Equal((1, 0, 1), Advisors(game));

        // Red's rook takes the now face-up advisor. A face-up victim carries no identity
        // suffix — its identity is already on the board and is recorded from there — so the
        // capture deduces nothing new and the pool must stay at 1, not go back to 2.
        Assert.True(game.TryMove(new Square(0, 1), new Square(4, 1), null, null, out _));
        Assert.Equal((0, 1, 1), Advisors(game));
        Assert.Null(game.ValidateIdentityBookkeeping());

        // Undo is history navigation, not a ledger change: back exactly one step each way.
        Assert.True(game.Undo());
        Assert.Equal((1, 0, 1), Advisors(game));
        Assert.True(game.Redo());
        Assert.Equal((0, 1, 1), Advisors(game));
        // The invariant, after a real capture: 2 = 0 on board + 1 captured + 1 still in pool.
        var after = Advisors(game);
        Assert.Equal(JieqiIdentityPool.InitialCount('A'),
            after.OnBoard + after.Captured + after.Pool);
    }

    // ---------------------------------------------------------------- scenario 2 ----------
    // Automatic and manual assignment reach the same ledger for a reveal: both spend exactly
    // one pool slot, and neither touches the capture record.
    [Fact]
    public void TheAutomaticAndManualRevealPathsSpendExactlyOneAdvisor()
    {
        // Black to move with one face-down black advisor on d9 and red's king safe: a legal
        // reveal move that uncovers the advisor.
        const string fen = "3xkx3/9/9/9/9/9/9/9/3R5/4K4 b R1A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var auto = Played(fen, "d9e8a");
        Assert.Equal('a', auto.AppliedMoves[^1].RevealedIdentity);
        Assert.Equal((1, 0, 1), Advisors(auto));

        var manual = new JieqiGame();
        manual.LoadFen(fen);
        Assert.True(manual.TryMove(new Square(3, 0), new Square(4, 1), 'a', null, out _));
        Assert.Equal(auto.CurrentFen(), manual.CurrentFen());
        Assert.Equal(Advisors(auto), Advisors(manual));
        Assert.Equal((1, 0, 1), Advisors(manual));
    }

    // ------------------------------------------------ scenario 4 (the second defect) ------
    // Recovery is where the capture record was lost. ResumeFromContinuityAsync persisted a
    // zeroed JieqiCaptureState instead of the adopted game's record, and the persisted counts
    // are exactly what a later connect rebuilds the pool from. So a captured advisor came back
    // as still available and the next confirmed advisor was refused as a third one.
    [Fact]
    public void ARecoveredGameCarriesItsCaptureRecordAndThePersistedCountsMatch()
    {
        // Red uncovers black's advisor on e8 and takes it, then black shifts its king: the
        // board recovery has to explain is one ply past the saved position, so recovery
        // replays the saved GAME (its start FEN plus its tokens) and keeps its capture record.
        const string start = "4kx3/R8/9/9/9/9/9/9/9/3K5 b R1A2C2P5N2B2r2a2c2p5n2b2 0 1";
        var played = Played(start, "f9e8a a8e8");
        Assert.Equal((0, 1, 1), Advisors(played));
        // The saved game a resume starts from is rebuilt from its own start FEN + tokens,
        // exactly as JieqiLogicalBaseline.Restore does in production.
        var saved = Played(start, played.UciMoveList);
        Assert.Equal((0, 1, 1), Advisors(saved));
        // One more black move: the board the resumed session is looking at.
        var next = Played(start, played.UciMoveList);
        Assert.True(next.TryMove(new Square(4, 0), new Square(5, 0), null, null, out _));
        var observed = (char[,])next.Board.Clone();

        var result = JieqiContinuity.Check(saved, observed);
        Assert.True(result.CanResume, result.Reason);
        Assert.NotNull(result.Reached);
        var reached = result.Reached!;

        // The adopted game still knows the advisor is gone: none on the board, one captured,
        // one left in the pool.
        Assert.Equal((0, 1, 1), Advisors(reached));
        Assert.Equal(3, reached.TotalPly);

        // What a resume PERSISTS must be these counts, not zeros. Zeroes would tell the next
        // connect that no advisor was ever taken, and a pool rebuilt from them would hand the
        // slot back — which is exactly how a legal second advisor became a "third" one.
        var redCaptures = JieqiCaptureReconciliation.CapturesBy(reached, true);
        Assert.Equal(1, redCaptures.A);
        Assert.Equal(0, redCaptures.Unknown);
        var rebuilt = JieqiCaptureReconciliation.ComputePool(reached.Board, redCaptures,
            JieqiCaptureReconciliation.CapturesBy(reached, false));
        Assert.Equal(1, rebuilt[false, 'A']);
        Assert.Equal(JieqiIdentityPool.InitialCount('A'),
            Advisors(reached).OnBoard + Advisors(reached).Captured + rebuilt[false, 'A']);
        Assert.Equal(2, JieqiIdentityPool.InitialCount('A'));
    }
}
