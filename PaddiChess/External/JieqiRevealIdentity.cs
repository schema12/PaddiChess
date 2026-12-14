using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>Reads the glyph of one cell, so a test can supply a second opinion without a model.</summary>
public delegate Task<LocalGlyphOcr.Glyph> GlyphReader(CapturedPixels pixels, BoardCalibration geometry,
    int displayIndex, CancellationToken ct);

/// <summary>A glyph reader that also returns the OCR timings and work counters, so the
/// takeover loop can log per-stage cost instead of discarding them.</summary>
public delegate Task<GlyphRead> DetailedGlyphReader(CapturedPixels pixels, BoardCalibration geometry,
    int displayIndex, CancellationToken ct);

public sealed record GlyphRead(LocalGlyphOcr.Glyph Glyph, LocalGlyphOcr.ReadResult Stats,
    OcrTraceContext? Trace = null);

/// <summary>A glyph reader that fills a Deep trace context alongside the result.</summary>
public delegate Task<GlyphRead> TracedGlyphReader(CapturedPixels pixels, BoardCalibration geometry,
    int displayIndex, OcrTraceContext trace, CancellationToken ct);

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

    /// <summary>The shipped per-cell OCR, asked about a single cell. Keeps the full timing
    /// record that <see cref="LocalGlyphOcr.ReadCellsAsync"/> already produces.</summary>
    public static readonly DetailedGlyphReader OcrDetailed = async (pixels, geometry, displayIndex, ct) =>
    {
        var result = await LocalGlyphOcr.ReadCellsAsync(pixels, geometry, [displayIndex], ct).ConfigureAwait(false);
        return new GlyphRead(result.Glyphs[displayIndex], result);
    };

    /// <summary>Deep-diagnostic reader: identical recognition, but fills a raw per-variant trace.</summary>
    public static readonly TracedGlyphReader OcrTraced = async (pixels, geometry, displayIndex, trace, ct) =>
    {
        var result = await LocalGlyphOcr.ReadCellsTracedAsync(pixels, geometry, [displayIndex], trace, ct).ConfigureAwait(false);
        return new GlyphRead(result.Glyphs[displayIndex], result, trace);
    };

    /// <summary>The simple reader for callers that do not need timings.</summary>
    public static readonly GlyphReader Ocr = async (pixels, geometry, displayIndex, ct) =>
        (await OcrDetailed(pixels, geometry, displayIndex, ct).ConfigureAwait(false)).Glyph;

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
        if (!LocalGlyphOcr.IsReliable(glyph)) return null; // independent confirmation needs strong evidence
        var type = GlyphType(glyph);
        if (type == '\0') return null;
        var glyphSide = LocalGlyphOcr.GlyphSide(glyph);
        var side = glyphSide ?? red;
        if (pool[side, char.ToUpperInvariant(type)] <= 0 && char.ToUpperInvariant(type) != 'K') return null;
        var identity = side ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        // A confident, already-confirmed cell is not rewritten by the glyph.
        if (read.ClassProbabilities is not { } distribution)
            return read.Uncertain.Contains(destination) ? identity : null;
        var probabilities = distribution[destination.Rank * 9 + destination.File];
        var choice = Classes.IndexOf(identity);
        return choice >= 0 && probabilities.Count(p => p > probabilities[choice]) <= 1 ? identity : null;
    }

    /// <summary>The final confidence threshold applied to the FUSED score.</summary>
    public const double FusedAcceptance = JieqiBoardClassifierWeb16.MinimumConfidence;

    private const double Prior = 1.0 / 16.0;

    /// <summary>Fused score for one class, or 0 when the glyph is not a valid candidate.</summary>
    public static double FusedScore(LocalGlyphOcr.Glyph glyph, IReadOnlyList<double> modelProbabilities,
        Square destination, bool red) => Fuse(glyph, modelProbabilities, destination, red).Fused;

    /// <summary>
    /// Fuses one cell's whole-board distribution with one valid glyph into a single
    /// distribution over the 16 Web16 classes. Any format-valid glyph is soft evidence —
    /// its actual confidence is the weight, so a 77% 卒 participates and is never rejected
    /// by the 0.80 strong-evidence threshold. The two readers are combined in log-odds space
    /// against a uniform prior, renormalised; never a bare sum and never a claimed 99%.
    /// Only the class the glyph actually names is boosted. Returns the fused distribution,
    /// the fused final score, its rank and an evidence string, so callers judge the FUSED
    /// value — not the raw model score, not the raw OCR score, not a raw Top1/Top2 gate.
    /// </summary>
    public static (double[] Probabilities, double Fused, int Rank, string Evidence) Fuse(LocalGlyphOcr.Glyph glyph,
        IReadOnlyList<double> modelProbabilities, Square destination, bool red)
    {
        var fused = modelProbabilities.ToArray();
        if (!LocalGlyphOcr.IsValidGlyphCandidate(glyph) || fused.Length != Classes.Length)
            return (fused, 0, 0, "单字不是有效棋子候选，未参与融合");

        var type = GlyphType(glyph);
        if (type == '\0') return (fused, 0, 0, "单字不在棋子字表中，未参与融合");

        // Kings say their own side in the glyph. 兵/卒 also state their side outright;
        // other shared glyphs take the side argued by the caller's fused evidence.
        var glyphSide = LocalGlyphOcr.GlyphSide(glyph);
        var side = glyphSide ?? red;
        var identity = side ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        var idx = Classes.IndexOf(identity);
        if (idx < 0) return (fused, 0, 0, "单字类别不在整盘模型字表中，未参与融合");

        var modelRaw = fused[idx];
        var model = Math.Clamp(modelRaw, 1e-6, 1 - 1e-6);
        var ocr = Math.Clamp(glyph.Confidence, 1e-6, 1 - 1e-6);
        // log P(class|both) = logit(model) + logit(ocr) - logit(prior).
        var logOdds = Math.Log(model / (1 - model)) + Math.Log(ocr / (1 - ocr)) -
                      Math.Log(Prior / (1 - Prior));
        var boosted = 1 / (1 + Math.Exp(-logOdds));
        boosted = Math.Max(boosted, model); // the glyph may agree but never weaken the model

        var scale = (1 - boosted) / Math.Max(1e-12, 1 - model);
        for (var i = 0; i < fused.Length; i++)
            fused[i] = i == idx ? boosted : fused[i] * scale;

        var rank = 1 + fused.Count(p => p > fused[idx]);
        var evidence = $"融合 {glyph.Text} {glyph.Confidence:P0} + 整盘原始 {identity} {modelRaw:P0} " +
                       $"→ 融合后 {identity} {boosted:P0}（最终排名 {rank}，最终阈值 {JieqiBoardClassifierWeb16.MinimumConfidence:P0}，" +
                       $"字形阵营 {(glyphSide is null ? "未定" : glyphSide.Value ? "红" : "黑")}，未叠加其它类别）";
        return (fused, boosted, rank, evidence);
    }

    /// <summary>
    /// The identity when the FUSED evidence reaches the final confidence threshold. This is
    /// the only acceptance gate: the original model Top1/Top2 and the raw OCR percentage no
    /// longer block a candidate by themselves. The pooled identity must still be available.
    /// The returned read carries the fused distribution so the caller can re-run the full
    /// legal-board check on the completed position.
    /// </summary>
    public static char? FusedCandidate(LocalGlyphOcr.Glyph glyph, JieqiRead read, Square destination,
        bool red, JieqiIdentityPool pool, double threshold, out JieqiRead fusedRead, out string evidence)
    {
        var distribution = read.ClassProbabilities;
        if (distribution is null)
        {
            fusedRead = read; evidence = "整盘模型未保留类别分布，无法融合"; return null;
        }
        var probs = distribution[destination.Rank * 9 + destination.File];
        var fusion = Fuse(glyph, probs, destination, red);
        evidence = fusion.Evidence;
        fusedRead = read;
        var type = GlyphType(glyph);
        if (type == '\0' || fusion.Fused < threshold) return null; // judge the FUSED score
        var glyphSide = LocalGlyphOcr.GlyphSide(glyph);
        var side = glyphSide ?? red;
        var identity = side ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
        if (char.ToUpperInvariant(identity) != 'K' && pool[side, char.ToUpperInvariant(identity)] <= 0)
        {
            evidence += "；身份池无此棋子"; return null;
        }
        fusedRead = read with { ClassProbabilities = WithCell(read, destination, fusion.Probabilities) };
        return identity;
    }

    private static IReadOnlyList<double[]> WithCell(JieqiRead read, Square cell, double[] cellProbs)
    {
        var all = read.ClassProbabilities!.ToArray();
        all[cell.Rank * 9 + cell.File] = cellProbs;
        return all;
    }

    private static char GlyphType(LocalGlyphOcr.Glyph glyph)
    {
        if (!LocalGlyphOcr.IsValidGlyphCandidate(glyph)) return '\0';
        return glyph.Text[0] switch
        {
            '車' or '车' or '俥' => 'R', '馬' or '马' or '傌' => 'N', '相' or '象' => 'B',
            '仕' or '士' => 'A', '炮' or '砲' => 'C', '兵' or '卒' => 'P',
            '帥' or '帅' => 'K', '將' or '将' => 'k', _ => '\0'
        };
    }

    /// <summary>The piece TYPE a glyph names, colour-free ('A' for both 士 and 仕).
    /// <para>Colour is a separate question answered by <see cref="JieqiSideReader"/>; a glyph
    /// is never allowed to answer it. 士 and 仕 are the same type for the same reason
    /// 車/车 are: the character names a kind of piece, and the ink names its owner.</para>
    /// </summary>
    public static char? GlyphTypeOf(LocalGlyphOcr.Glyph glyph)
    {
        var type = GlyphType(glyph);
        return type == '\0' ? null : char.ToUpperInvariant(type);
    }

    /// <summary>
    /// Fuses a glyph into ONE type's probability, where <paramref name="mergedProbabilities"/>
    /// already holds P(type) = P(red type) + P(black type) on both colour classes.
    /// <para>
    /// This replaces asking "is it a red advisor or a black advisor" as if that were a colour
    /// question. It is not: the two numbers are the same type seen through two colour classes,
    /// and adding them is the only honest reading. The colour comes from the side reader.
    /// </para>
    /// </summary>
    public static (double Fused, string Evidence) FuseType(LocalGlyphOcr.Glyph glyph,
        IReadOnlyList<double> mergedProbabilities, char type)
    {
        if (!LocalGlyphOcr.IsValidGlyphCandidate(glyph) || mergedProbabilities.Count != Classes.Length)
            return (0, "单字不是有效棋子候选，未参与融合");
        var upper = Classes.IndexOf(char.ToUpperInvariant(type));
        if (upper < 0) return (0, $"棋种 {type} 不在整盘模型字表中，未参与融合");

        var modelRaw = mergedProbabilities[upper];
        var model = Math.Clamp(modelRaw, 1e-6, 1 - 1e-6);
        var ocr = Math.Clamp(glyph.Confidence, 1e-6, 1 - 1e-6);
        var logOdds = Math.Log(model / (1 - model)) + Math.Log(ocr / (1 - ocr)) -
                      Math.Log(Prior / (1 - Prior));
        var boosted = 1 / (1 + Math.Exp(-logOdds));
        boosted = Math.Max(boosted, model); // the glyph may agree but never weaken the model
        var evidence = $"融合 {glyph.Text} {glyph.Confidence:P0} + 棋种 {type} {modelRaw:P0}" +
            $"（红黑两类已合并）→ {type} {boosted:P0}（最终阈值 {JieqiBoardClassifierWeb16.MinimumConfidence:P0}）";
        return (boosted, evidence);
    }

    /// <summary>The concrete identity a glyph names for a given side.</summary>
    public static char? IdentityOf(LocalGlyphOcr.Glyph glyph, bool red)
    {
        var type = GlyphType(glyph);
        if (type == '\0') return null;
        return red ? char.ToUpperInvariant(type) : char.ToLowerInvariant(type);
    }

    private static char? Usable(char piece, bool red, JieqiIdentityPool pool) =>
        piece == '\0' || JieqiGame.IsDark(piece) || JieqiGame.IsRed(piece) != red ||
        pool[red, char.ToUpperInvariant(piece)] <= 0 ? null : piece;
}
