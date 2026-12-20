using PaddiXiangqi.Core;

namespace PaddiXiangqi.Sessions;

/// <summary>
/// Immutable projection of a live jieqi takeover session. The UI reads this instead of
/// reaching into <see cref="JieqiTakeoverSession"/> fields, so a page can be rendered
/// from a fixed fixture with no engine, capture or permission behind it.
/// <para>
/// <see cref="StartFen"/> plus <see cref="MoveTokens"/> is the engine's own replay
/// input; <see cref="CurrentFen"/> is the resulting position. Carrying both lets a
/// view rebuild a board whose history matches its move list instead of loading a
/// bare FEN and losing the line.
/// </para>
/// </summary>
public sealed record JieqiTakeoverState(
    JieqiPhase Phase,
    string Status,
    bool ControllerRed,
    bool RedToMove,
    int TotalPly,
    int Ply,
    string StartFen,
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
    bool CanCorrectTurn,
    bool SideToMoveProven = true,
    /// <summary>An uncertain/awaiting input ticket for the current root can be re-sent only
    /// by an explicit human decision; the page shows the button for that decision.</summary>
    bool CanResendPending = false)
{
    /// <summary>An empty, disconnected projection used before any session exists.</summary>
    public static JieqiTakeoverState Idle { get; } = new(
        JieqiPhase.Idle, "", true, true, 0, 0, "", "", "", "-", "-", "-", 0, 0, null, null, null,
        [], [], false, false, false, true);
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
    /// <summary>Whether this pause is waiting on a person to name a dark piece in place.
    /// The page uses it to point at the candidate panel instead of a re-locate that would
    /// read the same unreadable square again.</summary>
    public bool HasCandidateCells { get; set; }
    public bool CanStop => _snapshot.CanStop;
    public bool CanCorrectTurn => _snapshot.CanCorrectTurn;
    /// <summary>Whether the current side-to-move was proven by history/opening; false when
    /// the user must confirm it (a mid-game current-board root).</summary>
    public bool SideToMoveProven => _snapshot.SideToMoveProven;
    /// <summary>Whether the page may offer the human-authorized resend of an unconfirmed move.</summary>
    public bool CanResendPending => _snapshot.CanResendPending && !IsRunning;
    /// <summary>Calibration is a separate capability from stopping the loop: every connected
    /// state, including both paused ones, must be able to open the in-page editor.</summary>
    public bool CanEnterCalibration => IsConnected && _snapshot.Phase is
        JieqiPhase.Connected or JieqiPhase.Observing or JieqiPhase.Thinking or
        JieqiPhase.InputPending or JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification;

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
    ///
    /// Positions are built by replaying real tokens from the standard start rather
    /// than loading a mid-game FEN, so the move list, last move, pool and board stay
    /// mutually consistent. A fixture claiming "last move h2h5C" while listing no
    /// confirmed moves would hide exactly the inconsistency this page must expose.
    /// </summary>
    public static class Fixtures
    {
        /// <summary>A three-ply opening: two red reveals and one black reveal.</summary>
        private static readonly string[] Opening = ["a3a4P", "a6a5p", "b2b6C"];

        /// <summary>Opening plus a black pawn push and a red cannon slide.</summary>
        private static readonly string[] Extended = ["a3a4P", "a6a5p", "b2b6C", "c6c5p", "h2h6C"];

        private static JieqiGame Replay(params string[] tokens)
        {
            var game = new JieqiGame();
            foreach (var token in tokens)
                if (!game.TryMoveToken(token, out _))
                    throw new InvalidOperationException($"Fixture token {token} is not legal from the start.");
            return game;
        }

        private static JieqiTakeoverState Build(JieqiPhase phase, string status, bool controllerRed,
            JieqiGame game, string? bestMove = null,
            bool canStart = false, bool canStop = false, bool canCorrectTurn = true)
            => new(phase, status, controllerRed, game.RedToMove, game.TotalPly, game.Ply,
                game.StartFen, game.CurrentFen(), game.CurrentFen().Split(' ')[0],
                game.Pool.Serialize(), game.Pool.SerializeSide(true), game.Pool.SerializeSide(false),
                JieqiGame.CountDark(game.Board, true), JieqiGame.CountDark(game.Board, false),
                game.LastMove?.Token, bestMove, "揭棋测试窗口",
                game.History.Select(m => m.Token).ToArray(), [],
                canStart, canStop, canCorrectTurn);

        public static JieqiTakeoverState Connected { get; } = Build(JieqiPhase.Connected,
            "已连接：校对完成，可开始接管。", controllerRed: true, Replay(Opening), canStart: true);

        public static JieqiTakeoverState Observing { get; } = Build(JieqiPhase.Observing,
            "观察中：等待对方落子。", controllerRed: true, Replay(Extended), canStop: true);

        public static JieqiTakeoverState Thinking { get; } = Build(JieqiPhase.Thinking,
            "请求引擎搜索。", controllerRed: true, Replay(Opening), canStop: true);

        public static JieqiTakeoverState InputPending { get; } = Build(JieqiPhase.InputPending,
            "发送着法 d6d5，等待画面确认。", controllerRed: true, Replay(Opening),
            bestMove: "d6d5", canStop: true);

        public static JieqiTakeoverState PausedVerification { get; } = Build(JieqiPhase.PausedVerification,
            "已发送的着法长时间未得到棋盘确认，已暂停以避免重复点击。",
            controllerRed: true, Replay(Opening), canStop: true);

        public static JieqiTakeoverState ControllerBlack { get; } = Build(JieqiPhase.Observing,
            "观察中：等待对方落子。", controllerRed: false, Replay(Opening), canStop: true);
    }
}

/// <summary>One identity the player can choose for an unresolved cell. Probabilities are
/// the model's own numbers; a candidate the pool cannot supply is shown but disabled with
/// the reason, never silently removed.</summary>
public sealed record JieqiCandidateOption(
    char Identity, string Label, double ModelProbability, bool PoolAvailable, string? DisabledReason);

/// <summary>All unresolved cells of one failed read, each with the model Top1/Top2, the
/// OCR result and the options the player may confirm. Confirming is a manual identity
/// decision; it never rewrites the model's own confidence.</summary>
public sealed record JieqiCandidateCell(
    string Uci, string Label, IReadOnlyList<JieqiCandidateOption> Options,
    string OcrText, double OcrConfidence, string? Note);

/// <summary>The candidate set shown beside the live board while a read is unresolved.
/// <see cref="Version"/> is the MoveStepId the set belongs to, so a state refresh of the
/// SAME unresolved step keeps the player's picks instead of clearing them.</summary>
public sealed record JieqiCandidateSet(IReadOnlyList<JieqiCandidateCell> Cells, int Version = 0)
{
    public static JieqiCandidateSet Empty { get; } = new([]);
}
