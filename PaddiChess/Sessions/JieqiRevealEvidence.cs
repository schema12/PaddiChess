using System.Security.Cryptography;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// Identity evidence for a dark piece whose reveal is still open, frozen on ONE frame.
/// The settled board may move on before the player confirms; this record keeps the exact
/// screenshot identity, model distribution, OCR and fusion result so a later confirmation
/// can be tied back to the frame and move step that produced it instead of being guessed
/// from a newer board. Pure evidence: recognition and rules never read it.
/// </summary>
public sealed record JieqiRevealEvidence(
    string SessionId,
    int FrameId,
    int ReadId,
    int MoveStepId,
    int GameEpoch,
    int RecoveryEpoch,
    string ScreenshotSha256,
    string SourceFen,
    string SourcePool,
    bool SourceRedToMove,
    JieqiRouteLock? Route,
    string? PendingMove,
    IReadOnlyList<JieqiRevealCellEvidence> Cells,
    object? OcrRawTrace,
    string? OcrTraceStatus,
    IReadOnlyList<CellFusionTrace> FusionTraces,
    IReadOnlyList<MatcherTrace> MatcherTraces)
{
    public static string Sha256Of(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>What every evidence source said about one unresolved cell on that frame.</summary>
public sealed record JieqiRevealCellEvidence(
    Square Cell,
    string ReadPiece,
    string OcrText,
    double OcrConfidence,
    string? OcrNote,
    IReadOnlyList<KeyValuePair<char, double>> TopCandidates,
    string? FusedIdentity,
    double FusedScore,
    string? FusionReason,
    double? Margin = null,
    string? ApprovalSource = null,
    string? ApprovalEvidence = null);
