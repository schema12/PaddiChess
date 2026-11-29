using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using Xunit;

namespace PaddiXiangqi.Tests;

/// <summary>
/// End-to-end smoke test of the jieqi recognition path on the twelve real Tiantian
/// phone screenshots with per-cell truth labels. Accuracy on this platform is measured
/// and documented in docs/jieqi-takeover.md (~49% revealed, ~10% dark routing) — the
/// shipped model has no trained face-down class, so these fixtures assert pipeline
/// mechanics only: every image must run through the model, the routing and the mapping
/// without errors and produce a well-formed 90-cell jieqi board.
/// </summary>
public class JieqiFixtureRecognitionTests
{
    public static System.Collections.Generic.IEnumerable<object[]> Cases()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "jieqi-recognition-cases.json");
        var json = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(File.ReadAllText(path));
        foreach (var caseElement in json.EnumerateArray())
        {
            var grid = caseElement.GetProperty("grid");
            yield return new object[]
            {
                caseElement.GetProperty("id").GetString()!,
                caseElement.GetProperty("path").GetString()!,
                new[] { grid[0].GetInt32(), grid[1].GetInt32(), grid[2].GetInt32(), grid[3].GetInt32() }
            };
        }
    }

    [WindowsRuntimeTheory]
    [MemberData(nameof(Cases))]
    public void JieqiPipeline_RunsOnRealScreenshots(string id, string path, int[] grid)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, path.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fixture), $"{id}: fixture missing: {path}");
        var pixels = CapturedPixels.DecodePng(File.ReadAllBytes(fixture));
        var geometry = new BoardCalibration(grid[0], grid[1], grid[2], grid[3], RedAtTop: false);
        var read = JieqiBoardClassifier.ReadAsync(pixels, geometry, detectOrientation: false, CancellationToken.None)
            .GetAwaiter().GetResult();
        // Pure mechanics: the board field must describe exactly 90 cells in 10 ranks.
        var ranks = read.BoardFen.Split('/');
        Assert.Equal(10, ranks.Length);
        foreach (var rank in ranks)
        {
            var cells = 0;
            foreach (var c in rank) cells += c is >= '1' and <= '9' ? c - '0' : 1;
            Assert.Equal(9, cells);
        }
    }
}
