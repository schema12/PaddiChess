using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.Services;
using Xunit;

namespace PaddiXiangqi.Tests;

public class JieqiEngineTests
{
    private static string? BundledBinaryPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Engine", "AB-JChess", "abjchess-windows-x86-64.exe");
        return File.Exists(path) ? path : null;
    }

    [WindowsRuntimeFact]
    public async Task BundledJieqiEngine_SearchesLegalDarkMovesFromStart()
    {
        var binary = BundledBinaryPath();
        Assert.True(binary is not null, "随包 AB-JChess 引擎缺失（仅 Windows x64 打包包含）");
        await using var engine = new JieqiEngineClient { OverridePath = binary };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var identity = await engine.ProbeAsync(timeout.Token);
        Assert.Contains("JChess", identity.Name, StringComparison.OrdinalIgnoreCase);

        var result = await engine.SearchAsync(JieqiGame.InitialFen, "",
            new EngineSettings(20, 1, 16, 1, 1) { MoveTimeOverrideMs = 400, UseDepthLimit = false }, null, timeout.Token);
        var best = result.BestMove;
        Assert.False(string.IsNullOrEmpty(best) || best == "0000");
        Assert.Equal(4, best.Length);
        var game = new JieqiGame();
        Assert.True(Square.TryParseUci(best[..2], out var from), best);
        Assert.True(Square.TryParseUci(best[2..], out var to), best);
        Assert.True(game.IsMoveReachable(from, to), $"引擎着法 {best} 不是合法揭棋着法");
    }

    [WindowsRuntimeFact]
    public async Task BundledJieqiEngine_AcceptsMidGameFenWithIdentityReplay()
    {
        var binary = BundledBinaryPath();
        Assert.True(binary is not null, "随包 AB-JChess 引擎缺失（仅 Windows x64 打包包含）");
        await using var engine = new JieqiEngineClient { OverridePath = binary };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var mid = new JieqiGame();
        mid.LoadFen("2xakxxxx/4r4/1x5c1/x1x1x1x1p/9/2P6/X3X1X1X/1C5X1/9/XXXXKXXXX w R2A2C1P4N2B2r1a1c1p4n2b2 0 4");
        Assert.True(mid.TryMoveToken("h2h6C", out _)); // dark cannon reveal in pool
        var result = await engine.SearchAsync(mid.StartFen, mid.UciMoveList,
            new EngineSettings(20, 1, 16, 1, 1) { MoveTimeOverrideMs = 400, UseDepthLimit = false }, null, timeout.Token);
        var best = result.BestMove;
        Assert.False(string.IsNullOrEmpty(best) || best == "0000");
        Assert.True(Square.TryParseUci(best[..2], out var from), best);
        Assert.True(Square.TryParseUci(best[2..], out var to), best);
        Assert.True(mid.IsMoveReachable(from, to), $"引擎着法 {best} 与回放后的局面不符");
    }
}

public class JieqiSampleStoreTests
{
    [Fact]
    public async Task SaveAsync_WritesJsonAndPngAndPrunesOldest()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-samples-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new JieqiSampleStore(root, maximum: 3);
            for (var i = 0; i < 5; i++)
                await store.SaveAsync(new JieqiSample([1, 2, 3], "4k4/9/9/9/9/9/9/9/9/4K4", "4k4/9/9/9/9/9/9/9/9/4K4",
                    2, 1, 0.42, "sha", "红吃 R1 未知1", DateTime.Now.AddSeconds(i)));
            var dirs = Directory.GetDirectories(root).Order().ToArray();
            Assert.Equal(3, dirs.Length);
            var json = Path.Combine(dirs.Last(), "sample.json");
            Assert.True(File.Exists(json));
            Assert.True(File.Exists(Path.Combine(dirs.Last(), "board.png")));
            Assert.Contains("\"FinalFen\"", await File.ReadAllTextAsync(json));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
