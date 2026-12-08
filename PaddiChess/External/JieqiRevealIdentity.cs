using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>Reads the glyph of one cell, so a test can supply a second opinion without a model.</summary>
public delegate Task<LocalGlyphOcr.Glyph> GlyphReader(CapturedPixels pixels, BoardCalibration geometry,
    int displayIndex, CancellationToken ct);

/// <summary>
/// What stands on a cell the whole-board model could not decide, taken from the screen and
/// never guessed. The Web16 read decides wherever it is confident. Where it is not — on the
/// live web skin that is the arrived piece while the game keeps it ringed — the original
/// client's per-cell glyph OCR (<see cref="LocalGlyphOcr"/>) is asked about that one cell,
/// and is believed only when the whole-board model had that same piece as its first or
/// second choice. Two independent readers have to agree; anything else is left unresolved.
/// A name is still only a candidate: the caller uses it solely when the board it completes
/// is exactly one legal line of the recorded game.
/// </summary>
public static class JieqiRevealIdentity
{
    private const string Classes = JieqiBoardClassifierWeb16.Classes;

    /// <summary>The shipped per-cell OCR, asked about a single cell.</summary>
    public static readonly GlyphReader Ocr = async (pixels, geometry, displayIndex, ct) =>
        (await LocalGlyphOcr.ReadCellsAsync(pixels, geometry, [displayIndex], ct).ConfigureAwait(false)).Glyphs[displayIndex];

    /// <summary>A reader that never recognizes anything.</summary>
    public static readonly GlyphReader None = (_, _, _, _) => Task.FromResult(new LocalGlyphOcr.Glyph("", 0));

    /// <summary>The index the frame readers use for a square: rows counted from the top of the image.</summary>
    public static int DisplayIndex(Square square, BoardCalibration geometry) =>
        geometry.RedAtTop ? 89 - (square.Rank * 9 + square.File) : square.Rank * 9 + square.File;

    /// <summary>
    /// The identity when the whole-board read is confident at <paramref name="destination"/>
    /// and names a piece the mover's pool can still supply; otherwise null.
    /// </summary>
    public static char? FromConfidentRead(JieqiRead read, Square destination, bool red, JieqiIdentityPool pool)
    {
        if (read.Uncertain.Contains(destination)) return null;
        return Usable(read.ToBoard()[destination.Rank, destination.File], red, pool);
    }

    /// <summary>
    /// The identity when an independent glyph read names the whole-board model's first or
    /// second choice for that cell; otherwise null. A face-down piece can only turn up as
    /// something its pool still holds. A king is never uncovered, so no pool has to supply
    /// it: its glyphs only ever matter for a moved king whose arrival the model could not read.
    /// </summary>
    public static char? FromGlyph(LocalGlyphOcr.Glyph glyph, JieqiRead read, Square destination,
        bool red, JieqiIdentityPool pool)
    {
        if (!LocalGlyphOcr.IsReliable(glyph)) return null;
        var type = glyph.Text[0] switch
        {
            '車' or '车' or '俥' => 'R', '馬' or '马' or '傌' => 'N', '相' or '象' => 'B',
            '仕' or '士' => 'A', '炮' or '砲' => 'C', '兵' or '卒' => 'P',
            '帥' or '帅' => 'K', '將' or '将' => 'k', _ => '\0'
        };
        // The kings' glyphs already say which side they are on.
        if (type is 'K' or 'k') red = type == 'K';
        if (type == '\0' || char.ToUpperInvariant(type) != 'K' && pool[red, char.ToUpperInvariant(type)] <= 0)
            return null;
        var identity = red ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        if (read.ClassProbabilities is not { } distribution)
            // Nothing to cross-check against: only a cell the whole-board model itself
            // left undecided may be settled by the glyph alone.
            return read.Uncertain.Contains(destination) ? identity : null;
        var probabilities = distribution[destination.Rank * 9 + destination.File];
        var choice = Classes.IndexOf(identity);
        return choice >= 0 && probabilities.Count(p => p > probabilities[choice]) <= 1 ? identity : null;
    }

    private const double Prior = 1.0 / 16.0;

    /// <summary>
    /// Fuses one cell's whole-board distribution with one reliable glyph into a single
    /// distribution over the 16 Web16 classes. The two readers are treated as independent
    /// witnesses for the same class, combined in log-odds space against a uniform prior;
    /// the result is renormalised, so it is never a bare sum of two percentages and never
    /// claims a certainty the inputs did not support. Only the class the glyph actually
    /// names is boosted — every other class keeps its relative share — so two different
    /// pieces' evidence is never merged. The glyph's text decides the piece type, while
    /// the side (upper/lower case) is passed in separately and is never guessed here.
    /// </summary>
    public static (double[] Probabilities, string Evidence) Fuse(LocalGlyphOcr.Glyph glyph,
        IReadOnlyList<double> modelProbabilities, Square destination, bool red)
    {
        var fused = modelProbabilities.ToArray();
        if (!LocalGlyphOcr.IsReliable(glyph) || fused.Length != Classes.Length)
            return (fused, "单字识别不可靠，未参与融合");

        var type = glyph.Text[0] switch
        {
            '車' or '车' or '俥' => 'R', '馬' or '马' or '傌' => 'N', '相' or '象' => 'B',
            '仕' or '士' => 'A', '炮' or '砲' => 'C', '兵' or '卒' => 'P',
            '帥' or '帅' => 'K', '將' or '将' => 'k', _ => '\0'
        };
        if (type == '\0') return (fused, "单字不在棋子字表中，未参与融合");

        // Kings say their own side in the glyph; other pieces take the side handed in.
        var side = type is 'K' or 'k' ? type == 'K' : red;
        var identity = side ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        var idx = Classes.IndexOf(identity);
        if (idx < 0) return (fused, "单字类别不在整盘模型字表中，未参与融合");

        var model = Math.Clamp(fused[idx], 1e-6, 1 - 1e-6);
        var ocr = Math.Clamp(glyph.Confidence, 1e-6, 1 - 1e-6);
        // log P(class|both) = logit(model) + logit(ocr) - logit(prior).
        var logOdds = Math.Log(model / (1 - model)) + Math.Log(ocr / (1 - ocr)) -
                      Math.Log(Prior / (1 - Prior));
        var boosted = 1 / (1 + Math.Exp(-logOdds));
        // Keep the class's original model probability as the floor: the glyph may agree
        // but must never make the model's own estimate weaker.
        boosted = Math.Max(boosted, model);

        // Scale every OTHER class by the same factor so the distribution still sums to 1
        // and no other class gains relative ground.
        var scale = (1 - boosted) / Math.Max(1e-12, 1 - model);
        for (var i = 0; i < fused.Length; i++)
            fused[i] = i == idx ? boosted : fused[i] * scale;

        var rank = 1 + fused.Count(p => p > fused[idx]);
        var evidence = $"融合 {glyph.Text} {glyph.Confidence:P0} + 整盘 {identity} {model:P0} " +
                       $"→ {identity} {boosted:P0}（排名 {rank}，未叠加其它类别）";
        return (fused, evidence);
    }

    private static char? Usable(char piece, bool red, JieqiIdentityPool pool) =>
        piece == '\0' || JieqiGame.IsDark(piece) || JieqiGame.IsRed(piece) != red ||
        pool[red, char.ToUpperInvariant(piece)] <= 0 ? null : piece;
}
