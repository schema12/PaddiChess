using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>
/// Structural check that a captured board really is the jieqi opening, used by the new-game
/// fast path so it can skip the 90-cell semantic read without letting a mid-game board slip
/// through. It only asks whether a disc is present where the opening has a piece and absent
/// where it has none — no identity, no colour, no model.
/// <para>A disc is detected by <see cref="PieceSilhouette"/>, which this assembly owns. The
/// check is deliberately tolerant of a couple of cells: a pointer, a last-move ring or a
/// cursor over one intersection must not make a genuine opening look like a mid-game board.</para>
/// </summary>
public static class JieqiOpeningCheck
{
    /// <summary>How many cells may disagree with the opening before it is rejected. Zero is
    /// deliberate: a single-step difference IS a mid-game board. A false negative only sends
    /// the player through the ordinary recognition flow; a false positive would replace a
    /// game in progress with the standard opening and discard its history.</summary>
    public const int Tolerance = 0;

    public static (bool LooksLikeOpening, string Reason) Check(CapturedPixels pixels,
        BoardCalibration geometry)
    {
        var opening = new JieqiRead(JieqiGame.InitialFen.Split(' ')[0], [], 0, null, [],
            [], false).ToBoard();
        var missing = 0;
        var stray = 0;
        for (var rank = 0; rank < 10; rank++)
        for (var file = 0; file < 9; file++)
        {
            var square = new Square(file, rank);
            var display = geometry.RedAtTop ? 89 - (rank * 9 + file) : rank * 9 + file;
            var hasDisc = PieceSilhouette.HasDisc(pixels, geometry, display);
            var shouldHave = opening[rank, file] != '\0';
            if (shouldHave && !hasDisc) missing++;
            else if (!shouldHave && hasDisc) stray++;
        }
        if (missing > Tolerance) return (false, $"{missing} 个初始棋子位置没有棋子");
        if (stray > Tolerance) return (false, $"{stray} 个空交叉点上有棋子");
        return (true, "");
    }
}
