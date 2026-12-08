using System.Text.Json;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

/// <summary>How much Jieqi diagnosis to collect. Deep is intended for debugging and can be
/// turned off later; it never changes recognition, fusion, rules or normal logs.</summary>
public enum JieqiDiagnosticLevel { Normal, Detailed, Deep }

/// <summary>The complete evidence chain for one cell, from model distribution to the final
/// identity decision. Pure diagnostic data; never read by the recognition algorithm.</summary>
public sealed record CellFusionTrace(
    string Cell,
    IReadOnlyList<double> ModelDistribution,
    string OcrText,
    double OcrConfidence,
    bool OcrValid,
    string? OcrSide,
    string EnterFusionReason,
    IReadOnlyList<double>? RedFusedDistribution,
    IReadOnlyList<double>? BlackFusedDistribution,
    double RedFusedScore,
    double BlackFusedScore,
    string ChosenSide,
    double FusedScore,
    int FusedRank,
    double Threshold,
    bool ReachedThreshold,
    bool PoolAccepted,
    string PoolReason,
    string FinalDecision);

/// <summary>One candidate line's rule/evidence plan and the outcome of its full check.</summary>
public sealed record MatcherTrace(
    int PlanIndex, string Move, string From, string To,
    IReadOnlyList<string> RuleExplained, IReadOnlyList<string> NeedsEvidence,
    string Candidates, string CombinedBoardFen, bool Recognized,
    string Moves, string Diagnostics, bool Accepted, string RejectReason);

/// <summary>Identity of the run so a diagnostic bundle stands alone.</summary>
public sealed record JieqiDiagnosticRun(
    string RunId, string StartedAt, string AppVersion, string ModelSha256);

/// <summary>Async, bounded, non-blocking sink for diagnostic data. Never reuses the event
/// writer when that writer has failed.</summary>
public sealed class JieqiDiagnosticSink
{
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly List<string> _errors = [];

    public JieqiDiagnosticRun Run { get; }
    public JieqiDiagnosticLevel Level { get; set; }
    public string RunDirectory => Path.Combine(_root, Run.RunId);
    public string DiagnosticsDirectory => Path.Combine(RunDirectory, "diagnostics");

    public JieqiDiagnosticSink(string root, JieqiDiagnosticRun run, JieqiDiagnosticLevel level)
    {
        _root = root; Run = run; Level = level;
        Directory.CreateDirectory(RunDirectory);
        Directory.CreateDirectory(DiagnosticsDirectory);
    }

    public bool IsDeep => Level == JieqiDiagnosticLevel.Deep;
    public bool IsDetailedOrDeep => Level is JieqiDiagnosticLevel.Detailed or JieqiDiagnosticLevel.Deep;

    /// <summary>Writes one JSON file asynchronously. A failure is recorded in a separate
    /// error file and surfaced to the caller; it is never silently swallowed.</summary>
    public async Task<string?> WriteJsonAsync(string relativePath, object value)
    {
        var full = Path.Combine(RunDirectory, relativePath);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, JsonSerializer.Serialize(value,
                    new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                return null;
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex)
        {
            RecordError($"write {relativePath}: {ex}");
            return ex.Message;
        }
    }

    public async Task<string?> WriteTextAsync(string relativePath, string text)
    {
        var full = Path.Combine(RunDirectory, relativePath);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, text).ConfigureAwait(false);
                return null;
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex)
        {
            RecordError($"write {relativePath}: {ex}");
            return ex.Message;
        }
    }

    public void RecordExternalError(string message) => RecordError(message);

    private void RecordError(string message)
    {
        lock (_errors) _errors.Add($"{DateTimeOffset.Now:O} {message}");
        try { File.AppendAllText(Path.Combine(RunDirectory, "diagnostic-errors.txt"),
            $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}"); }
        catch { /* the separate error file is the last resort; the in-memory copy survives */ }
    }

    public IReadOnlyList<string> Errors { get { lock (_errors) return _errors.ToArray(); } }

    public async Task<string?> WriteOcrTraceAsync(string diagnosticId, IReadOnlyList<OcrVariantTrace> variants,
        string? truncationReason = null)
    {
        if (!IsDeep) return null;
        return await WriteJsonAsync($"diagnostics/{diagnosticId}/ocr-raw-trace.json",
            new { RunId = Run.RunId, DiagnosticId = diagnosticId,
                  VariantCount = variants.Count, TruncationReason = truncationReason, Variants = variants })
            .ConfigureAwait(false);
    }
}
