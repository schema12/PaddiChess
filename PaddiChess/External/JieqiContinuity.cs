using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>How a continuity check ended. The verdict still drives only two user paths:
/// resume, or current-board rebuild; the intermediate values are diagnostics.</summary>
public enum JieqiContinuityVerdict
{
    /// <summary>The current board is the SAME position as the saved one.</summary>
    Unchanged,
    /// <summary>Exactly one legal move (single ply) explains the current board.</summary>
    SinglePly,
    /// <summary>A unique, complete, legal multi-move path explains the current board.</summary>
    MultiPlyUnique,
    /// <summary>A path exists but is not unique / complete / trustworthy — rebuild now.</summary>
    ManualResyncRequired
}

/// <summary>The failure classification, mapped to the categories used in the diagnostic
/// plan. It is never a user-facing branch: every non-matched class rebuilds from the frame.</summary>
public enum JieqiContinuityFailure
{
    None,
    StaleAnchor,
    SinglePlyMismatch,
    MultiPlyCandidate,
    MultiPlyAmbiguous,
    UnresolvedPieceIdentity,
    PiecePoolMismatch,
    UnexpectedCellChange,
    IllegalMove,
    BoardReadInvalid,
    BudgetExhausted,
    /// <summary>No valid historical visual baseline was available to prove the screen
    /// did not change, so continuity cannot be proven by pixels.</summary>
    NoVisualBaseline
}

/// <summary>The outcome of one continuity check, with the position it validated.</summary>
public sealed record JieqiContinuityResult(
    JieqiContinuityVerdict Verdict,
    string Reason,
    JieqiGame? Reached = null,
    IReadOnlyList<string>? Path = null,
    int Explored = 0,
    JieqiContinuityFailure Failure = JieqiContinuityFailure.None)
{
    /// <summary>Whether the saved position was proven to be the current one's predecessor.</summary>
    public bool CanResume => Verdict is JieqiContinuityVerdict.Unchanged or
        JieqiContinuityVerdict.SinglePly or JieqiContinuityVerdict.MultiPlyUnique;
}

/// <summary>
/// Decides whether the board on screen can be RELIABLY explained as a successor of the last
/// confirmed position, after an interruption or a re-locate.
/// <para>
/// Three outcomes are matched: the identical board, exactly ONE legal move, or a UNIQUE and
/// COMPLETE multi-move path. A face-down mover's reveal is always read from the observed
/// board at the moment it lands — never guessed from the pool and never advanced as a
/// stand-in. Anything ambiguous, conflicting, or beyond budget returns
/// <see cref="JieqiContinuityVerdict.ManualResyncRequired"/> with a precise
/// <see cref="JieqiContinuityFailure"/> so the board is rebuilt from the current frame.
/// </para>
/// </summary>
public static class JieqiContinuity
{
    /// <summary>Hard search ceilings. Recovery is fast; exhausting either is a refusal, not a
    /// reason to search again with a larger budget.</summary>
    public const int MaximumPlies = 4;
    public const int MaximumNodes = 4096;

    public static JieqiContinuityResult Check(JieqiGame saved, char[,] observed,
        Square? lastMoveOrigin = null)
    {
        if (saved.Result != GameResult.Ongoing)
            return Fail(JieqiContinuityFailure.StaleAnchor, "上一已确认局面已经结束，无法作为恢复基准。");

        if (SameBoard(saved.Board, observed))
            return new JieqiContinuityResult(JieqiContinuityVerdict.Unchanged,
                "当前画面与上一已确认局面完全相同", saved, []);

        var explored = 0;
        var matches = new List<(JieqiGame Game, List<string> Path)>(8);
        var frontier = new List<(JieqiGame Game, List<string> Path)>
            { (Clone(saved), []) };

        for (var depth = 1; depth <= MaximumPlies && frontier.Count > 0; depth++)
        {
            var next = new List<(JieqiGame, List<string>)>();
            foreach (var (game, path) in frontier)
            {
                // One candidate per (from,to) ROUTE. A dark piece's reveal is read from the
                // board it lands on, so we never expand all pool identities for one move.
                var routes = game.AllLegalMoves().Select(m => m.Base)
                    .GroupBy(m => m.Uci).Select(g => g.First());
                foreach (var move in routes)
                {
                    if (++explored > MaximumNodes)
                        return Fail(JieqiContinuityFailure.BudgetExhausted,
                            $"连续性搜索超出 {MaximumNodes} 个局面预算，立即停止。", explored);
                    var branch = Clone(game);
                    var reveal = RevealFor(branch, move, observed);
                    if (!branch.TryMove(move.From, move.To, reveal, null, out var applied))
                        continue;
                    var branchPath = new List<string>(path) { applied.Token };
                    if (SameBoard(branch.Board, observed))
                    {
                        // The marker names the LAST move's origin; a matching path whose last
                        // move started elsewhere contradicts it and cannot be accepted.
                        if (lastMoveOrigin is { } lastOrigin && move.From != lastOrigin)
                            continue;
                        if (branch.Pool.Total(true) < JieqiGame.CountDark(observed, true) ||
                            branch.Pool.Total(false) < JieqiGame.CountDark(observed, false))
                            return Fail(JieqiContinuityFailure.PiecePoolMismatch,
                                $"路径 {string.Join(" ", branchPath)} 的身份池无法覆盖当前暗子。", explored);
                        matches.Add((branch, branchPath));
                        continue; // a matched board is a terminal explanation, not extended
                    }
                    // Only keep a branch if it can still REACH the target: every extra piece
                    // it placed on a square the target says is empty must be removable later.
                    if (depth < MaximumPlies && CanStillReach(branch.Board, observed, MaximumPlies - depth))
                        next.Add((branch, branchPath));
                }
            }
            frontier = next;
            // Stop as soon as matches exist at this depth: deeper paths would explain the
            // same board with extra unnecessary moves.
            if (matches.Count > 0) break;
        }

        if (matches.Count == 0)
            return Fail(JieqiContinuityFailure.SinglePlyMismatch,
                "当前局面无法用合法揭棋着法从上一已确认局面解释。", explored);

        // Several paths are accepted ONLY when they end in the SAME complete game state.
        var first = matches[0];
        if (matches.Skip(1).Any(m => m.Game.CurrentFen() != first.Game.CurrentFen() ||
                                     m.Game.Pool.Serialize() != first.Game.Pool.Serialize() ||
                                     m.Game.RedToMove != first.Game.RedToMove))
            return Fail(JieqiContinuityFailure.MultiPlyAmbiguous,
                $"{matches.Count} 条路径到达当前画面，但棋盘、身份池或行棋方不同。", explored);

        var verdict = first.Path.Count == 1
            ? JieqiContinuityVerdict.SinglePly
            : JieqiContinuityVerdict.MultiPlyUnique;
        return new JieqiContinuityResult(verdict,
            $"当前局面可由 {first.Path.Count} 手唯一合法路径解释：{string.Join(" ", first.Path)}",
            first.Game, first.Path, explored);
    }

    private static JieqiContinuityResult Fail(JieqiContinuityFailure failure, string reason,
        int explored = 0) => new(JieqiContinuityVerdict.ManualResyncRequired, reason,
        Explored: explored, Failure: failure);

    /// <summary>The identity a face-down mover turned up with, read from the target square of
    /// the observed board. Never guessed from the pool, never a stand-in. If the target is not
    /// a colour-correct revealed piece the reveal stays unknown and the move is skipped.</summary>
    private static char? RevealFor(JieqiGame game, ChessMove move, char[,] observed)
    {
        var mover = game.Board[move.From.Rank, move.From.File];
        if (!JieqiGame.IsDark(mover)) return null;
        var arriving = observed[move.To.Rank, move.To.File];
        if (arriving == '\0' || JieqiGame.IsDark(arriving) ||
            JieqiGame.IsRed(arriving) != JieqiGame.IsRed(mover)) return null;
        // A colour-correct revealed piece is a board fact; an empty urn slot is incomplete
        // engine knowledge, not a reason to drop this continuity move.
        return arriving;
    }

    /// <summary>Cheap admissible bound: one move changes at most two squares (the source
    /// empties and the destination receives a piece), so a branch that still differs from
    /// the target in more than 2×remaining squares cannot reach it. This is pure pruning
    /// and never produces a continuity decision. It replaces the older "extra pieces only"
    /// count, which was too weak: every branch of a 4-ply search survived and the real
    /// 20261211-124804 run exhausted the 4096-node budget instead of proving the two-ply
    /// recapture.</summary>
    private static bool CanStillReach(char[,] board, char[,] observed, int remaining)
    {
        var differences = 0;
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (board[r, f] != observed[r, f] && ++differences > remaining * 2) return false;
        return true;
    }

    private static JieqiGame Clone(JieqiGame source) => JieqiLineSimulator.Clone(source);

    private static bool SameBoard(char[,] a, char[,] b)
    {
        for (var r = 0; r < 10; r++)
        for (var f = 0; f < 9; f++)
            if (a[r, f] != b[r, f]) return false;
        return true;
    }
}
