using System.Security.Cryptography;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// Evidence for a dark piece whose revealed identity is still open, captured from ONE
/// frame. The settled board may change before the player confirms; this record keeps the
/// frame, model distribution, OCR and fusion result so a later confirmation can be tied
/// back to the exact screenshot and move step instead of being guessed from the new board.
/// </summary>
public sealed record JieqiRevealEvidence(
    string SessionId,
    int FrameId,
    int ReadId,
    int MoveStepId,
    int GameEpoch,
    int RecoveryEpoch,
    string ScreenshotSha256,
    string GameVersion,
    string SourceFen,
    string SourcePool,
    bool SourceRedToMove,
    JieqiRouteLock? Route,
    string? PendingMove,
    IReadOnlyList<JieqiRevealCellEvidence> Cells,
    object? OcrRawTrace,
    IReadOnlyList<CellFusionTrace> FusionTraces,
    IReadOnlyList<MatcherTrace> MatcherTraces)
{
    public static string Sha256Of(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}

/// <summary>Per-cell identity evidence carried across frames.</summary>
public sealed record JieqiRevealCellEvidence(
    Square Cell,
    string ReadPiece,
    string OcrText,
    double OcrConfidence,
    string? OcrNote,
    IReadOnlyList<KeyValuePair<char, double>> TopCandidates,
    string? FusedIdentity,
    double FusedScore,
    string? FusionReason);
