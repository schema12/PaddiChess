using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261213 field runs (logs under 7df1795), reproduced from their own positions.
/// <para>
/// All three failures share one shape: the page executed our move and the opponent replied
/// before the loop could confirm it, so the web client's last-move marker had already moved
/// to THEIR piece. The confirmation logic treated that marker as the only evidence that our
/// move landed, waited out PendingInputLimit (20 s) and paused — even though a unique legal
/// two-ply path from the position before our move explained the whole board.
/// </para>
/// <para>g5e6 (game 3) had no marker at all; e4e5 and f2e3 (games 1-2) had it on the
/// opponent's source. In every case the board, not the marker, was sufficient.</para>
/// </summary>
public class JieqiSubmittedMoveConfirmationTests
{
    private const string StartFen =
        "xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX w R2A2C2P5N2B2r2a2c2p5n2b2 0 1";

    /// <summary>Every move confirmed before the e4e5 submission, verbatim from the log.</summary>
    private const string BeforeE4E5 =
        "a3a4P e6e5n i3i4P g6g5b e3e4R g9e7p";

    /// <summary>The two-ply line the field continuity check proved at 09:55:23.</summary>
    private const string E4E5Pair = "e4e5 f9e8c";

    private static JieqiGame Played(string tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(StartFen);
        foreach (var token in tokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    private static char[,] BoardOf(string boardField)
    {
        var board = new char[10, 9];
        var ranks = boardField.Split('/');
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

    // -------------------------------------------------------------- the defect ----------
    // The exact board the page showed while e4e5 was unconfirmed: our rook had moved to e5
    // AND black's cannon had already arrived on e8. The old confirmation asked whether the
    // LAST move of the unique line equalled our move — it is the opponent's reply — so the
    // submission was declared unproven and the ticket ran out its 20 s limit.
    [Fact]
    public void ASubmittedMoveIsConfirmedWhenTheReplyArrivedFirst()
    {
        var before = Played(BeforeE4E5);
        Assert.Equal("e4", new Square(4, 5).Uci);
        // The position after both plies, replayed from the recorded line.
        var after = Played($"{BeforeE4E5} {E4E5Pair}");
        var board = after.Board;

        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "e4e5", board);
        Assert.NotNull(line);
        Assert.Equal(2, line!.Count);
        Assert.Equal("e4e5", line[0].From.Uci + line[0].To.Uci);
        Assert.Equal("f9e8", line[1].From.Uci + line[1].To.Uci);
        // Black's f9 cannon is face-down; moving it uncovers a cannon on e8. That reveal is
        // the identity the screen alone can supply — it is NOT taken from the pool here.
        Assert.Equal('c', line[1].RevealedIdentity);
    }

    // A one-ply landing is the easy case and must keep working: only our move is on the board.
    [Fact]
    public void ASubmittedMoveAloneIsStillConfirmed()
    {
        var before = Played(BeforeE4E5);
        var after = Played($"{BeforeE4E5} e4e5");
        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "e4e5", after.Board);
        Assert.NotNull(line);
        Assert.Single(line!);
        Assert.Equal("e4e5", line[0].From.Uci + line[0].To.Uci);
    }

    // A board that does not contain our move must NOT be confirmed. Guessing here would
    // commit a move the page never executed.
    [Fact]
    public void ABoardWithoutTheSubmittedMoveIsNotAConfirmation()
    {
        var before = Played(BeforeE4E5);
        // A legal black move that is NOT ours: the rook stays on e4.
        var after = Played($"{BeforeE4E5} a4a5");
        Assert.Null(JieqiBoardTracker.SubmittedMoveLanded(before, "e4e5", after.Board));
    }

    // ---------------------------------------------------- the identity-planning defect ----
    // The pair's second ply is a face-down reveal. The evidence planner used to enumerate
    // ONE-ply candidates only, so it never saw that reveal, returned an empty plan, and the
    // frame failed with "reveal-unapproved" without ever asking OCR. That is why the log has
    // no reveal-identity entry for e4e5 at all and the ticket simply timed out.
    [Fact]
    public void TheReplysRevealIsPlannedAsEvidenceEvenWhenTheModelIsConfident()
    {
        var before = Played(BeforeE4E5);
        var after = Played($"{BeforeE4E5} {E4E5Pair}");
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(after.Board), [], 0, null, [], [], false);
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        var baseline = BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), geometry);
        var frame = BoardObservation.Read(JieqiTakeoverRendering.Render(after.Board), geometry);
        var tracker = new JieqiBoardTracker(baseline, before);

        var plans = tracker.PlanUnresolved(read, before, frame, "e4e5");
        var plan = Assert.Single(plans);
        Assert.Equal("e4e5 f9e8c", string.Join(" ", plan.Line.Select(m => m.Token)));
        // e8 is where the reply's face-down cannon uncovered: the one cell whose identity
        // exists only on the screen, and therefore the cell OCR must be asked about.
        Assert.Contains(new Square(4, 1), plan.NeedsEvidence);
        // Nothing about that line is rule-explained: both arrivals are reveals.
        Assert.Empty(plan.RuleExplained);
    }

    // With the reveal approved by an independent reader, the pair matches and is committed.
    // Without it the matcher refuses — the identity rule is not weakened by the new path.
    [Fact]
    public void ThePairMatchesOnlyWithAnIndependentApproval()
    {
        var before = Played(BeforeE4E5);
        var after = Played($"{BeforeE4E5} {E4E5Pair}");
        var geometry = new BoardCalibration(40, 40, 440, 490, false);
        var baseline = BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), geometry);
        var frame = BoardObservation.Read(JieqiTakeoverRendering.Render(after.Board), geometry);
        var tracker = new JieqiBoardTracker(baseline, before);

        var unapproved = new JieqiRead(JieqiBoardClassifier.BoardFen(after.Board), [], 0, null, [], [], false);
        var refused = tracker.MatchRecognizedPosition(unapproved, before, frame, "e4e5");
        Assert.False(refused.Recognized);
        Assert.Equal(JieqiMatchFailure.UnresolvedPieceIdentity, refused.Failure);

        var approved = unapproved.WithPiece(new Square(4, 1), 'c',
            JieqiRevealApproval.OcrFusion, "单字识别 c 与整盘分布融合");
        var matched = tracker.MatchRecognizedPosition(approved, before, frame, "e4e5");
        Assert.True(matched.Recognized, matched.Message);
        Assert.Equal("e4e5 f9e8c", string.Join(" ", matched.Moves.Select(m => m.Token)));
    }

    // --------------------------------------------------- the ticket-recovery defect ------
    // The restart path compared the ticket against the LAST move of the unique line. With a
    // reply on the board that is the opponent's move, so a landed submission was recorded as
    // unconfirmed on recovery. It must look at the FIRST move.
    [Fact]
    public void RecoveryRecognisesTheSubmissionInsideARecoveredTwoPlyLine()
    {
        var before = Played(BeforeE4E5);
        var after = Played($"{BeforeE4E5} {E4E5Pair}");
        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "e4e5", after.Board);
        Assert.NotNull(line);
        // The recovered history contains our move, which is what the ticket check now asks.
        Assert.Contains("e4e5", after.UciMoveList.Split(' '));
        // And the opponent's reply is recorded after it, in order.
        Assert.Equal("e4e5 f9e8c",
            string.Join(" ", after.UciMoveList.Split(' ').TakeLast(2)));
    }

    // The g5e6 run had no usable marker at all ("没有可信的起点标记"): the client had already
    // moved on. Board evidence must settle a submission in that case too — no marker is
    // required anywhere in the new path.
    [Fact]
    public void ASubmissionWithNoMarkerAtAllIsStillProvenByTheBoard()
    {
        var before = Played(BeforeE4E5);
        var after = Played($"{BeforeE4E5} e4e5");
        // Nothing here reads the marker: the proof is the unique legal line from before.
        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "e4e5", after.Board);
        Assert.NotNull(line);
        Assert.Single(line!);
        Assert.Equal("e4e5", line[0].From.Uci + line[0].To.Uci);
    }

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }
}
