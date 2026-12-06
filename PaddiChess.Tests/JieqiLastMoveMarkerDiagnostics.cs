using System.Diagnostics;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Field-frame diagnostic, opt-in through <c>PADDI_JIEQI_FIELD_FRAMES</c> (a directory of
/// board screenshots). It runs the recognisers exactly as the takeover loop does (same
/// locator, same geometry, same preprocessing) and records, for the cells the Web16 model
/// is not sure about, the independent second opinions the original client already ships:
/// the per-cell glyph OCR (<see cref="LocalGlyphOcr"/>) and the whole-board ordinary
/// classifier (<see cref="LocalBoardClassifier"/>). It answers from real pixels whether a
/// settled board's arrived piece — which the target game keeps ringed until the next
/// move — can be identified without guessing.
/// File names may carry the move in standard notation, e.g. "settled_2302_h8xh1_knight.png".
/// </summary>
public class JieqiLastMoveMarkerDiagnostics
{
    /// <summary>Standard square ("h1" = red's back rank) to the app's 0..89 display index
    /// with red at the bottom (row 0 is the FEN's first row).</summary>
    private static int StandardIndex(string square) => (10 - (square[1] - '0')) * 9 + (square[0] - 'a');

    [WindowsRuntimeFact]
    public void DeployedModel_OnFieldFramesWithLastMoveMarkers()
    {
        var directory = Environment.GetEnvironmentVariable("PADDI_JIEQI_FIELD_FRAMES");
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        var lines = new List<string>();
        foreach (var path in Directory.GetFiles(directory, "*.png").Order(StringComparer.Ordinal))
        {
            var png = File.ReadAllBytes(path);
            var pixels = CapturedPixels.DecodePng(png);
            var geometry = BoardLocator.Locate(png);
            var name = Path.GetFileName(path);
            lines.Add($"=== {name} {pixels.Width}x{pixels.Height} " +
                $"geometry={(geometry is null ? "NOT FOUND" : $"{geometry.Left:F1},{geometry.Top:F1},{geometry.Right:F1},{geometry.Bottom:F1}")} ===");
            if (geometry is null) continue;
            var clock = Stopwatch.StartNew();
            var prediction = JieqiBoardClassifierWeb16.ReadAsync(pixels, geometry, false, CancellationToken.None)
                .GetAwaiter().GetResult();
            var web16Ms = clock.ElapsedMilliseconds;
            var read = JieqiBoardClassifier.MapWeb16(prediction);
            lines.Add($"fen={read.BoardFen} uncertain={read.Uncertain.Count} problem={read.Problem ?? "none"} web16={web16Ms} ms");

            var move = System.Text.RegularExpressions.Regex.Match(name, "_([a-i][1-9])x([a-i][1-9])_");
            var watched = new HashSet<int>(read.Uncertain.Select(s => s.Rank * 9 + s.File));
            if (move.Success) { watched.Add(StandardIndex(move.Groups[1].Value)); watched.Add(StandardIndex(move.Groups[2].Value)); }

            clock.Restart();
            var ocr = LocalGlyphOcr.ReadCellsAsync(pixels, geometry, watched, CancellationToken.None)
                .GetAwaiter().GetResult();
            var ocrMs = clock.ElapsedMilliseconds;
            var origin = move.Success ? StandardIndex(move.Groups[1].Value) : -1;
            var destination = move.Success ? StandardIndex(move.Groups[2].Value) : -1;
            foreach (var i in watched.Order())
            {
                var square = new Square(i % 9, i / 9);
                var top = string.Join(", ", prediction.TopFor(square, 3).Select(p => $"{p.Class}={p.Probability:F3}"));
                var glyph = ocr.Glyphs[i];
                var role = i == origin ? "origin" : i == destination ? "destination" : "uncertain";
                lines.Add($"  [{role}] {square.Uci}: web16 top3=[{top}] low={read.Uncertain.Contains(square)}" +
                    $" | ocr='{glyph.Text}' conf={glyph.Confidence:F3} reliable={LocalGlyphOcr.IsReliable(glyph)} | ocrCells={ocr.InferenceCells} {ocrMs} ms");
            }
            // How does the per-cell OCR behave on every revealed glyph of this skin?
            clock.Restart();
            var all = LocalGlyphOcr.ReadCellsAsync(pixels, geometry, Enumerable.Range(0, 90).ToArray(), CancellationToken.None)
                .GetAwaiter().GetResult();
            var allMs = clock.ElapsedMilliseconds;
            var reliable = Enumerable.Range(0, 90).Where(i => LocalGlyphOcr.IsReliable(all.Glyphs[i])).ToArray();
            lines.Add($"  full-board ocr: {allMs} ms, reliable glyphs: " + string.Join(" ",
                reliable.Select(i => $"{new Square(i % 9, i / 9).Uci}='{all.Glyphs[i].Text}'{all.Glyphs[i].Confidence:F2}")));
            var disagreements = reliable.Where(i => char.ToUpperInvariant(prediction.Pieces[i]) != all.Glyphs[i].Text[0] &&
                "車马俥傌象相士仕將将帥帅炮砲兵卒車".Contains(all.Glyphs[i].Text[0]) &&
                TypeOf(all.Glyphs[i].Text[0]) != char.ToUpperInvariant(prediction.Pieces[i])).ToArray();
            lines.Add($"  reliable OCR glyphs whose type differs from web16 top-1: {disagreements.Length}" +
                string.Join(" ", disagreements.Select(i => $"{new Square(i % 9, i / 9).Uci}:ocr={all.Glyphs[i].Text}/web16={prediction.Pieces[i]}")));
            lines.Add($"  (lowest other web16 confidence " +
                $"{Enumerable.Range(0, 90).Where(i => !watched.Contains(i)).Min(i => prediction.Confidence[i]):F3})");
        }
        var report = string.Join(Environment.NewLine, lines);
        var outPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui/web16-last-move-markers.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, report);
        Assert.NotEmpty(lines);
    }

    private static char TypeOf(char glyph) => glyph switch
    {
        '車' or '车' or '俥' => 'R', '馬' or '马' or '傌' => 'N', '相' or '象' => 'B',
        '士' or '仕' => 'A', '將' or '将' or '帥' or '帅' => 'K', '炮' or '砲' => 'C', _ => 'P'
    };
}
