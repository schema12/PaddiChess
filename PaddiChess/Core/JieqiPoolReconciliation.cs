namespace PaddiXiangqi.Core;

/// <summary>
/// Choosing the identity pool when a board is connected. A jieqi board is not self-describing:
/// the same visible board can belong to different pool states, because a face-down piece that
/// was captured and never revealed leaves no trace. The pool therefore has to be carried from
/// the live game, and only reconstructed when there is no live game to carry it from.
/// <para>
/// The failure this exists to prevent: a re-locate of a game in progress fell back to the full
/// initial pool, so a board that already showed two revealed red cannons claimed two more were
/// still face-down. Every later commit then failed the identity bookkeeping check with
/// "红方C的已揭示数量超过初始数减去身份池", which reads like a rules bug but is a lost pool.
/// </para>
/// </summary>
public static class JieqiPoolReconciliation
{
    /// <summary>Why a pool cannot describe this board, or null when it can. Covers both
    /// directions: enough identities left for the face-down pieces, and every revealed
    /// piece's identity actually gone from its owner's pool.</summary>
    public static string? Problem(char[,] board, JieqiIdentityPool pool)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(pool);
        foreach (var red in new[] { true, false })
        {
            var dark = JieqiGame.CountDark(board, red);
            if (pool.Total(red) < dark)
                return $"{(red ? "红" : "黑")}方身份池只剩 {pool.Total(red)} 个，少于棋盘上的 {dark} 个暗子。";
            for (var slot = 0; slot < JieqiIdentityPool.PoolOrder.Length; slot++)
            {
                var type = JieqiIdentityPool.PoolOrder[slot];
                var revealed = 0;
                for (var rank = 0; rank < board.GetLength(0); rank++)
                for (var file = 0; file < board.GetLength(1); file++)
                {
                    var piece = board[rank, file];
                    if (piece == '\0' || JieqiGame.IsDark(piece)) continue;
                    if (JieqiGame.IsRed(piece) != red) continue;
                    if (char.ToUpperInvariant(piece) == type) revealed++;
                }
                if (revealed == 0) continue;
                var remaining = red ? pool.Red[slot] : pool.Black[slot];
                if (JieqiIdentityPool.InitialCount(type) - remaining < revealed)
                    return $"{(red ? "红" : "黑")}方{char.ToUpperInvariant(type)}的已揭示数量超过初始数减去身份池。";
            }
        }
        return null;
    }

    /// <summary>
    /// The pool to connect a board with.
    /// <list type="number">
    /// <item><paramref name="preferred"/> — the live game's pool — is kept whenever it still
    /// describes the board. A re-locate of the same game must not lose it: it is the only
    /// record of identities captured face-down.</item>
    /// <item>Otherwise the pool is rebuilt from the board plus the player's capture records,
    /// which deducts every revealed piece and every known capture. This is what a mid-game
    /// takeover with no history can honestly know.</item>
    /// </list>
    /// A preferred pool that no longer fits the board is reported, never silently kept.
    /// </summary>
    public static (JieqiIdentityPool Pool, string Reason) Choose(char[,] board,
        JieqiIdentityPool? preferred, JieqiCaptureState redCaptures, JieqiCaptureState blackCaptures)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(redCaptures);
        ArgumentNullException.ThrowIfNull(blackCaptures);

        if (preferred is not null)
        {
            var problem = Problem(board, preferred);
            if (problem is null)
                return (preferred.Copy(), "沿用上一会话的身份池（与当前棋盘一致）");
            var rebuilt = JieqiCaptureReconciliation.ComputePool(board, redCaptures, blackCaptures);
            var (redAudit, blackAudit) = JieqiUrnDiagnostics.Audit(board, redCaptures, blackCaptures);
            var anomaly = string.Join("；", new[] { redAudit, blackAudit }
                .Where(a => a.HasAnomaly).Select(a => a.Describe()));
            return (rebuilt, $"上一会话的身份池与当前棋盘不符（{problem}），" +
                "已按棋盘已揭示棋子和吃子记录重建；暗子吃子的身份无法恢复，按未知处理" +
                (anomaly.Length == 0 ? "" : $"；urn 明细：{anomaly}"));
        }
        {
            var (redAudit, blackAudit) = JieqiUrnDiagnostics.Audit(board, redCaptures, blackCaptures);
            var anomaly = string.Join("；", new[] { redAudit, blackAudit }
                .Where(a => a.HasAnomaly).Select(a => a.Describe()));
            return (JieqiCaptureReconciliation.ComputePool(board, redCaptures, blackCaptures),
                "按棋盘已揭示棋子和吃子记录重建身份池；暗子吃子的身份无法恢复，按未知处理" +
                (anomaly.Length == 0 ? "" : $"；urn 明细：{anomaly}"));
        }
    }
}
