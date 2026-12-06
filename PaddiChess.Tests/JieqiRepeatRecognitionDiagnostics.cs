using System.Text.Json;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Reproduces the user's report that connecting twice to the SAME image gives a good
/// board the first time and an all-dark, low-confidence board the second time. If the
/// recognizer is deterministic, the same bytes + same geometry must give the same
/// board on every call; a difference proves hidden state, not a changed source image.
/// </summary>
public class JieqiRepeatRecognitionDiagnostics
{
    [WindowsRuntimeFact]
    public void SameImageRecognizedTwice_IsIdentical()
    {
        var casesPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "jieqi-recognition-cases.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(casesPath));
        var c = doc.RootElement.EnumerateArray().First();
        var g = c.GetProperty("grid");
        var geometry = new BoardCalibration(g[0].GetInt32(), g[1].GetInt32(), g[2].GetInt32(), g[3].GetInt32(), false);
        var fixture = Path.Combine(AppContext.BaseDirectory,
            c.GetProperty("path").GetString()!.Replace('/', Path.DirectorySeparatorChar));
        var pixels = CapturedPixels.DecodePng(File.ReadAllBytes(fixture));

        var lines = new List<string>();
        for (var run = 1; run <= 3; run++)
        {
            var read = JieqiBoardClassifier.ReadWeb16Async(pixels, geometry, detectOrientation: false, CancellationToken.None)
                .GetAwaiter().GetResult();
            lines.Add($"run{run}: fen={read.BoardFen} uncertain={read.Uncertain.Count} error={read.Error:F3} redAtTop={read.RedAtTop}");
        }
        var report = string.Join(Environment.NewLine, lines);
        var outPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui/web16-repeat-diagnostics.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, report);
        Assert.Equal(3, lines.Count);
        // With fixed bytes and geometry the three results must be byte-for-byte equal.
        // Compare only the recognition result, not the "runN" label.
        static string Result(string line) => line[(line.IndexOf(':') + 1)..].Trim();
        Assert.Equal(Result(lines[0]), Result(lines[1]));
        Assert.Equal(Result(lines[0]), Result(lines[2]));
    }
}
