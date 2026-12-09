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

    [Fact]
    public void AFullStartPositionNeedsNoRebuild()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var (chosen, reason) = JieqiPoolReconciliation.Choose(game.Board, game.Pool, NoCaptures, NoCaptures);
        Assert.Equal(game.Pool.Serialize(), chosen.Serialize());
        Assert.Contains("沿用", reason);
    }
}
