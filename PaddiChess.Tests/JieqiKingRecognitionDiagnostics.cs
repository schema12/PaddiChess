using System.Text.Json;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Diagnoses the reported "K/k never recognised" failure with raw evidence. Runs the
/// DEPLOYED Web16 ONNX on the real annotated screenshots and, for the two king cells
/// declared by the fixture FEN, prints the model's Top-5 classes, the decoded class,
/// and the final board cell after <see cref="JieqiBoardClassifier.MapWeb16"/>.
/// This separates "model wrong" from "mapping/preprocess wrong" instead of guessing.
/// </summary>
public class JieqiKingRecognitionDiagnostics
{
    private sealed record Case(string Id, string Path, int[] Grid, string Fen);

    private static IEnumerable<Case> Cases()
    {
        var casesPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "jieqi-recognition-cases.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(casesPath));
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var g = c.GetProperty("grid");
            yield return new Case(c.GetProperty("id").GetString()!, c.GetProperty("path").GetString()!,
                [g[0].GetInt32(), g[1].GetInt32(), g[2].GetInt32(), g[3].GetInt32()],
                c.GetProperty("fen").GetString()!);
        }
    }

    /// <summary>Finds the two king squares directly from a loose board field string.</summary>
    private static (Square Red, Square Black) KingSquares(string boardField)
    {
        var ranks = boardField.Split('/');
        Square? red = null, black = null;
        for (var rank = 0; rank < ranks.Length; rank++)
        {
            var file = 0;
            foreach (var c in ranks[rank])
            {
                if (c is >= '1' and <= '9') { file += c - '0'; continue; }
                if (c == 'K') red = new Square(file, rank);
                if (c == 'k') black = new Square(file, rank);
                file++;
            }
        }
        if (red is null || black is null)
            throw new InvalidOperationException($"No K/k in fixture board '{boardField}'.");
        return (red.Value, black.Value);
    }

    [WindowsRuntimeFact]
    public void DeployedModel_KingDiagnostics_OnRealFrames()
    {
        var lines = new List<string>();
        foreach (var c in Cases())
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, c.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fixture)) continue;
            var pixels = CapturedPixels.DecodePng(File.ReadAllBytes(fixture));
            var geometry = new BoardCalibration(c.Grid[0], c.Grid[1], c.Grid[2], c.Grid[3], RedAtTop: false);
            var prediction = JieqiBoardClassifierWeb16.ReadAsync(pixels, geometry, false, CancellationToken.None)
                .GetAwaiter().GetResult();
            var read = JieqiBoardClassifier.MapWeb16(prediction);
            var finalBoard = read.ToBoard();
            // The fixture's "fen" is a loose annotation (darks may sit off start
            // squares), so parse the two king squares straight from the board field.
            var (redKing, blackKing) = KingSquares(c.Fen);
            lines.Add($"=== {c.Id} problem={read.Problem ?? "none"} ===");
            foreach (var (label, square) in new[] { ("red K", redKing), ("black k", blackKing) })
            {
                var top = string.Join(", ", prediction.TopFor(square, 5)
                    .Select(p => $"{p.Class}={p.Probability:F3}"));
                lines.Add($"  {label} square={square.Uci}: rawTop1={prediction.Pieces[square.Rank * 9 + square.File]} " +
                    $"conf={prediction.Confidence[square.Rank * 9 + square.File]:F3} top5=[{top}] " +
                    $"final={finalBoard[square.Rank, square.File]}");
            }
        }
        var report = string.Join(Environment.NewLine, lines);
        var outPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui/web16-king-diagnostics.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, report);
        Assert.True(lines.Count > 0, "No king diagnostics were produced (fixture mismatch?).");
    }
}
