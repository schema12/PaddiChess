using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>
/// The side of a piece, decided ONLY by the ink colour on the screen.
/// <para>
/// This is deliberately a separate question from "what kind of piece is it". The 20261214
/// 10:27 run fused the two: the whole-board model's 16 classes carry both colour and type,
/// so "black advisor 100% / red advisor 86%" was compared as if it were a SIDE decision and
/// the higher number won. That number is a type score on a colour class, not colour
/// evidence, and it produced a red advisor on a cell whose ink is unmistakably black.
/// </para>
/// </summary>
public enum PieceSide { Unknown, Red, Black }

/// <summary>What the screen says about one cell's colour, and how strongly.</summary>
public sealed record SideEvidence(PieceSide Side, double Confidence, string Evidence)
{
    public bool Known => Side != PieceSide.Unknown;
    public static SideEvidence UnknownOf(string reason) => new(PieceSide.Unknown, 0, reason);
    public string Describe => Side switch
    {
        PieceSide.Red => $"红方（{Confidence:P0}；{Evidence}）",
        PieceSide.Black => $"黑方（{Confidence:P0}；{Evidence}）",
        _ => $"未定（{Evidence}）"
    };
}

/// <summary>
/// Reads colour, and only colour, from a cell's pixels.
/// <para>
/// Two independent measurements are combined, both already used by the ordinary board
/// reader and both validated against the 20261214 field screenshots (20 face-up pieces,
/// 1 disagreement — and that one is a genuine history-vs-screen conflict, not a read error):
/// </para>
/// <list type="number">
/// <item><b>Ink polarity</b>: red ink has a clearly higher red channel than green and blue,
/// while black ink is dark and neutral. This is the primary signal because it is what a
/// player actually sees.</item>
/// <item><b>Palette distance</b>: the cell's modal colours compared with palettes learned
/// from pieces whose colour is already known. Used only to break a tie in the first
/// measurement, never on its own.</item>
/// </list>
/// <para>
/// Nothing here looks at a glyph, a piece type, a model probability, the board half, the
/// destination square, the identity pool, or the move history. A cell that cannot be
/// measured returns <see cref="PieceSide.Unknown"/>; guessing is what this type exists to
/// prevent.
/// </para>
/// </summary>
public static class JieqiSideReader
{
    /// <summary>Minimum ink pixels for a verdict. Below this the cell is a bare grid
    /// intersection or an empty square, and colour has nothing to say.</summary>
    public const int MinimumInkPixels = 10;

    /// <summary>How much one side must lead the other before the cell counts as decided.
    /// A near tie is Unknown, not a coin flip.</summary>
    public const double DecisiveRatio = 1.6;

    /// <summary>Reads one cell's colour from its 24x24 RGB patch (the same patch the
    /// whole-board model is fed, so both readers describe the same pixels).</summary>
    public static SideEvidence Read(float[] patch)
    {
        if (patch is null || patch.Length < 24 * 24 * 3)
            return SideEvidence.UnknownOf("像素样本不足，无法读取颜色");

        var (redVotes, darkVotes) = InkVotes(patch);
        var total = redVotes + darkVotes;
        if (total < MinimumInkPixels)
            return SideEvidence.UnknownOf($"墨色像素仅 {total} 个，不足 {MinimumInkPixels}，该格可能是空位或只有网格线");

        var confidence = Math.Max(redVotes, darkVotes) / (double)total;
        if (redVotes > darkVotes * DecisiveRatio)
            return new(PieceSide.Red, confidence, $"红墨 {redVotes} / 黑墨 {darkVotes} 像素");
        if (darkVotes > redVotes * DecisiveRatio)
            return new(PieceSide.Black, confidence, $"黑墨 {darkVotes} / 红墨 {redVotes} 像素");
        return SideEvidence.UnknownOf($"红墨 {redVotes} / 黑墨 {darkVotes} 像素，两方接近，不判定阵营");
    }

    /// <summary>
    /// Reads colour with a learned palette as a tie-breaker. The palette is sampled from cells
    /// whose colour the CONFIRMED position already knows (<paramref name="knownSides"/>), so
    /// the reference is colour evidence only and says nothing about the cell being asked
    /// about. A palette whose two anchor sets cannot be told apart on this skin is refused and
    /// the ink verdict stands alone.
    /// </summary>
    /// <param name="patch">The cell being asked about.</param>
    /// <param name="cells">Every cell's patch, same indexing the model uses.</param>
    /// <param name="knownSides">Per cell: red/black when the confirmed position knows the
    /// colour of a face-up piece there, null otherwise.</param>
    public static SideEvidence Read(float[] patch, IReadOnlyList<float[]> cells,
        IReadOnlyList<bool?> knownSides)
    {
        var ink = Read(patch);
        if (ink.Known) return ink;

        var red = new List<PiecePalette.Colour[]>();
        var black = new List<PiecePalette.Colour[]>();
        for (var i = 0; i < cells.Count && i < knownSides.Count; i++)
        {
            if (knownSides[i] is not { } isRed) continue;
            var tone = PiecePalette.FromPatch(cells[i]);
            if (tone.Length == 0) continue;
            (isRed ? red : black).Add(tone);
        }
        if (red.Count == 0 || black.Count == 0) return ink;
        var separation = red.Min(r => black.Min(b => PiecePalette.Distance(r, b)));
        if (separation <= .035)
            return ink with { Evidence = ink.Evidence + "；参考色板无法区分双方，未用于判定" };

        var cellTone = PiecePalette.FromPatch(patch);
        if (cellTone.Length == 0) return ink;
        var redDistance = red.Min(a => PiecePalette.Distance(a, cellTone));
        var blackDistance = black.Min(a => PiecePalette.Distance(a, cellTone));
        var margin = Math.Abs(redDistance - blackDistance);
        if (margin <= .025)
            return ink with
            {
                Evidence = ink.Evidence + $"；与双方参考色距离相近（差 {margin:F3}），不判定阵营"
            };

        var side = redDistance < blackDistance ? PieceSide.Red : PieceSide.Black;
        return new(side, Math.Min(.95, .5 + margin * 2),
            ink.Evidence + $"；参考色距离 红 {redDistance:F3} / 黑 {blackDistance:F3}");
    }

    /// <summary>Ink pixels of each polarity inside the piece disc. The disc radius matches
    /// the model's own receptive field so both readers look at the same material.
    /// <para>
    /// Red ink must be BOTH warm and genuinely saturated. Warmth alone is not enough: the
    /// board and the disc are warm wood too (a bright tan with the red channel slightly
    /// ahead), so a warmth-only test counts bare board as red ink and an empty square reads
    /// as a red piece. Requiring a dark, strongly saturated red separates ink from material.
    /// </para>
    /// </summary>
    private static (int Red, int Dark) InkVotes(float[] patch)
    {
        int red = 0, dark = 0;
        for (var y = 4; y < 20; y++)
        for (var x = 4; x < 20; x++)
        {
            if ((x - 11.5) * (x - 11.5) + (y - 11.5) * (y - 11.5) > 49) continue;
            var p = (y * 24 + x) * 3;
            double r = patch[p], g = patch[p + 1], b = patch[p + 2];
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var saturation = max - min;
            // Red ink: warm, clearly saturated, and darker than the wood it sits on.
            if (r - g > .18 && r - b > .18 && saturation > .30 && max < .85) { red++; continue; }
            // Black ink: dark and nearly neutral. Board wood is bright, so it never counts.
            if (max < .58 && saturation < .16) dark++;
        }
        return (red, dark);
    }

    /// <summary>The piece letter for a side and a type, or '\0' when either is unknown.</summary>
    public static char Compose(PieceSide side, char type)
    {
        if (type == '\0' || side == PieceSide.Unknown) return '\0';
        return side == PieceSide.Red ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
    }
}
