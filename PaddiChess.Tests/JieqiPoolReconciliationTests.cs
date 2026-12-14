using PaddiXiangqi.Core;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Choosing the identity pool when a board is connected or re-located. A jieqi board cannot
/// describe its own pool: a face-down piece captured without being revealed leaves nothing
/// on the board to count. Carrying the live game's pool is therefore the only way to keep a
/// re-locate consistent, and rebuilding it is the honest fallback when there is nothing to
/// carry.
/// </summary>
public class JieqiPoolReconciliationTests
{
    private const string Pool = "R2A2C2P5N2B2r2a2c2p5n2b2";
    private static readonly JieqiCaptureState NoCaptures = new(0, 0, 0, 0, 0, 0, 0);

    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    /// <summary>The board of the 021530/021447 field logs: two red cannons already revealed,
    /// while the pool still claimed both were face-down.</summary>
    private const string TwoRedCannons = "3k5/9/9/9/9/9/2C6/9/9/2C1K4 w " + Pool + " 0 1";

    [Fact]
    public void APoolThatStillDescribesTheBoardIsKeptExactly()
    {
        // Two red cannons on the board means the red cannon pool must be empty; a pool that
        // still holds them is what caused "红方C的已揭示数量超过初始数减去身份池".
        var game = GameOf("3k5/9/9/9/9/9/9/9/9/4K4 w " + Pool + " 0 1");
        var live = game.Pool.Copy();
        live.Deduct(true, 'C'); live.Deduct(true, 'C');
        var (chosen, reason) = JieqiPoolReconciliation.Choose(game.Board, live, NoCaptures, NoCaptures);
        Assert.Equal(live.Serialize(), chosen.Serialize());
        Assert.Contains("沿用", reason);
    }

    [Fact]
    public void AStaleFullPoolIsRejectedForABoardWithRevealedPieces()
    {
        var game = GameOf(TwoRedCannons);
        var full = JieqiIdentityPool.TryParse(Pool)!;
        var problem = JieqiPoolReconciliation.Problem(game.Board, full);
        Assert.NotNull(problem);
        Assert.Contains("已揭示数量超过初始数减去身份池", problem);
    }

    [Fact]
    public void AStalePoolIsRebuiltFromTheBoardInsteadOfBeingKept()
    {
        var game = GameOf(TwoRedCannons);
        var full = JieqiIdentityPool.TryParse(Pool)!;
        var (chosen, reason) = JieqiPoolReconciliation.Choose(game.Board, full, NoCaptures, NoCaptures);
        Assert.Null(JieqiPoolReconciliation.Problem(game.Board, chosen));
        Assert.Equal(0, chosen[true, 'C']);      // both red cannons are on the board
        Assert.Equal(5, chosen[true, 'P']);      // nothing else was touched
        Assert.Contains("重建", reason);
    }

    [Fact]
    public void APoolWithTooFewIdentitiesForTheDarksIsRejected()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var starved = JieqiIdentityPool.TryParse("R1A1C1P1N1B1r1a1c1p1n1b1")!;
        var problem = JieqiPoolReconciliation.Problem(game.Board, starved);
        Assert.NotNull(problem);
        Assert.Contains("少于棋盘上的", problem);
    }

    [Fact]
    public void WithNoLiveGameThePoolIsRebuiltAndUnknownDarksAreNotInvented()
    {
        var game = GameOf(TwoRedCannons);
        var (chosen, reason) = JieqiPoolReconciliation.Choose(game.Board, null, NoCaptures, NoCaptures);
        Assert.Null(JieqiPoolReconciliation.Problem(game.Board, chosen));
        Assert.Equal(0, chosen[true, 'C']);
        Assert.Contains("重建", reason);
        // A known capture is deducted from the side that lost it: red's chips are black pieces.
        var (withCapture, _) = JieqiPoolReconciliation.Choose(game.Board, null,
            new JieqiCaptureState(1, 0, 0, 0, 0, 0, 0), NoCaptures);
        Assert.Equal(1, withCapture[false, 'R']);
    }

    // ------------------------------------------------------- the 20261213 18:22 defect ------
    // The rebuilt root from that run: two red rooks already on the board (R5R2 / R5R2) while
    // the carried history pool still held a red rook. Comparing TOTAL counts was satisfied
    // (13 identities for 13 face-down pieces), so the old code kept the illegal pool; LoadFen
    // accepted it (per-type consistency is not checked there) and the next reveal failed deep
    // inside an unrelated move with "红方R的已揭示数量超过初始数减去身份池".
    private const string TwoRedRooks =
        "xxxxkxx1x/9/1x4nx1/2x1x1x2/a7p/R5R2/2X1X1X2/1X5X1/9/XXXXKXXXX w " +
        "R1A2C2P5N1B2r2a1c2p4n1b2 0 1";

    [Fact]
    public void ATotalCountIsNotAConsistencyCheck()
    {
        var game = GameOf(TwoRedRooks);
        var carried = JieqiIdentityPool.TryParse("R1A2C2P5N1B2r2a1c2p4n1b2")!;
        // "Enough pieces" is satisfied — this is exactly why the old proxy passed.
        Assert.True(carried.Total(true) >= JieqiGame.CountDark(game.Board, true));
        Assert.True(carried.Total(false) >= JieqiGame.CountDark(game.Board, false));
        // The pool is nevertheless illegal: it still claims a red rook while two are on show.
        Assert.NotNull(JieqiPoolReconciliation.Problem(game.Board, carried));
        Assert.Contains("红方R的已揭示数量超过初始数减去身份池",
            JieqiPoolReconciliation.Problem(game.Board, carried));
    }

    [Fact]
    public void TheRebuiltRootFromThatRunIsConsistentAndRefusesTheIllegalPool()
    {
        var game = GameOf(TwoRedRooks);
        var carried = JieqiIdentityPool.TryParse("R1A2C2P5N1B2r2a1c2p4n1b2")!;
        var (chosen, _) = JieqiPoolReconciliation.Choose(game.Board, carried, NoCaptures, NoCaptures);
        Assert.Equal(0, chosen[true, 'R']);   // both red rooks are on the board
        var rebuilt = new JieqiGame();
        rebuilt.LoadFen($"{(TwoRedRooks.Split(' ')[0])} w {chosen.Serialize()} 0 1");
        Assert.Null(rebuilt.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void AnInconsistentRebuildIsRefusedRatherThanAdopted()
    {
        // The gate itself: an adopted root must pass ValidateIdentityBookkeeping. Loading the
        // illegal pool directly is accepted by LoadFen, which is why the gate has to exist.
        var game = GameOf(TwoRedRooks);
        var illegal = JieqiIdentityPool.TryParse("R1A2C2P5N1B2r2a1c2p4n1b2")!;
        var adopted = new JieqiGame();
        adopted.LoadFen($"{TwoRedRooks.Split(' ')[0]} w {illegal.Serialize()} 0 1");
        Assert.NotNull(adopted.ValidateIdentityBookkeeping());
        Assert.Contains("红方R的已揭示数量超过初始数减去身份池",
            adopted.ValidateIdentityBookkeeping());
    }

    [Fact]
    public void AFullStartPositionNeedsNoRebuild()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var (chosen, reason) = JieqiPoolReconciliation.Choose(game.Board, game.Pool, NoCaptures, NoCaptures);
        Assert.Equal(game.Pool.Serialize(), chosen.Serialize());
        Assert.Contains("沿用", reason);
    }
}
