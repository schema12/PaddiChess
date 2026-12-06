using PaddiXiangqi.Core;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// Immutable projection of a live jieqi takeover session. The UI reads this instead of
/// reaching into <see cref="JieqiTakeoverSession"/> fields, so a page can be rendered
/// from a fixed fixture with no engine, capture or permission behind it.
/// </summary>
public sealed record JieqiTakeoverState(
    JieqiPhase Phase,
    string Status,
    bool ControllerRed,
    bool RedToMove,
    int TotalPly,
    int Ply,
    string CurrentFen,
    string BoardFen,
    string PoolText,
    string RedPoolText,
    string BlackPoolText,
    int RedDarkCount,
    int BlackDarkCount,
    string? LastCommitted,
    string? BestMove,
    string? TargetTitle,
    IReadOnlyList<string> MoveTokens,
    IReadOnlyList<JieqiSessionEvent> Events,
    bool CanStart,
    bool CanStop,
    bool CanCorrectTurn)
{
    /// <summary>An empty, disconnected projection used before any session exists.</summary>
    public static JieqiTakeoverState Idle { get; } = new(
        JieqiPhase.Idle, "", true, true, 0, 0, "", "", "-", "-", "-", 0, 0, null, null, null,
        [], [], false, false, false);
}

/// <summary>
/// Pure presentation model for the jieqi takeover page. It owns no controls, no engine
/// and no capture device: it converts a <see cref="JieqiTakeoverState"/> (or a test
/// fixture) into the strings and flags a view binds to. This is the seam that lets the
/// jieqi UI be developed and screenshotted without building a full session.
/// </summary>
public sealed class JieqiTakeoverViewModel
{
    private JieqiTakeoverState _snapshot = JieqiTakeoverState.Idle;

    public event Action? Changed;

    public JieqiTakeoverState Snapshot => _snapshot;

    public JieqiPhase Phase => _snapshot.Phase;
    public bool IsConnected => _snapshot.Phase is not (JieqiPhase.Idle or JieqiPhase.Finished);
    public bool IsRunning => _snapshot.Phase is JieqiPhase.Observing or JieqiPhase.Thinking or JieqiPhase.InputPending;
    public bool NeedsAttention => _snapshot.Phase is JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification;
    public bool CanStart => _snapshot.CanStart;
    public bool CanStop => _snapshot.CanStop;
    public bool CanCorrectTurn => _snapshot.CanCorrectTurn;

    /// <summary>Compact badge text, e.g. "观察中 · 揭棋".</summary>
    public string ConnectionText => _snapshot.Phase switch
    {
        JieqiPhase.Idle => "未连接",
        JieqiPhase.Connected => "已连接 · 揭棋",
        JieqiPhase.Observing => "观察中 · 揭棋",
        JieqiPhase.Thinking => "思考中 · 揭棋",
        JieqiPhase.InputPending => "落子待确认 · 揭棋",
        JieqiPhase.PausedAmbiguity => "已暂停 · 需核对局面",
        JieqiPhase.PausedVerification => "已暂停 · 需核对落子",
        JieqiPhase.Finished => "已结束 · 揭棋",
        _ => "未连接"
    };

    /// <summary>Who the takeover plays for, in the user's terms.</summary>
    public string SideText => _snapshot.ControllerRed ? "接管红方" : "接管黑方";

    public string TurnText => _snapshot.RedToMove ? "红方走棋" : "黑方走棋";

    public string ProgressText => $"{_snapshot.TotalPly} 手 · 第 {_snapshot.Ply} 步";

    public string DarkCountText => $"暗子 红{_snapshot.RedDarkCount}/黑{_snapshot.BlackDarkCount}";

    /// <summary>Per-side pool text; the whole-pool string is one token and is never split.</summary>
    public string PoolText => $"身份池 红 {_snapshot.RedPoolText} · 黑 {_snapshot.BlackPoolText}";

    public string StatusText => _snapshot.Status;

    public string TargetText => _snapshot.TargetTitle is { Length: > 0 } title ? $"目标窗口：{title}" : "未选择目标窗口";

    public string LastMoveText => _snapshot.LastCommitted is { Length: > 0 } move ? $"上一手 {move}" : "尚未落子";

    public IReadOnlyList<string> MoveTokens => _snapshot.MoveTokens;

    public IReadOnlyList<JieqiSessionEvent> Events => _snapshot.Events;

    public void Apply(JieqiTakeoverState snapshot)
    {
        _snapshot = snapshot;
        Changed?.Invoke();
    }

    /// <summary>Pulls a fresh projection out of a live session.</summary>
    public void Refresh(JieqiTakeoverSession session) => Apply(session.Project());

    /// <summary>
    /// Fixed projections used by previews and screenshot tests. They exercise the
    /// states the page must render without a capture device or an engine.
    /// </summary>
    public static class Fixtures
    {
        public const string MidGameFen =
            "2xakxxxx/4r4/1x5c1/x1x1x1x1p/9/2P6/X3X1X1X/1C5X1/9/XXXXKXXXX w R2A2C1P4N2B2r1a1c1p4n2b2 0 4";

        private static JieqiTakeoverState Build(JieqiPhase phase, string status, bool controllerRed,
            bool redToMove, string fen, string? lastCommitted = null, string? bestMove = null,
            bool canStart = false, bool canStop = false, bool canCorrectTurn = true)
        {
            var game = new JieqiGame();
            game.LoadFen(fen);
            var current = game.CurrentFen();
            return new JieqiTakeoverState(phase, status, controllerRed, redToMove,
                game.TotalPly, game.Ply, current, current.Split(' ')[0],
                game.Pool.Serialize(), game.Pool.SerializeSide(true), game.Pool.SerializeSide(false),
                JieqiGame.CountDark(game.Board, true), JieqiGame.CountDark(game.Board, false),
                lastCommitted, bestMove, "揭棋测试窗口", game.History.Select(m => m.Token).ToArray(),
                [], canStart, canStop, canCorrectTurn);
        }

        public static JieqiTakeoverState Connected { get; } = Build(JieqiPhase.Connected,
            "已连接：校对完成，可开始接管。", controllerRed: true, redToMove: true, MidGameFen,
            canStart: true);

        public static JieqiTakeoverState Observing { get; } = Build(JieqiPhase.Observing,
            "观察中：等待对方落子。", controllerRed: true, redToMove: false, MidGameFen,
            lastCommitted: "h2h5C", canStop: true);

        public static JieqiTakeoverState Thinking { get; } = Build(JieqiPhase.Thinking,
            "请求引擎搜索（R2A2C1P4N2B2 池）。", controllerRed: true, redToMove: true, MidGameFen,
            lastCommitted: "h2h5C", canStop: true);

        public static JieqiTakeoverState InputPending { get; } = Build(JieqiPhase.InputPending,
            "发送着法 b2b6，等待画面确认。", controllerRed: true, redToMove: true, MidGameFen,
            lastCommitted: "h2h5C", bestMove: "b2b6", canStop: true);

        public static JieqiTakeoverState PausedVerification { get; } = Build(JieqiPhase.PausedVerification,
            "已发送的着法长时间未得到棋盘确认，已暂停以避免重复点击。",
            controllerRed: true, redToMove: true, MidGameFen, lastCommitted: "h2h5C", canStop: true);

        public static JieqiTakeoverState ControllerBlack { get; } = Build(JieqiPhase.Observing,
            "观察中：等待对方落子。", controllerRed: false, redToMove: true, MidGameFen,
            lastCommitted: "a3a4P", canStop: true);
    }
}
