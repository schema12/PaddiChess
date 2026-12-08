using System.Text.Json;

namespace PaddiXiangqi.External;

/// <summary>One CTC timestep's raw model output, recorded BEFORE dedup/Decode. Only emitted
/// in Deep mode and only for cells that actually need an identity.</summary>
public sealed record OcrTimestepTrace(
    int Step,
    string Top1Text, double Top1Confidence,
    string Top2Text, double Top2Confidence,
    string BlankText, double BlankConfidence);

/// <summary>What one OCR image-processing variant produced and how it was treated.</summary>
public sealed record OcrVariantTrace(
    int Variant,
    string Preprocess,
    string RawText,
    string DecodedText,
    double Confidence,
    bool IsValidGlyph,
    bool IsStableCandidate,
    bool IsAccepted,
    string RejectReason,
    bool ReplacedPrevious,
    string? PreviousResult,
    IReadOnlyList<OcrTimestepTrace> Timesteps,
    bool Truncated = false,
    string? TruncationReason = null);

/// <summary>Per-cell Deep trace. The OCR fills this in on the side; recognition behaviour is
/// unchanged. Bounded so a single cell cannot grow without limit.</summary>
public sealed class OcrTraceContext
{
    private readonly List<OcrVariantTrace> _variants = [];
    private readonly object _gate = new();
    private const int MaxVariants = 40;
    private const int MaxTimestepsPerVariant = 24;

    public string Cell { get; }
    public OcrTraceContext(string cell) => Cell = cell;

    public IReadOnlyList<OcrVariantTrace> Variants { get { lock (_gate) return _variants.ToArray(); } }
    public bool Truncated { get; private set; }
    public string? TruncationReason { get; private set; }

    public void Add(OcrVariantTrace trace)
    {
        lock (_gate)
        {
            if (_variants.Count >= MaxVariants)
            { Truncated = true; TruncationReason = $"变体数超过上限 {MaxVariants}"; return; }
            if (trace.Timesteps.Count > MaxTimestepsPerVariant)
            {
                Truncated = true;
                TruncationReason = $"时间步超过上限 {MaxTimestepsPerVariant}，已记录前 {MaxTimestepsPerVariant} 步";
                trace = trace with { Timesteps = trace.Timesteps.Take(MaxTimestepsPerVariant).ToArray(),
                    Truncated = true, TruncationReason = TruncationReason };
            }
            _variants.Add(trace);
        }
    }

    public object ToJson() => new
    {
        Cell, VariantCount = _variants.Count, Truncated, TruncationReason, Variants = Variants
    };
}
