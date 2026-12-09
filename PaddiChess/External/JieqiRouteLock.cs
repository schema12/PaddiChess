using PaddiXiangqi.Core;

namespace PaddiXiangqi.External;

/// <summary>
/// One move the screen has confirmed as a ROUTE: this piece left <see cref="From"/> and
/// arrived on <see cref="To"/>. A route is a statement about geometry, not about identity.
/// <para>
/// Once a route is locked nothing may reopen it — not a poor model score, not an unreadable
/// reveal, not a second square that could also have been the source. What stays open is only
/// the identity a face-down mover turned up with, which is a different question with its own
/// evidence (the screen, the glyph OCR, the player).
/// </para>
/// <para>
/// <see cref="GameVersion"/> binds the lock to the exact confirmed position it was made
/// against. A lock describes one move from one position; when the game moves on it is stale
/// and must be discarded rather than reinterpreted against the new position.
/// </para>
/// </summary>
public sealed record JieqiRouteLock(
    Square From,
    Square To,
    bool MoverWasDark,
    bool MoverRed,
    char MoverRole,
    string GameVersion,
    string Source)
{
    /// <summary>The four-character base move, without any identity suffix.</summary>
    public string Move => From.Uci + To.Uci;

    /// <summary>Whether this lock is the given route.</summary>
    public bool Covers(Square from, Square to) => From == from && To == to;

    /// <summary>What the route means for the player, for logs and the candidate panel.</summary>
    public string Describe => MoverWasDark
        ? $"{From.Uci}{To.Uci}：{MoverRole} 角色的{(MoverRed ? "红" : "黑")}方暗子，翻开的身份待确认"
        : $"{From.Uci}{To.Uci}：{(MoverRed ? "红" : "黑")}方{MoverRole}，身份沿用已确认局面";
}

/// <summary>
/// Establishes a <see cref="JieqiRouteLock"/> from the two pieces of evidence the web client
/// actually provides: the last-move origin marker, and the pixel difference between the
/// confirmed frame and the current one. Neither is sufficient alone — the marker can be
/// stale or wrong, and a single changed cell cannot say which square the piece came from.
/// <para>
/// The lock is deliberately conservative. Anything it cannot explain (a second changed cell,
/// an unsettled picture, a route the mover's role cannot walk) leaves it unestablished, and
/// the caller keeps observing or falls back to the ordinary whole-board path. A false
/// negative costs one more frame; a false positive would record a move that never happened.
/// </para>
/// </summary>
public static class JieqiRouteLocker
{
    /// <summary>A cell the move must have changed on screen to count as evidence.</summary>
    public const double ChangedCell = .03;

    /// <summary>Every other cell must stay at most this far from the confirmed frame.</summary>
    public const double UnchangedCell = .05;

    public static (JieqiRouteLock? Lock, string Reason) TryLock(
        JieqiGame game, BoardObservation confirmed, BoardObservation frame,
        Square? marker, Square? ignore, bool settled, string gameVersion)
    {
        if (!settled) return (null, "画面尚未稳定");
        if (marker is not { } from) return (null, "没有可信的起点标记");
        if (!from.IsValid) return (null, "起点标记不在棋盘内");
        if (frame.Width != confirmed.Width || frame.Height != confirmed.Height)
            return (null, "截图尺寸改变");

        var piece = game.Board[from.Rank, from.File];
        if (piece == '\0') return (null, $"标记格 {from.Uci} 上没有棋子");
        if (JieqiGame.IsRed(piece) != game.RedToMove)
            return (null, $"标记格 {from.Uci} 的棋子不属于行棋方");

        var fromIndex = from.Rank * 9 + from.File;
        if (BoardObservation.Distance(confirmed.Cells[fromIndex], frame.Cells[fromIndex]) <= ChangedCell)
            return (null, $"标记格 {from.Uci} 没有变化");

        // The destination is the one OTHER cell the move explains. A marker ring leaving the
        // square of the previous move is expected and is excluded by the caller.
        var moved = new List<Square>(2);
        var unexplained = new List<Square>();
        for (var i = 0; i < 90; i++)
        {
            if (i == fromIndex) continue;
            var square = new Square(i % 9, i / 9);
            if (ignore == square) continue;
            var distance = BoardObservation.Distance(confirmed.Cells[i], frame.Cells[i]);
            if (distance > ChangedCell) moved.Add(square);
            else if (distance > UnchangedCell) unexplained.Add(square);
        }
        if (unexplained.Count > 0)
            return (null, $"还有 {unexplained.Count} 个格子有无法解释的变化（{JieqiBoardTracker.Describe(unexplained)}）");
        if (moved.Count == 0) return (null, "还没有出现落点变化");
        if (moved.Count > 1)
            return (null, $"有 {moved.Count} 个格子同时变化，无法唯一确定落点");

        var to = moved[0];
        if (!game.IsMoveReachable(from, to))
        {
            var role = JieqiGame.ApparentType(game.Board, from);
            return (null, $"{from.Uci}{to.Uci} 不符合{(role == '\0' ? "该棋子" : $" {role} ")}的行棋规则");
        }

        return (new JieqiRouteLock(from, to, JieqiGame.IsDark(piece), JieqiGame.IsRed(piece),
            JieqiGame.ApparentType(game.Board, from), gameVersion, "起点标记 + 像素变化"), "");
    }
}
