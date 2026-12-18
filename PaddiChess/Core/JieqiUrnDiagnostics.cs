namespace PaddiXiangqi.Core;

/// <summary>
/// One side's urn arithmetic broken down so an over-deduction can never hide behind a
/// silent Math.Max(0, ...) truncation. The AB-JChess model is:
///   initial - board reveals - known captures = remaining;
/// unknown face-down captures keep their urn (no deduction), so they are listed separately.
/// </summary>
public sealed record JieqiUrnAudit(
    bool Red,
    int Initial,
    int BoardReveals,
    int KnownCaptures,
    int UnknownCapturesKept,
    int RawRemaining,
    int Final,
    int Truncated,
    string? Anomaly)
{
    public bool HasAnomaly => Anomaly is not null;

    public string Describe() =>
        $"{(Red ? "红" : "黑")}方 urn 初始 {Initial} - 棋盘揭示 {BoardReveals} - 已知吃子 {KnownCaptures} " +
        $"=> 剩余 {RawRemaining}；未知暗子吃子保留 {UnknownCapturesKept}；最终 {Final}" +
        (Truncated > 0 ? $"（超扣 {Truncated} 已截断到 0）" : "") +
        (Anomaly is null ? "" : $"；异常来源：{Anomaly}");
}

/// <summary>Detailed per-slot urn reconciliation diagnostics (task 2.4).</summary>
public static class JieqiUrnDiagnostics
{
    public static JieqiUrnAudit AuditSide(bool red, char[,] board, JieqiCaptureState capturesByOpponent)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(capturesByOpponent);
        var pool = new JieqiIdentityPool();
        var reveals = 0;
        for (var rank = 0; rank < board.GetLength(0); rank++)
        for (var file = 0; file < board.GetLength(1); file++)
        {
            var piece = board[rank, file];
            if (piece == '\0' || JieqiGame.IsDark(piece)) continue;
            if (JieqiGame.IsRed(piece) != red) continue;
            if (char.ToUpperInvariant(piece) == 'K') continue;
            reveals++;
            pool.Deduct(red, piece);
        }
        var knownCaptures = 0;
        var truncated = 0;
        var anomalies = new List<string>();
        for (var slot = 0; slot < JieqiIdentityPool.PoolOrder.Length; slot++)
        {
            var type = JieqiIdentityPool.PoolOrder[slot];
            var chip = capturesByOpponent.Slot(slot);
            knownCaptures += chip;
            var side = red ? pool.Red : pool.Black;
            // The loop above already deducted reveals through pool.Deduct; here we only
            // check whether the known capture count over-draws what is left.
            var afterReveal = side[slot];
            if (chip > afterReveal)
            {
                truncated += chip - afterReveal;
                anomalies.Add($"{type}: 揭示后仅剩 {afterReveal}，吃子记录 {chip}");
            }
            side[slot] = Math.Max(0, afterReveal - chip);
        }
        var initial = JieqiIdentityPool.InitialCount('R') + JieqiIdentityPool.InitialCount('A') +
                      JieqiIdentityPool.InitialCount('C') + JieqiIdentityPool.InitialCount('P') +
                      JieqiIdentityPool.InitialCount('N') + JieqiIdentityPool.InitialCount('B');
        var final = pool.Total(red);
        var rawRemaining = initial - reveals - knownCaptures;
        return new JieqiUrnAudit(red, initial, reveals, knownCaptures,
            capturesByOpponent.Unknown, rawRemaining, final, truncated,
            anomalies.Count == 0 ? null : string.Join("；", anomalies));
    }

    public static (JieqiUrnAudit Red, JieqiUrnAudit Black) Audit(char[,] board,
        JieqiCaptureState redCaptures, JieqiCaptureState blackCaptures)
    {
        // redCaptures are black pieces red took, so they deduct BLACK's urn.
        return (AuditSide(true, board, blackCaptures), AuditSide(false, board, redCaptures));
    }
}
