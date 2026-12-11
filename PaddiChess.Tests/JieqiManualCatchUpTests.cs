using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Regressions from the 20261211 run: the web page had already played a dark move AND further
/// moves while the program still waited on the arrival identity. The player's manual pick
/// belongs to the HISTORICAL move, not to the current screen; an old observation must not be
/// written as the current board, and the pending move must never be re-sent.
/// </summary>
public class JieqiManualCatchUpTests
{
    private static JieqiGame GameOf(string fen)
    {
        var game = new JieqiGame();
        game.LoadFen(fen);
        return game;
    }

    private static char[,] After(string fen, params string[] tokens)
    {
        var game = GameOf(fen);
        foreach (var token in tokens) Assert.True(game.TryMoveToken(token, out _), token);
        return game.Board;
    }

    [Fact]
    public void TheConfirmedHistoryWithManualIdentityIsAValidPredecessor()
    {
        var before = GameOf(JieqiGame.InitialFen);
        foreach (var t in new[] { "a3a4P", "i6i5p" }) Assert.True(before.TryMoveToken(t, out _));
        var withManual = GameOf(before.StartFen);
        foreach (var t in before.UciMoveList.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(withManual.TryMoveToken(t, out _));
        Assert.True(withManual.TryMoveToken("a4a5", out _));

        var later = After(withManual.CurrentFen().Split(' ')[0] + " b " + withManual.Pool.Serialize() + " 0 1",
            "i5i4");
        var result = JieqiContinuity.Check(withManual, later);
        Assert.True(result.CanResume, result.Reason);
        Assert.NotNull(result.Reached);
    }

    [Fact]
    public void AnImpossibleLaterBoardForcesRebuild()
    {
        var completing = GameOf(JieqiGame.InitialFen);
        Assert.True(completing.TryMoveToken("a3a4P", out _));
        var impossible = (char[,])completing.Board.Clone();
        impossible[5, 4] = 'R'; impossible[5, 5] = 'R'; impossible[5, 6] = 'R';
        var result = JieqiContinuity.Check(completing, impossible);
        Assert.False(result.CanResume);
        Assert.Equal(JieqiContinuityVerdict.ManualResyncRequired, result.Verdict);
    }

    [Fact]
    public void ManualIdentityIsDeductedFromThePoolExactlyOnce()
    {
        var game = GameOf(JieqiGame.InitialFen);
        var before = game.Pool[true, 'P'];
        Assert.True(game.TryMoveToken("a3a4P", out _));
        Assert.Equal(before - 1, game.Pool[true, 'P']);
        // A dark reveal deducts exactly once; the pool must not double-charge it.
        Assert.Equal(JieqiIdentityPool.InitialCount('P') - 1, game.Pool[true, 'P']);
    }

    [Fact]
    public void AGapOfSeveralMovesIsProvenNotAssumed()
    {
        var saved = GameOf(JieqiGame.InitialFen);
        Assert.True(saved.TryMoveToken("a3a4P", out _));
        var later = After(saved.CurrentFen().Split(' ')[0] + " b " + saved.Pool.Serialize() + " 0 1",
            "i6i5p", "a4a5");
        var result = JieqiContinuity.Check(saved, later);
        Assert.True(result.CanResume, result.Reason);
        Assert.NotNull(result.Reached);
        Assert.Equal(2, result.Path!.Count);
    }
}
