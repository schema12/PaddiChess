using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PaddiXiangqi.External;

/// <summary>
/// A persisted VISUAL baseline: the 90 cell patches of one previously accepted frame, with
/// enough provenance to prove where they came from (window geometry, capture time, frame
/// sequence, frame hash, sample hash and the session frame id). Continuity recovery compares
/// a freshly captured observation against this historical baseline; it must never be built
/// from the same observation it is being compared with.
/// </summary>
public sealed record JieqiVisualBaseline(
    byte[] Cells,
    int Width,
    int Height,
    BoardCalibration Calibration,
    long FrameSequence,
    string FrameSha256,
    DateTimeOffset CapturedAtUtc,
    string SampleSha256,
    int FrameId,
    string Source,
    string SessionId = "",
    string PositionFen = "")
{
    /// <summary>The position-and-side key of an authoritative game, ignoring move counters.</summary>
    public static string PositionKey(string? fen)
    {
        if (string.IsNullOrWhiteSpace(fen)) return "";
        var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 2 ? fields[0] + " " + fields[1] : fen.Trim();
    }

    /// <summary>Whether this baseline was captured at the given authoritative position.</summary>
    public bool MatchesPosition(string? fen) =>
        !string.IsNullOrEmpty(PositionFen) &&
        string.Equals(PositionKey(PositionFen), PositionKey(fen), StringComparison.Ordinal);

    /// <summary>Whether two FENs describe the same board and side to move (counters ignored).</summary>
    public static bool MatchesPosition(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(PositionKey(left), PositionKey(right), StringComparison.Ordinal);
    public const int CellLength = 24 * 24 * 3;

    /// <summary>Freezes one accepted observation together with the frame it was read from.</summary>
    public static JieqiVisualBaseline Capture(BoardObservation observation, ExternalFrame? frame,
        BoardCalibration calibration, int frameId, string source, DateTimeOffset? capturedAtUtc = null,
        string sessionId = "", string positionFen = "")
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (observation.Cells.Length != 90 || observation.Cells.Any(c => c is null || c.Length != CellLength))
            throw new ArgumentException("棋盘观察样本格式无效，无法保存为视觉基线。", nameof(observation));
        var bytes = new byte[90 * CellLength * sizeof(float)];
        var offset = 0;
        foreach (var cell in observation.Cells)
        foreach (var value in cell)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), BitConverter.SingleToInt32Bits(value));
            offset += 4;
        }
        var sampleSha = Hash(bytes, observation.Width, observation.Height, calibration);
        var frameBytes = frame?.Pixels is { } pixels ? pixels.Bgra : frame?.Png;
        var frameSha = frameBytes is { Length: > 0 }
            ? Convert.ToHexString(SHA256.HashData(frameBytes)).ToLowerInvariant()
            : "";
        return new JieqiVisualBaseline(bytes, observation.Width, observation.Height, calibration,
            frame?.Sequence ?? 0, frameSha, capturedAtUtc ?? DateTimeOffset.UtcNow, sampleSha,
            frameId, source, sessionId ?? "", positionFen ?? "");
    }

    /// <summary>Restores the historical observation only after every provenance check passes.
    /// A missing, truncated, tampered or incompatible baseline returns null with a reason; it
    /// is never fabricated from the current frame.</summary>
    public BoardObservation? Restore(out string? problem)
    {
        problem = null;
        if (Cells is null || Width <= 0 || Height <= 0)
        {
            problem = "历史视觉基线为空或尺寸无效";
            return null;
        }
        if (Cells.Length != 90 * CellLength * sizeof(float))
        {
            problem = $"历史视觉基线样本长度无效：{Cells.Length}";
            return null;
        }
        if (string.IsNullOrEmpty(SampleSha256) ||
            !string.Equals(SampleSha256, Hash(Cells, Width, Height, Calibration), StringComparison.Ordinal))
        {
            problem = "历史视觉基线样本校验不一致";
            return null;
        }
        if (CapturedAtUtc == default)
        {
            problem = "历史视觉基线缺少捕获时间";
            return null;
        }
        var cells = new float[90][];
        var offset = 0;
        for (var i = 0; i < 90; i++)
        {
            var cell = new float[CellLength];
            for (var j = 0; j < CellLength; j++)
            {
                cell[j] = BitConverter.Int32BitsToSingle(
                    BinaryPrimitives.ReadInt32LittleEndian(Cells.AsSpan(offset, 4)));
                offset += 4;
            }
            cells[i] = cell;
        }
        return BoardObservation.FromSamples(cells, Calibration, Width, Height);
    }

    /// <summary>Whether an observation is exactly the one this baseline was captured from.</summary>
    public bool Matches(BoardObservation observation)
    {
        if (observation.Cells.Length != 90 || observation.Width != Width || observation.Height != Height)
            return false;
        var bytes = new byte[90 * CellLength * sizeof(float)];
        var offset = 0;
        foreach (var cell in observation.Cells)
        {
            if (cell is null || cell.Length != CellLength) return false;
            foreach (var value in cell)
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4),
                    BitConverter.SingleToInt32Bits(value));
                offset += 4;
            }
        }
        return string.Equals(SampleSha256, Hash(bytes, Width, Height, Calibration), StringComparison.Ordinal);
    }

    private static string Hash(byte[] cells, int width, int height, BoardCalibration calibration)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(number, width);
        hash.AppendData(number[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(number, height);
        hash.AppendData(number[..4]);
        foreach (var value in new[]
                 {
                     calibration.Left, calibration.Top, calibration.Right, calibration.Bottom,
                     calibration.RedAtTop ? 1d : 0d
                 })
        {
            BinaryPrimitives.WriteInt64LittleEndian(number, BitConverter.DoubleToInt64Bits(value));
            hash.AppendData(number);
        }
        hash.AppendData(cells);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>One freshly captured observation with its provenance: which session/frame it
/// belongs to, when it was captured and the hash of the exact captured bytes. Continuity
/// recovery compares this against a persisted historical <see cref="JieqiVisualBaseline"/>;
/// the two must never be the same object or the same capture.</summary>
public sealed record JieqiObservationBatch(
    BoardObservation Observation,
    string SessionId,
    int FrameId,
    long FrameSequence,
    string FrameSha256,
    DateTimeOffset CapturedAtUtc)
{
    public static JieqiObservationBatch Capture(ExternalFrame frame, BoardCalibration calibration,
        string sessionId, int frameId, DateTimeOffset capturedAtUtc, BoardObservation? observation = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        observation ??= BoardObservation.Read(frame, calibration);
        var bytes = frame.Pixels is { } pixels ? pixels.Bgra : frame.Png;
        var sha = bytes is { Length: > 0 }
            ? Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() : "";
        return new(observation, sessionId ?? "", frameId, frame.Sequence, sha, capturedAtUtc);
    }
}
