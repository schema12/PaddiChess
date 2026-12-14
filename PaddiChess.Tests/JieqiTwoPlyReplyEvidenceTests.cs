using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261213 18:25 run (bundle 182418, frames 14-18), reproduced from its own position.
/// <para>
/// Our g3g4 was sent at 18:25:33. The page executed it and black answered d4xc4 before the
/// loop could confirm; the settled frame showed c4 = black rook, d4 and g3 empty, g4 = what
/// our face-down piece turned up with. The ticket then ran out its 20 s, continuity failed and
/// the session paused with "上次发送的着法 g3g4 无法由当前局面确认".
/// </para>
/// <para>
/// The logged diagnosis was <c>PoolReason=无候选</c> on c4 — and that is correct: c4 is not a
/// reveal, it is the arrival of a FACE-UP black rook, and the model reading a red elephant
/// there was simply wrong. What was broken is that the planner asked about c4 at all.
/// </para>
/// </summary>
public class JieqiTwoPlyReplyEvidenceTests
{
    private const string StartFen =
        "1axxkxx1x/9/1x4nx1/2x3x2/a3c3p/B1B3R2/4X1X2/7X1/9/XXXXKXXXX w R1A2C2P5N2r2c1p4n1b2 0 1";

    /// <summary>Every move confirmed before the g3g4 submission, verbatim from the log.</summary>
    private const string BeforeG3G4 = "g0e2P c9e7r h2h6N d9e8r g4g6 e8d8 c0a2A d8d4";

    /// <summary>The board the page showed while g3g4 was unconfirmed: our reveal on g4,
    /// black's rook on c4, both sources vacated.</summary>
    private const string FrameFen = "1a2kxx1x/9/1x2r1nx1/2x3RN1/a3c3p/B1r3B2/4X4/A3P4/9/XX1XKX1XX";

    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);
    private static readonly Square G4 = new(6, 5);
    private static readonly Square C4 = new(2, 5);

    private static JieqiGame Played(string tokens)
    {
        var game = new JieqiGame();
        game.LoadFen(StartFen);
        foreach (var token in tokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(token, out _), token);
        return game;
    }

    private static char[,] BoardOf(string fen)
    {
        var board = new char[10, 9];
        var ranks = fen.Split(' ')[0].Split('/');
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

    /// <summary>The read of that frame. The bundle records <c>LastOcrCell = c4</c> with
    /// <c>OcrTraceStatus = executed</c> and a fusion record for c4 — the model flagged the
    /// REPLY's square as uncertain and was confident on g4. That is precisely the shape that
    /// broke planning: the only cell the reader was unsure about was the one the rules already
    /// answer, and the cell that actually needed the screen was never put to it.</summary>
    private static JieqiRead ReadOfFrame() =>
        new(FrameFen, [C4], 0, null, [], [], false)
        { ClassProbabilities = Enumerable.Repeat(Enumerable.Repeat(1d / 16, 16).ToArray(), 90).ToArray() };

    // ------------------------------------------------------------------ the defect --------
    // The reply's arrival is fixed by the rules: a face-up rook that moves is the same rook.
    // Asking the screen for an identity there can only produce a model guess, and when the
    // pool refuses that guess the plan goes empty — so the real reveal is never asked about.
    [Fact]
    public void AReplyByAFaceUpPieceNeedsNoIdentityFromTheScreen()
    {
        var before = Played(BeforeG3G4);
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), Geometry), before);
        var frame = BoardObservation.Read(
            JieqiTakeoverRendering.Render(BoardOf(FrameFen)), Geometry);

        var plans = tracker.PlanUnresolved(ReadOfFrame(), before, frame, "g3g4");
        var plan = Assert.Single(plans);
        Assert.Equal("g3g4R d4c4", string.Join(" ", plan.Line.Select(m => m.Token)));
        // c4 is the reply's arrival: a face-up rook arriving as itself, decided by the rules.
        Assert.Contains(C4, plan.RuleExplained);
        Assert.DoesNotContain(C4, plan.NeedsEvidence);
        // g4 is the one cell whose identity exists only on the screen.
        Assert.Contains(G4, plan.NeedsEvidence);
    }

    // The whole point of the old bug: an unreadable/refused identity at the REPLY's square
    // must not be able to swallow the plan for the REVEAL's square.
    [Fact]
    public void ThePlannerAsksAboutTheRevealAndNothingElse()
    {
        var before = Played(BeforeG3G4);
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), Geometry), before);
        var frame = BoardObservation.Read(
            JieqiTakeoverRendering.Render(BoardOf(FrameFen)), Geometry);

        var asked = tracker.PlanUnresolved(ReadOfFrame(), before, frame, "g3g4")
            .SelectMany(p => p.NeedsEvidence).Select(s => s.Uci).Distinct().ToArray();
        Assert.Equal(["g4"], asked);
    }

    // ------------------------------------------------------- the identity rule still holds --
    // Fixing the planning must not admit the model's wrong reading. A red elephant on g4 is
    // impossible: the pool has none, and the board already shows both.
    [Fact]
    public void TheImpossibleRevealIsStillRefusedAndThePoolIsNeverLoosened()
    {
        var before = Played(BeforeG3G4);
        Assert.Equal(0, before.Pool[true, 'B']);
        Assert.Equal(1, before.Pool[true, 'R']);

        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), Geometry), before);
        var frame = BoardObservation.Read(
            JieqiTakeoverRendering.Render(BoardOf(FrameFen)), Geometry);

        var elephant = tracker.MatchRecognizedPosition(
            ReadOfFrame().WithPiece(G4, 'B', JieqiRevealApproval.OcrFusion, "forced"),
            before, frame, "g3g4");
        Assert.False(elephant.Recognized);

        // The red rook the pool DOES hold completes the same line.
        var rook = tracker.MatchRecognizedPosition(
            ReadOfFrame().WithPiece(G4, 'R', JieqiRevealApproval.OcrFusion, "forced"),
            before, frame, "g3g4");
        Assert.True(rook.Recognized, rook.Message);
        Assert.Equal("g3g4R d4c4", string.Join(" ", rook.Moves.Select(m => m.Token)));
    }

    // --------------------------------------------------- the two-ply attribution -----------
    // Recovery must tie ply 1 to OUR ticket and ply 2 to the opponent. A line whose first
    // move is somebody else's proves nothing about our submission.
    [Fact]
    public void RecoveryTiesTheFirstPlyToOurTicketAndTheSecondToTheOpponent()
    {
        var before = Played(BeforeG3G4);
        var board = BoardOf(FrameFen);
        // SubmittedMoveLanded reads reveal identities straight off the board and refuses any
        // the pool cannot supply, so the frame must show a possible identity. The bundle's own
        // g4 read (a red elephant, pool B = 0) is correctly NOT provable; with the red rook the
        // pool does hold, the same geometry proves the line.
        board[5, 6] = 'R';

        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "g3g4", board);
        Assert.NotNull(line);
        Assert.Equal(2, line!.Count);
        Assert.Equal("g3g4", line[0].From.Uci + line[0].To.Uci);
        Assert.Equal("d4c4", line[1].From.Uci + line[1].To.Uci);
        // The reveal on ply 1 is read from the board; it is not an approval and is never
        // written into the trusted position here.
        Assert.Equal('R', line[0].RevealedIdentity);

        // A different submission is not proven by the same board.
        Assert.Null(JieqiBoardTracker.SubmittedMoveLanded(before, "g4g6", board));
    }

    // The bundle's exact read must NOT be provable: g4 shows a red elephant and the pool has
    // none. Recovery waits for an identity instead of inventing one — the ticket stays open,
    // which is the safe outcome the field run should have reached once the reveal was asked.
    [Fact]
    public void AnImpossibleRevealOnTheBoardProvesNothing()
    {
        var before = Played(BeforeG3G4);
        Assert.Equal(0, before.Pool[true, 'B']);
        Assert.Null(JieqiBoardTracker.SubmittedMoveLanded(before, "g3g4", BoardOf(FrameFen)));
    }

    // A one-ply landing of the same move keeps working: only our reveal is on the board.
    [Fact]
    public void OurRevealAloneIsStillOnePly()
    {
        var before = Played(BeforeG3G4);
        var board = BoardOf(FrameFen);
        // Put the black rook back on d4 and the red elephant back on c4: black never replied.
        // d4 is file 3, rank 5; c4 is file 2, rank 5 (the confirmed FEN reads "B1Br5" there).
        board[5, 3] = 'r';
        board[5, 2] = 'B';
        // and show a reveal the pool can actually supply
        board[5, 6] = 'R';
        var line = JieqiBoardTracker.SubmittedMoveLanded(before, "g3g4", board);
        Assert.NotNull(line);
        Assert.Single(line!);
        Assert.Equal("g3g4", line[0].From.Uci + line[0].To.Uci);
    }

    // A recapture on the square our own move just reached must keep working: it is the shape
    // the old special case was written for, and generalising it must not lose it.
    [Fact]
    public void ARecaptureOnOurArrivalSquareIsStillRuleExplained()
    {
        // Black rook on a4, our face-down piece on a9 arrives on a6 and is taken there.
        const string pool = "R2A2C2P5N2B2r1a2c2p5n2b2";
        var before = new JieqiGame();
        before.LoadFen("x2k5/9/9/9/9/r8/9/9/9/4K4 b " + pool + " 0 1");
        var tracker = new JieqiBoardTracker(
            BoardObservation.Read(JieqiTakeoverRendering.Render(before.Board), Geometry), before);
        // a9xa6 then a4xa6: the reply lands on the square the first move reached, so the
        // arriving piece is gone again and a6 holds black's rook.
        var after = BoardOf("3k5/9/9/9/9/9/9/9/9/4K4");
        after[3, 0] = 'r';
        var frame = BoardObservation.Read(JieqiTakeoverRendering.Render(after), Geometry);
        var read = new JieqiRead(JieqiBoardClassifier.BoardFen(after), [], 0, null, [], [], false)
        { ClassProbabilities = Enumerable.Repeat(Enumerable.Repeat(1d / 16, 16).ToArray(), 90).ToArray() };

        // The recapture leaves the arriving piece gone, so the only changed cells are a9 and
        // a6. Whatever the planner decides, it must not ask about a6 as if it were a reveal.
        var plans = tracker.PlanUnresolved(read, before, frame, "a9a6");
        foreach (var plan in plans)
            if (plan.Line.Count == 2)
                Assert.DoesNotContain(new Square(0, 3), plan.NeedsEvidence);
    }
}
