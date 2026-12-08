using PaddiXiangqi.Core;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field case (game 15): the player moved a face-down black horse from h9 to g7. The board
/// model read the vacated source as empty at 78% (below 0.80) with an unreliable OCR, and
/// the arrival as n 39% / p 18% with OCR 馬 93%. The old flat cartesian product of all
/// unresolved cells died because the source had no OCR candidate, and the low-confidence
/// Top1 n skipped the joint fusion because it already carried a side. Both are fixed here
/// against a real JieqiGame line — no fabricated FEN/history/pool combination.
/// </summary>
public class JieqiUnresolvedCombinationTests
{
    private const string Line =
        "i3i4N i6i5p a3a4B c6c5b e3e4P i5i4 g3g4P b7b0c a0b0A h7h0n c3c4P a6a5r a4c6 c9e7a i0h0C";
    private const string ExpectedFen =
        "xx1xkxxxx/9/4a4/2B1x1x2/r1b6/2P1P1P1p/9/1X5X1/9/1AXXKXXC1 b R2A1C1P2N1B1r1a1c1p4n1b1 0 8";

    private static JieqiGame Replayed()
    {
        var game = new JieqiGame();
        foreach (var token in Line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            Assert.True(game.TryMoveToken(token, out _), $"fixture token {token} must be legal");
        return game;
    }

    [Fact]
    public void FieldLineReplaysToTheReportedPosition()
    {
        var game = Replayed();
        Assert.Equal(ExpectedFen, game.CurrentFen());
        Assert.Equal(15, game.TotalPly);
        Assert.False(game.RedToMove);
        // The horse is still face-down on h9 and the pool still holds a black horse.
        Square.TryParseUci("h9", out var source);
        Assert.True(JieqiGame.IsDark(game.Board[source.Rank, source.File]));
        Assert.True(game.Pool[false, 'N'] > 0);
    }
}
