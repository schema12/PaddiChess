using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Tests;

/// <summary>Diagnostic-infrastructure tests: these verify what is recorded, not recognition
/// behaviour. Deep tracing never changes results; it only preserves the raw decisions.</summary>
public class JieqiDiagnosticsTests
{
    [Fact]
    public void OcrTraceKeepsEveryVariantAndMarksTruncation()
    {
        var ctx = new OcrTraceContext("c5/display47");
        for (var v = 0; v < 45; v++)
        {
            var steps = Enumerable.Range(0, 3)
                .Select(t => new OcrTimestepTrace(t, "卒", .8f, "兵", .1f, "", .05f)).ToArray();
            ctx.Add(new OcrVariantTrace(v, "原始", "卒卒", "卒", .77, true, true, true, "", true, null, steps));
        }
        Assert.True(ctx.Truncated);
        Assert.Contains("上限", ctx.TruncationReason);
        Assert.True(ctx.Variants.Count <= 40);
        ctx.ToJson(); // serialisable without throwing
    }

    [Fact]
    public void OcrTraceMarksOversizedTimestepSequences()
    {
        var ctx = new OcrTraceContext("a0");
        var many = Enumerable.Range(0, 100)
            .Select(t => new OcrTimestepTrace(t, "車", .9f, "馬", .05f, "", .01f)).ToArray();
        ctx.Add(new OcrVariantTrace(0, "原始", "車車", "車", .8, true, true, true, "", true, null, many));
        var one = Assert.Single(ctx.Variants);
        Assert.True(one.Truncated);
        Assert.True(one.Timesteps.Count <= 24);
    }

    [Fact]
    public async Task DiagnosticSinkWritesJsonAndRecordsWriteErrorsSeparately()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-diag-test-" + Guid.NewGuid().ToString("N"));
        var run = new JieqiDiagnosticRun("run1", DateTimeOffset.Now.ToString("O"), "1.0", "sha");
        var sink = new JieqiDiagnosticSink(root, run, JieqiDiagnosticLevel.Deep);
        var error = await sink.WriteJsonAsync("manifest.json", new { RunId = run.RunId, Ok = true });
        Assert.Null(error);
        Assert.True(File.Exists(Path.Combine(root, "run1", "manifest.json")));

        // A path that cannot be created must be reported, not swallowed.
        var bad = await sink.WriteJsonAsync(Path.Combine("..", "..", Path.GetInvalidFileNameChars().First().ToString(), "x.json"), new { });
        Assert.NotNull(bad);
        Assert.NotEmpty(sink.Errors);
    }

    [Fact]
    public async Task OcrRawTraceIsOnlyWrittenInDeepMode()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-diag-test-" + Guid.NewGuid().ToString("N"));
        var run = new JieqiDiagnosticRun("run2", DateTimeOffset.Now.ToString("O"), "1.0", "sha");
        var normal = new JieqiDiagnosticSink(root, run, JieqiDiagnosticLevel.Normal);
        var ctx = new OcrTraceContext("c5");
        ctx.Add(new OcrVariantTrace(0, "原始", "卒", "卒", .77, true, true, true, "", true, null, []));
        Assert.Null(await normal.WriteOcrTraceAsync("interruption-001", ctx.Variants));
        Assert.False(File.Exists(Path.Combine(root, "run2", "diagnostics", "interruption-001", "ocr-raw-trace.json")));

        var deep = new JieqiDiagnosticSink(root, run, JieqiDiagnosticLevel.Deep);
        Assert.Null(await deep.WriteOcrTraceAsync("interruption-001", ctx.Variants));
        Assert.True(File.Exists(Path.Combine(root, "run2", "diagnostics", "interruption-001", "ocr-raw-trace.json")));
    }

    [Fact]
    public async Task HistoryWriteFailureIsRecordedInASeparateErrorFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "jieqi-history-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // Make the target JSONL path a DIRECTORY so AppendAllTextAsync always fails.
        var store = new JieqiHistoryStore(root);
        Directory.CreateDirectory(store.FilePath);
        await store.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "test", "detail", 0, ""));
        await store.FlushAsync();
        await Task.Delay(200);
        Assert.True(File.Exists(store.ErrorLogPath), "write failure must not be silent");
        var text = await File.ReadAllTextAsync(store.ErrorLogPath);
        Assert.Contains("failed", text);
        await store.DisposeAsync();
    }
}
