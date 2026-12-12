using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Planning which cells need evidence, per candidate legal line. The 015136 field failure is
/// the whole reason this exists: a face-up line explained the arrival square by the rules,
/// and that explanation was then applied to a face-down line as well — so the face-down
/// arrival was never asked for an identity and the read paused with no candidate at all.
/// </summary>
public class JieqiUnresolvedPlanTests
{
    private const string Pool = "R2A2C2P5N2B2r1a2c2p5n2b2";
    private static readonly BoardCalibration Geometry = new(40, 40, 440, 490, false);

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static BoardObservation FrameOf(string fen) =>
        BoardObservation.Read(JieqiTakeoverRendering.Render(GameOf(fen).Board), Geometry);

    /// <summary>A read of the shown board with the listed cells marked uncertain.</summary>
    private static JieqiRead ReadOf(string fen, params Square[] uncertain) =>
        new(fen.Split(' ')[0], uncertain, 0, null, [], Enumerable.Repeat(.2, 90).ToArray(), false);

    // A black face-down piece on a9 (rook role) and a face-up black rook on a4 can BOTH step
    // to a6. The board after either move looks the same — a black rook on a6 — so the two
    // lines differ only in what the face-down piece turned up with. That is the 015136 shape:
    // the revealed line must not excuse the face-down line from supplying its evidence.
    private const string TwoSources = "x2k5/9/9/9/9/r8/9/9/9/4K4 b " + Pool + " 0 1";
    private const string ArrivalAtA6 = "x2k5/9/9/r8/9/9/9/9/9/4K4 b " + Pool + " 0 1";
    private static readonly Square A6 = new(0, 3);

    [Fact]
    public void ARevealedMoverDoesNotExcuseAFaceDownMoverFromSupplyingEvidence()
    {
        // The 015136 shape: a face-up rook on a4 and a face-down piece on a9 can both arrive
        // on a6. The face-up line's arrival is fixed by the rules, so nothing has to be read
        // there. The face-down line is different: what its piece turned up with exists ONLY on
        // the screen, and treating it as rule-explained is what stalled that read. Both boards
        // are planned here, each against its own move, so the two accounts cannot leak.
        // (1) The revealed rook's own move from TwoSources.
        var game = GameOf(TwoSources);
        var tracker = new JieqiBoardTracker(FrameOf(TwoSources), game);
        var rookPlans = tracker.PlanUnresolved(ReadOf(ArrivalAtA6, A6), game, FrameOf(ArrivalAtA6));
        var rookLine = Assert.Single(rookPlans);
        Assert.Equal("a4", rookLine.Line[0].From.Uci);
        Assert.Equal(A6, rookLine.Line[0].To);
        Assert.Empty(rookLine.NeedsEvidence);
        Assert.Contains(A6, rookLine.RuleExplained);

        // (2) The face-down piece on a9 making the same arrival, with no rook to explain it.
        var darkBefore = "x2k5/9/9/9/9/9/9/9/9/4K4 b " + Pool + " 0 1";
        var darkAfter = "3k5/9/9/r8/9/9/9/9/9/4K4 b " + Pool + " 0 1";
        var darkTracker = new JieqiBoardTracker(FrameOf(darkBefore), GameOf(darkBefore));
        var darkPlans = darkTracker.PlanUnresolved(ReadOf(darkAfter, A6), GameOf(darkBefore),
            FrameOf(darkAfter));
        var darkLine = Assert.Single(darkPlans, p => p.Line[0].From.Uci == "a9");
        Assert.Equal(A6, darkLine.Line[0].To);
        // The arrival is the only cell that needs evidence: what the piece became.
        Assert.Contains(A6, darkLine.NeedsEvidence);
        Assert.DoesNotContain(A6, darkLine.RuleExplained);
    }

    [Fact]
    public void APlanOnlyNamesCellsItsOwnLineLeavesUndecided()
    {
        var game = GameOf(TwoSources);
        var tracker = new JieqiBoardTracker(FrameOf(TwoSources), game);
        var plans = tracker.PlanUnresolved(ReadOf(ArrivalAtA6, A6), game, FrameOf(ArrivalAtA6));
        foreach (var plan in plans)
            foreach (var cell in plan.NeedsEvidence)
                Assert.DoesNotContain(cell, plan.RuleExplained);
    }

    [Fact]
    public void NoUnresolvedCellMeansNoEvidenceForAFaceUpMove()
    {
        // A face-up mover's arrival is fixed by the rules, so a frame in which the read is
        // certain and the only move is by a revealed piece needs no second opinion at all.
        var game = GameOf(TwoSources);
        var tracker = new JieqiBoardTracker(FrameOf(TwoSources), game);
        var plans = tracker.PlanUnresolved(ReadOf(ArrivalAtA6), game, FrameOf(ArrivalAtA6));
        foreach (var plan in plans)
            Assert.Empty(plan.NeedsEvidence);
    }

    [Fact]
    public void AConfidentReadOfARevealStillNeedsEvidence()
    {
        // The 224235 defect in planning form: the model is certain about the square a
        // face-down piece arrived on. Nothing was marked uncertain, yet the identity exists only
        // on the screen — one model naming it confidently is not an independent approval.
        const string before = "x2k5/9/9/9/9/9/9/9/9/4K4 b " + Pool + " 0 1";
        const string after = "3k5/9/9/r8/9/9/9/9/9/4K4 b " + Pool + " 0 1";
        var game = GameOf(before);
        var tracker = new JieqiBoardTracker(FrameOf(before), game);
        var plans = tracker.PlanUnresolved(ReadOf(after), game, FrameOf(after));
        var plan = Assert.Single(plans, p => p.Line[0].From.Uci == "a9");
        // The arrival is the one cell that must be read: the model's r is not evidence.
        Assert.Contains(A6, plan.NeedsEvidence);
        Assert.DoesNotContain(A6, plan.RuleExplained);
    }
}
