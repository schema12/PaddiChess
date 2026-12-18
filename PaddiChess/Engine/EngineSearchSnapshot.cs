using PaddiXiangqi.Core;

namespace PaddiXiangqi.Engine;

/// <summary>
/// The state handed to AB-JChess for ONE search. It is deliberately separate from the
/// authoritative <see cref="JieqiGame"/>: the engine only needs a board it can accept and
/// an urn (identity pool) it can use as probability knowledge. When the recorded history
/// can no longer be replayed — after an interrupted session, a corrected capture record or
/// a rebuilt root — the snapshot falls back to the CURRENT board as a fresh search root
/// instead of blocking takeover or fabricating history.
/// <para>
/// The snapshot never mutates the live game. "Replay" means replaying tokens on a private
/// clone and checking the reached FEN equals the current board FEN; only then is the original
/// start FEN + token list sent, because that is what the engine expects. Otherwise the
/// current FEN is sent with empty history.
/// </para>
/// </summary>
public sealed record EngineSearchSnapshot
{
    /// <summary>FEN argument sent to <c>position fen</c>.</summary>
    public required string StartFen { get; init; }

    /// <summary>Move tokens sent after the FEN (empty for a current-board root).</summary>
    public required string MoveTokens { get; init; }

    /// <summary>Which root strategy produced this snapshot.</summary>
    public EngineSearchRootKind RootKind { get; init; }

    /// <summary>Diagnostic note (why replay was rejected, urn incompleteness, etc.).</summary>
    public string? Note { get; init; }

    /// <summary>True when the urn may be incomplete but the board is still searchable.</summary>
    public bool UrnIncomplete { get; init; }

    public static EngineSearchSnapshot FromGame(JieqiGame game) => FromGame(game, null);

    /// <summary>
    /// Builds a snapshot for a game, optionally with the session's ENGINE urn (which may
    /// include supplemental capture knowledge) replacing the game's board-fact pool in the
    /// FEN sent to the engine. The authoritative game is never mutated.
    /// </summary>
    public static EngineSearchSnapshot FromGame(JieqiGame game, JieqiIdentityPool? enginePool)
    {
        var currentFen = game.CurrentFen();
        if (enginePool is not null)
        {
            var fields = currentFen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 3) fields[2] = enginePool.Serialize();
            currentFen = string.Join(' ', fields);
        }
        return Build(game.StartFen, game.UciMoveList, currentFen);
    }

    /// <summary>
    /// Builds the best snapshot. Prefers the recorded history when it faithfully reaches
    /// <paramref name="currentFen"/>; otherwise builds a fresh root from the current FEN.
    /// </summary>
    public static EngineSearchSnapshot Build(string startFen, string moveTokens,
        string currentFen)
    {
        var urnIncomplete = UrnIsIncomplete(currentFen);
        if (ReplayReachesCurrent(startFen, moveTokens, currentFen, out var why))
            return new EngineSearchSnapshot
            {
                StartFen = startFen,
                MoveTokens = moveTokens,
                RootKind = EngineSearchRootKind.RecordedHistory,
                Note = urnIncomplete ? "urn 知识不完整，但历史可重放" : null,
                UrnIncomplete = urnIncomplete
            };

        // Current-board root: the FEN already carries the current urn. Empty history keeps
        // the engine from replaying tokens that no longer match the corrected knowledge.
        return new EngineSearchSnapshot
        {
            StartFen = NormalizeRootFen(currentFen),
            MoveTokens = "",
            RootKind = EngineSearchRootKind.CurrentBoard,
            Note = $"历史无法重放（{why}），改用当前局面作为搜索根；不伪造中间棋步。",
            UrnIncomplete = urnIncomplete
        };
    }

    /// <summary>Replays tokens on a private clone; true only if the reached FEN equals the
    /// authoritative current FEN (ignoring half/full-move counters).</summary>
    private static bool ReplayReachesCurrent(string startFen, string moveTokens, string currentFen,
        out string why)
    {
        JieqiGame replay;
        try
        {
            replay = new JieqiGame();
            replay.LoadFen(startFen);
        }
        catch (Exception ex)
        {
            why = "起始 FEN 不能被规则层加载：" + ex.Message;
            return false;
        }
        foreach (var token in moveTokens.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!replay.TryMoveToken(token, out _))
            {
                why = $"历史着法 {token} 无法重放";
                return false;
            }
        }
        if (!JieqiVisualKey(replay.CurrentFen()).Equals(JieqiVisualKey(currentFen), StringComparison.Ordinal))
        {
            why = "重放得到的局面与当前棋盘不一致";
            return false;
        }
        why = "";
        return true;
    }

    /// <summary>Board + side + urn only; move counters do not identify a position for search.</summary>
    private static string JieqiVisualKey(string fen)
    {
        var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 3 ? $"{fields[0]} {fields[1]} {fields[2]}" : fen.Trim();
    }

    /// <summary>
    /// AB-JChess requires urn total &gt;= face-down count on each side. Current FEN from a
    /// structurally valid board already satisfies this. We only flag known-incomplete urns
    /// for diagnostics; an incomplete urn never blocks the search.
    /// </summary>
    private static bool UrnIsIncomplete(string currentFen)
    {
        var fields = currentFen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3) return false;
        var pool = JieqiIdentityPool.TryParse(fields[2]);
        if (pool is null) return true; // unparsable urn is incomplete knowledge
        var darkRed = fields[0].Count(c => c == 'X');
        var darkBlack = fields[0].Count(c => c == 'x');
        return pool.Total(true) < darkRed || pool.Total(false) < darkBlack;
    }

    private static string NormalizeRootFen(string currentFen)
    {
        var fields = currentFen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3) return currentFen;
        var half = fields.Length >= 4 && int.TryParse(fields[3], out var h) ? h : 0;
        var full = fields.Length >= 5 && int.TryParse(fields[4], out var f) ? Math.Max(1, f) : 1;
        return $"{fields[0]} {fields[1]} {fields[2]} {half} {full}";
    }
}

/// <summary>How the engine search root was chosen.</summary>
public enum EngineSearchRootKind
{
    /// <summary>Original start FEN + replayed history.</summary>
    RecordedHistory,
    /// <summary>Current accepted board + urn, empty history.</summary>
    CurrentBoard
}
