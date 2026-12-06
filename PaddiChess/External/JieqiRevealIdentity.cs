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

    private static char? Usable(char piece, bool red, JieqiIdentityPool pool) =>
        piece == '\0' || JieqiGame.IsDark(piece) || JieqiGame.IsRed(piece) != red ||
        pool[red, char.ToUpperInvariant(piece)] <= 0 ? null : piece;
}
