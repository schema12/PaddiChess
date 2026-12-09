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
        var game = GameOf(TwoSources);
        var tracker = new JieqiBoardTracker(FrameOf(TwoSources), game);

        var plans = tracker.PlanUnresolved(ReadOf(ArrivalAtA6, A6), game, FrameOf(ArrivalAtA6));
        Assert.NotEmpty(plans);

        // One source square can offer several destinations, so group rather than index.
        var bySource = plans.GroupBy(p => p.Line[0].From.Uci)
            .ToDictionary(g => g.Key, g => g.ToArray());
        Assert.True(bySource.ContainsKey("a4"), string.Join(";", bySource.Keys));
        Assert.True(bySource.ContainsKey("a9"), string.Join(";", bySource.Keys));

        // The face-up rook's arrival is fixed by the rules: nothing to read.
        var rookLine = bySource["a4"].Single(p => p.Line[0].To == A6);
        Assert.Empty(rookLine.NeedsEvidence);
        Assert.Contains(A6, rookLine.RuleExplained);

        // The face-down piece's arrival is NOT: what it turned up with exists only on the
        // screen. Treating it as explained is exactly what stalled the 015136 read.
        var darkLine = bySource["a9"].Single(p => p.Line[0].To == A6);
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
    public void NoUnresolvedCellMeansNoPlanAtAll()
    {
        var game = GameOf(TwoSources);
        var tracker = new JieqiBoardTracker(FrameOf(TwoSources), game);
        Assert.Empty(tracker.PlanUnresolved(ReadOf(ArrivalAtA6), game, FrameOf(ArrivalAtA6)));
    }
}
