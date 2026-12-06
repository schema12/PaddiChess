using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>Batch 4: jieqi events must be recoverable with their identity pool FEN.</summary>
public class JieqiHistoryStoreTests
{
    [Fact]
    public async Task AppendedEventsRoundTripWithFenAndPool()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var store = new JieqiHistoryStore(root);
            const string fen = "3k5/9/9/x7x/9/9/X7X/9/9/4K4 b R2r2 0 1";
            await store.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "observed", "暗子揭示", 1, fen, "a6a5r"));
            await store.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "input", "发送着法", 2, fen, "a3a4P"));
            await store.FlushAsync();

            var events = await JieqiHistoryStore.ReadAsync(store.FilePath);
            Assert.Equal(2, events.Count);
            Assert.Equal("observed", events[0].Kind);
            Assert.Equal(1, events[0].Ply);
            Assert.Equal(fen, events[0].Fen); // identity pool survives
            Assert.Equal("a6a5r", events[0].Move);
            Assert.Equal("input", events[1].Kind);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MissingFileReturnsEmptyAndTruncatedTailIsIgnored()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-history-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "events.jsonl");
            Assert.Empty(await JieqiHistoryStore.ReadAsync(path));

            await File.WriteAllTextAsync(path,
                "{\"At\":\"2026-01-01T00:00:00+00:00\",\"Kind\":\"phase\",\"Detail\":\"ok\",\"Ply\":0,\"Fen\":\"f\"}\n" +
                "{\"Kind\":\"broken\"\n");
            var events = await JieqiHistoryStore.ReadAsync(path);
            Assert.Single(events);
            Assert.Equal("phase", events[0].Kind);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
