using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>The two outcomes recovery exposes to the caller and the player.</summary>
public enum JieqiContinuityVerdict
{
    /// <summary>The current position was reliably confirmed as a successor of the saved one.
    /// Automatic resume is allowed.</summary>
    ContinuousConfirmed,
    /// <summary>Continuity could not be confirmed. No other recovery path is offered: go
    /// straight to manual resynchronisation.</summary>
    ManualResyncRequired
}

/// <summary>The outcome of one continuity check. <see cref="Reason"/> is diagnostics only —
/// every non-confirmed verdict leads to the same user action.</summary>
public sealed record JieqiContinuityResult(
    JieqiContinuityVerdict Verdict,
    string Reason,
    JieqiGame? Reached = null,
    IReadOnlyList<string>? Path = null,
    int Explored = 0);

/// <summary>
/// Decides whether the board on screen can be RELIABLY confirmed as a successor of the last
/// confirmed position, after an interruption or a re-locate.
/// <para>
/// This is deliberately narrow. It confirms either an identical position or exactly ONE
/// legal move from the saved position. It does not reconstruct a multi-move history, does not
/// report a move count, and never advances a search with a face-down stand-in: a dark piece
/// reveals on arrival, and that real identity changes both later legality and the pool. A
/// search that needs more than one move is not a recovery success — it is a request for
/// manual resynchronisation.
/// </para>
/// <para>
/// There are exactly two outcomes. Budget exhaustion, an identity-pool conflict, a rule
/// conflict and several disagreeing paths are all recorded in <see cref="JieqiContinuityResult.Reason"/>
/// for diagnosis but all produce <see cref="JieqiContinuityVerdict.ManualResyncRequired"/>.
/// </para>
/// </summary>
public static class JieqiContinuity
{
    /// <summary>A hard ceiling on route expansion. A single move is checked with a handful;
    /// reaching this number means the answer is no, not "search harder".</summary>
    public const int MaximumNodes = 256;

    public static JieqiContinuityResult Check(JieqiGame saved, char[,] observed,
        Square? lastMoveOrigin = null)
    {
        if (saved.Result != GameResult.Ongoing)
            return ManualResync("上一已确认局面已经结束，无法作为恢复基准。");

        // Rule 1: an identical position needs no search at all.
        if (SameBoard(saved.Board, observed))
            return new JieqiContinuityResult(JieqiContinuityVerdict.ContinuousConfirmed,
                "当前画面与上一已确认局面完全相同", saved, []);

        // Rule 2: exactly one legal move, verified end to end with the REAL revealed
        // identity read from the target square. No placeholder pieces, no further ply.
        var explored = 0;
        var candidates = new List<JieqiGame>();
        var paths = new List<string>();
        var routes = saved.AllLegalMoves().Select(m => m.Base)
            .GroupBy(m => m.Uci).Select(g => g.First());
        foreach (var move in routes)
        {
            if (++explored > MaximumNodes)
                return ManualResync($"连续性验证超出 {MaximumNodes} 个局面预算，立即停止。", explored);
            // The marker, when reliable, names the last move's origin. A single-move path
            // that started elsewhere is not the move the screen is describing.
            if (lastMoveOrigin is { } origin && move.From != origin) continue;

            var branch = Clone(saved);
            var reveal = RevealFor(branch, move, observed);
            if (!branch.TryMove(move.From, move.To, reveal, null, out var applied)) continue;
            if (!SameBoard(branch.Board, observed)) continue;
            // A revealed identity must exist in the pool; TryMove already enforces it, but
            // the pool must also still cover all face-down pieces now on the board.
            if (branch.Pool.Total(true) < JieqiGame.CountDark(observed, true) ||
                branch.Pool.Total(false) < JieqiGame.CountDark(observed, false))
                return ManualResync($"落点身份与身份池冲突：{applied.Token}", explored);
            candidates.Add(branch);
            paths.Add(applied.Token);
        }

        if (candidates.Count == 0)
            return ManualResync("当前局面无法用一步合法揭棋着法从上一已确认局面解释。", explored);

        // Rule 3: several routes are fine only when they end in the SAME complete state.
        var first = candidates[0];
        if (candidates.Skip(1).Any(g => g.CurrentFen() != first.CurrentFen() ||
                                        g.Pool.Serialize() != first.Pool.Serialize() ||
                                        g.RedToMove != first.RedToMove))
            return ManualResync($"{candidates.Count} 条路径到达当前画面，但棋盘、身份池或行棋方不同。", explored);

        return new JieqiContinuityResult(JieqiContinuityVerdict.ContinuousConfirmed,
            candidates.Count == 1
                ? $"当前局面是上一已确认局面的合法后续（{paths[0]}）"
                : $"{candidates.Count} 条路径到达同一完整状态（{paths[0]}）",
            first, [paths[0]], explored);
    }

    private static JieqiContinuityResult ManualResync(string reason, int explored = 0) =>
        new(JieqiContinuityVerdict.ManualResyncRequired, reason, Explored: explored);

    /// <summary>The identity a face-down mover turned up with, read from the target square of
    /// the observed board. Never guessed from the pool and never advanced as a stand-in: if
    /// the target is not a colour-correct revealed piece, no identity is claimed.</summary>
    private static char? RevealFor(JieqiGame game, ChessMove move, char[,] observed)
    {
        var mover = game.Board[move.From.Rank, move.From.File];
        if (!JieqiGame.IsDark(mover)) return null;
        var arriving = observed[move.To.Rank, move.To.File];
        if (arriving == '\0' || JieqiGame.IsDark(arriving) ||
            JieqiGame.IsRed(arriving) != JieqiGame.IsRed(mover)) return null;
        return game.Pool[JieqiGame.IsRed(mover), char.ToUpperInvariant(arriving)] > 0
            ? arriving : null;
    }

    private static JieqiGame Clone(JieqiGame source)
    {
        var copy = new JieqiGame();
        copy.LoadFen(source.StartFen);
        foreach (var token in source.UciMoveList.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!copy.TryMoveToken(token, out _)) return copy;
        return copy;
    }

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }
}
