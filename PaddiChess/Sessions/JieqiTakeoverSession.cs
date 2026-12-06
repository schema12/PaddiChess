using System.Diagnostics;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Sessions;

public enum JieqiPhase
{
    Idle,
    Connected,
    Observing,
    Thinking,
    InputPending,
    PausedAmbiguity,
    PausedVerification,
    Finished
}

/// <summary>
/// One externally confirmed jieqi event for the takeover record.
/// </summary>
public sealed record JieqiSessionEvent(DateTime Time, string Kind, string Detail);

/// <summary>
/// Drives the jieqi external takeover loop: observe the target window, reconcile the
/// player-known <see cref="JieqiGame"/>, ask the AB-JChess engine for a move on the
/// controller's turn, submit it through the platform input, and confirm what actually
/// happened with a full recognition read before continuing. Every uncertain step pauses
/// instead of guessing; a dark move's revealed identity always comes from the screen.
/// </summary>

public sealed class JieqiTakeoverSession : IAsyncDisposable
{
    private readonly IExternalDesktop _desktop;
    private readonly IJieqiEngine _engine;
    private readonly JieqiHistoryStore? _history;
    private readonly object _gate = new();
    private readonly ExternalMoveConfirmation _moves = new();
    private readonly ExternalInputRetry _inputRetry = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<CapturedPixels, CancellationToken, Task<JieqiRead>> _read;
    private JieqiGame _game = new();
    private JieqiBoardTracker? _tracker;
    private BoardCalibration? _calibration;
    private ExternalWindow? _target;
    private BoardObservation? _lastStable;
    private ExternalFrame? _lastFrame;
    private string? _pendingBaseMove;
    private DateTime _pendingSince;
    private Square _pendingFrom;
    private BoardObservation? _pendingFrame;
    private bool _terminalConfirmed;
    private EngineSettings _settings = new(20, 1, 64, 3, 40);
    private bool _controllerRed = true;
    private CancellationTokenSource? _loopCts;

    public JieqiPhase Phase { get; private set; } = JieqiPhase.Idle;
    public string Status { get; private set; } = "";
    public string? BestMove { get; private set; }
    public string? LastCommitted { get; private set; }
    public IReadOnlyList<JieqiSessionEvent> Events => _events;
    private readonly List<JieqiSessionEvent> _events = [];
    public JieqiGame Game => _game;
    public bool ControllerRed => _controllerRed;
    public BoardCalibration? Calibration => _calibration;
    public ExternalWindow? Target => _target;

    public event Action<JieqiPhase, string>? PhaseChanged;
    public event Action? StateChanged;

    public JieqiTakeoverSession(IExternalDesktop desktop, IJieqiEngine engine,
        Func<CapturedPixels, CancellationToken, Task<JieqiRead>>? fullReader = null,
        bool useV2Model = false, bool rescueDarks = false, bool useWeb16Model = false,
        JieqiHistoryStore? history = null)
    {
        _desktop = desktop;
        _engine = engine;
        _history = history;
        // Model precedence is explicit: Web16 > V2 > ordinary. Enabling one mode
        // never silently changes the behaviour of the other two.
        _read = fullReader ?? ((pixels, ct) => useWeb16Model
            ? JieqiBoardClassifier.ReadWeb16Async(pixels, _calibration!, detectOrientation: false, ct)
            : useV2Model
                ? JieqiBoardClassifier.ReadV2Async(pixels, _calibration!, false, rescueDarks, ct)
                : JieqiBoardClassifier.ReadAsync(pixels, _calibration!, false, ct));
    }

    private void SetPhase(JieqiPhase phase, string status)
    {
        Phase = phase;
        Status = status;
        Log(phase.ToString(), status);
        PhaseChanged?.Invoke(phase, status);
        StateChanged?.Invoke();
    }

    private void Log(string kind, string detail)
    {
        lock (_gate) _events.Add(new JieqiSessionEvent(DateTime.Now, kind, detail));
        // Persist each event with the player-known FEN. The store writes off the game
        // loop and is independent of the ordinary history store, whose FEN semantics
        // cannot express an identity pool.
        _history?.AppendAsync(new JieqiHistoryEvent(
            DateTimeOffset.Now, kind, detail, _game.Ply, _game.CurrentFen(), _game.LastMove?.Token));
    }

    /// <summary>
    /// Reads the connected board once and installs the player-known state. The caller
    /// supplies the user-confirmed identity pool (already reconciled with on-board
    /// revealed counts and the capture editor) and who moves next.
    /// When <paramref name="correctedFen"/> is supplied (from the review window), the
    /// user-corrected board is authoritative: it replaces the fresh recognition result
    /// so manual fixes such as the revealed king/general are not discarded.
    /// </summary>
    public async Task<JieqiRead> ConnectAsync(ExternalWindow target, BoardCalibration calibration,
        bool controllerRed, bool redToMove, JieqiIdentityPool pool, EngineSettings settings, CancellationToken ct,
        string? correctedFen = null)
    {
        _target = target;
        _calibration = calibration;
        _controllerRed = controllerRed;
        _settings = settings;
        var frame = await _desktop.CaptureAsync(target, ct).ConfigureAwait(false);
        var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
        var read = await _read(pixels, ct).ConfigureAwait(false);

        // The review window already produced a user-confirmed board. Adopt it instead of
        // re-using the raw recognition, which may still be missing the revealed K/k.
        if (correctedFen is not null)
        {
            var correctedBoardField = correctedFen.Split(' ')[0];
            var correctedBoard = new JieqiRead(correctedBoardField, [], 0, null, [], new double[90], false).ToBoard();
            if (JieqiBoardClassifier.ValidateBoard(correctedBoard) is { } correctedProblem)
                throw new InvalidOperationException($"校对后的揭棋局面无效：{correctedProblem}");
            read = read with { BoardFen = correctedBoardField, Problem = null };
        }

        if (read.Problem is not null)
            throw new InvalidOperationException($"识别的揭棋局面无效：{read.Problem}（请在校对窗口修正后重试）");

        var board = read.ToBoard();
        _game = new JieqiGame();
        var darkCounts = (JieqiGame.CountDark(board, true), JieqiGame.CountDark(board, false));
        foreach (var red in new[] { true, false })
            if (pool.Total(red) < (red ? darkCounts.Item1 : darkCounts.Item2))
                throw new InvalidOperationException("身份池总数少于棋盘上的暗子数量，请先在校对界面补正。");
        var fen = $"{JieqiBoardClassifier.BoardFen(board)} {(redToMove ? 'w' : 'b')} {pool.Serialize()} 0 1";
        _game.LoadFen(fen);
        _lastStable = BoardObservation.Read(frame, calibration);
        _tracker = new JieqiBoardTracker(_lastStable, _game);
        _pendingBaseMove = null;
        SetPhase(JieqiPhase.Connected, $"已连接：暗子 红{darkCounts.Item1}/黑{darkCounts.Item2}，待确认格 {read.Uncertain.Count}");
        return read;
    }

    /// <summary>Applies a user correction from the setup/manual editor and rebuilds the tracker.</summary>
    public void AdoptCorrectedState(string jieqiFen, bool redToMove, BoardObservation frame)
    {
        _game.LoadFen(jieqiFen);
        _lastStable = frame;
        _tracker = new JieqiBoardTracker(frame, _game);
        _pendingBaseMove = null;
        Log("correct", $"采用人工局面 {jieqiFen}");
        StateChanged?.Invoke();
    }

    /// <summary>
    /// Override the side to move after connecting. The ordinary-chess "轮到红方/黑方"
    /// buttons never affected the jieqi game (they bail out on !_externalLinked), so a
    /// wrong turn from the review window left the takeover loop waiting forever.
    /// The correction keeps the confirmed move history: <see cref="JieqiGame.TrySetSideToMove"/>
    /// re-derives the line from the flipped start and refuses when the replay would no
    /// longer be legal, instead of silently clearing history or leaving an
    /// unreplayable token list for the engine.
    /// </summary>
    public bool SetTurn(bool redToMove)
    {
        if (_lastStable is null || _calibration is null) return false;
        if (!_game.TrySetSideToMove(redToMove, out var problem))
        {
            SetPhase(JieqiPhase.PausedVerification, problem!);
            return false;
        }
        _tracker = new JieqiBoardTracker(_lastStable, _game);
        _pendingBaseMove = null;
        SetPhase(JieqiPhase.Observing, redToMove ? "轮到红方" : "轮到黑方");
        Log("turn", redToMove ? "轮到红方" : "轮到黑方");
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// Change which side the takeover controls after connecting. The main-window
    /// "接管" selector only updated ordinary-chess state; the jieqi session kept the
    /// side chosen in the review window, so a mismatch left StepAsync waiting forever.
    /// </summary>
    public void SetControllerSide(bool controllerRed)
    {
        _controllerRed = controllerRed;
        SetPhase(JieqiPhase.Observing, controllerRed ? "接管红方" : "接管黑方");
        Log("side", controllerRed ? "接管红方" : "接管黑方");
        StateChanged?.Invoke();
    }

    /// <summary>Runs the takeover loop until cancelled or the game ends.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (_tracker is null) throw new InvalidOperationException("尚未连接棋盘。");
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await PrepareEngineAsync(_loopCts.Token).ConfigureAwait(false);
            SetPhase(JieqiPhase.Observing, "开始观察");
            while (!_loopCts.IsCancellationRequested)
            {
                var step = await StepAsync(_loopCts.Token).ConfigureAwait(false);
                if (step == StepResult.Paused || step == StepResult.Finished) break;
                if (step == StepResult.WaitForFrame)
                    await Task.Delay(80, _loopCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { SetPhase(Phase == JieqiPhase.Idle ? Phase : JieqiPhase.PausedVerification, "已停止观察"); }
        catch (Exception ex)
        {
            SetPhase(JieqiPhase.PausedVerification, $"接管中断：{ex.Message}");
        }
    }

    public void Stop()
    {
        try { _loopCts?.Cancel(); } catch { }
    }

    private enum StepResult { WaitForFrame, Progressed, Paused, Finished }

    private async Task<StepResult> StepAsync(CancellationToken ct)
    {
        // A submitted move must be observed on the board; when it never appears, pause
        // instead of blindly resending clicks.
        if (_pendingBaseMove is not null && DateTime.Now - _pendingSince > TimeSpan.FromSeconds(20))
        {
            SetPhase(JieqiPhase.PausedVerification, "已发送的着法长时间未得到棋盘确认，已暂停以避免重复点击。");
            return StepResult.Paused;
        }
        var frame = await _desktop.CaptureAsync(_target!, ct).ConfigureAwait(false);
        // A backing-scale change is invisible to the board; a real resize moves the
        // grid and must be re-located. The ordinary path does this on every frame.
        BoardCalibration? rebased = null;
        if (_lastFrame is not null &&
            !ExternalCaptureGeometry.TryRebaseCalibration(_lastFrame, frame, _calibration!, out rebased))
        {
            SetPhase(JieqiPhase.PausedAmbiguity, "目标窗口尺寸发生变化，请重新定位后再继续接管。");
            return StepResult.Paused;
        }
        else if (_lastFrame is not null && !ReferenceEquals(rebased, _calibration))
        {
            _calibration = rebased;
            _lastStable = null;
            _tracker = null;
            SetPhase(JieqiPhase.PausedAmbiguity, "截图倍率变化，已按比例重标定；请确认画面后继续。");
            return StepResult.Paused;
        }
        _lastFrame = frame;
        var observation = BoardObservation.Read(frame, _calibration!);
        var game = _game;

        bool needsVerify = false;
        if (_pendingBaseMove is not null)
        {
            // A click that did not register leaves the source selected. That is the
            // one condition under which resending ONLY the destination is safe, and
            // it must be paired with an independent full read of the unchanged board.
            needsVerify = _inputRetry.ObserveUnchanged(_clock.Elapsed) &&
                ExternalInputRetry.HasSelectionEvidence(
                    _pendingFrame ?? observation, observation, _pendingFrom);
            if (needsVerify)
            {
                var retryPixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
                var retryRead = await _read(retryPixels, ct).ConfigureAwait(false);
                var retryMatch = _tracker!.MatchRecognizedPosition(retryRead, game, observation, _pendingBaseMove);
                if (!retryMatch.Recognized || retryMatch.Moves.Count != 0)
                    needsVerify = false; // something changed; do not retry blindly
            }
        }

        // 1. Reconcile the board with the player-known state. A matched change needs two
        //    settled observations before anything is committed (animation protection).
        var match = _tracker!.Match(observation, game, _pendingBaseMove);
        if (match.Recognized && match.Moves.Count > 0)
        {
            if (!_moves.Observe(match, observation, _clock.Elapsed, _pendingBaseMove))
                return StepResult.WaitForFrame;
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            var read = await _read(pixels, ct).ConfigureAwait(false);
            var position = _tracker.MatchRecognizedPosition(read, game, observation, _pendingBaseMove);
            if (!position.Recognized)
            {
                _moves.Reset();
                // Surface the concrete reason (base FEN / read FEN / changed cells /
                // candidate count), not just "cannot confirm", in both the event log
                // and the visible status so a field failure is diagnosable.
                var reason = $"走棋变化无法确认：{position.Message}";
                Log("match-failed", reason + " | " + position.Diagnostics);
                SetPhase(JieqiPhase.PausedAmbiguity, reason + Environment.NewLine + position.Diagnostics);
                return StepResult.Paused;
            }
            var move = position.Moves[0];
            if (_pendingBaseMove is not null)
            {
                // Only our own submitted move may complete a pending input.
                if (move.From.Uci + move.To.Uci != _pendingBaseMove)
                {
                    _moves.Reset();
                    SetPhase(JieqiPhase.PausedVerification, "待确认输入期间出现了其他变化，请人工核对棋盘。");
                    return StepResult.Paused;
                }
            }
            else if (game.RedToMove == _controllerRed)
            {
                _moves.Reset();
                SetPhase(JieqiPhase.PausedVerification, "轮到接管方时检测到外部落子，请人工核对棋盘。");
                return StepResult.Paused;
            }
            var captured = game.Board[move.To.Rank, move.To.File];
            // A jieqi move may reveal the mover and/or a captured dark piece; both
            // identities come from the recognition read, never from ordinary-chess
            // rule validation. TryMove re-checks them against the jieqi pool.
            if (!game.TryMove(move.From, move.To,
                    move.RevealedIdentity == '\0' ? null : move.RevealedIdentity,
                    move.CapturedIdentity == '\0' ? null : move.CapturedIdentity, out var committed))
            {
                _moves.Reset();
                SetPhase(JieqiPhase.PausedVerification, $"合法变化提交失败：{move.Token}");
                return StepResult.Paused;
            }
            var problem = game.ValidateIdentityBookkeeping();
            if (problem is not null)
            {
                _moves.Reset();
                SetPhase(JieqiPhase.PausedAmbiguity, $"揭棋身份池不一致：{problem}");
                return StepResult.Paused;
            }
            _tracker.Accept(observation, game);
            _lastStable = observation;
            _pendingBaseMove = null;
            _inputRetry.Invalidate();
            _moves.Reset();
            LastCommitted = committed.Token;
            Log("confirmed", committed.Token + $" | fen={game.CurrentFen()} | totalPly={game.TotalPly} | " +
                $"trackerAccepted=true | pendingCleared={_pendingBaseMove is null}");
            var reveal = committed.RevealedIdentity == '\0' ? "" : $" 揭示 {committed.RevealedIdentity}";
            var capture = captured == '\0' ? "" : JieqiGame.IsDark(captured)
                ? " 吃未知暗子" : $" 吃 {captured}";
            SetPhase(JieqiPhase.Observing, $"已确认 {committed.Token}{reveal}{capture}");
            return StepResult.Progressed;
        }
        if (!match.Recognized)
        {
            // The change is not (yet) explainable by a legal continuation; keep observing.
            return StepResult.WaitForFrame;
        }

        // 1b. The board did not move after our submission. Retry ONLY the destination
        // of the same move, after an independent read and a visible selection cue.
        if (_pendingBaseMove is not null && needsVerify && _desktop.CanCompleteSelectedMove)
        {
            var endSquare = Square.TryParseUci(_pendingBaseMove[2..], out var retryTo) ? retryTo : default;
            var fromPixel = _calibration!.Point(_pendingFrom);
            var toPixel = _calibration.Point(endSquare);
            var (x, y) = ExternalCaptureGeometry.ToWindowPoint(toPixel.X, toPixel.Y,
                observation.Width, observation.Height, _target!);
            _inputRetry.Submitted(_clock.Elapsed, retry: true);
            await _desktop.CompleteSelectedMoveAsync(_target!, x, y, x, y, ct).ConfigureAwait(false);
            Log("input-retry", $"{_pendingBaseMove} 终点补发 {_inputRetry.Retries}/{ExternalInputRetry.MaximumRetries}");
            _pendingFrame = observation;
            SetPhase(JieqiPhase.InputPending, $"目标未响应，补发终点 {_inputRetry.Retries}/{ExternalInputRetry.MaximumRetries}");
            return StepResult.Progressed;
        }

        // 2. Nothing observed: when it is the controller's turn, decide and play.
        if (game.RedToMove != _controllerRed)
            return StepResult.WaitForFrame; // waiting for the opponent
        if (game.Result != GameResult.Ongoing)
        {
            // The engine is the authority on jieqi terminal rules (chase/repetition
            // are not in the local core). Ask it once for a move before declaring the
            // game over: a "0000" answer is the independent confirmation.
            if (!_terminalConfirmed)
            {
                _terminalConfirmed = true;
                SetPhase(JieqiPhase.Thinking, "对局可能结束，请求引擎终局确认");
                var terminal = await _engine.SearchAsync(game.CurrentFen(), game.UciMoveList, _settings, null, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(terminal.BestMove) && terminal.BestMove != "0000")
                {
                    _terminalConfirmed = false;
                    return StepResult.Progressed; // engine still sees a move; continue
                }
            }
            SetPhase(JieqiPhase.Finished, $"对局结束：{game.Result}");
            return StepResult.Finished;
        }

        SetPhase(JieqiPhase.Thinking, $"请求引擎搜索（{game.CurrentFen().Split(' ')[2]} 池）");
        var decision = await _engine.SearchAsync(game.CurrentFen(), game.UciMoveList, _settings, null, ct).ConfigureAwait(false);
        BestMove = decision.BestMove;
        if (string.IsNullOrEmpty(decision.BestMove) || decision.BestMove == "0000")
        {
            SetPhase(JieqiPhase.Finished, "引擎没有可用着法（对局可能已结束）");
            return StepResult.Finished;
        }
        if (decision.BestMove.Length != 4 ||
            !Square.TryParseUci(decision.BestMove[..2], out var from) ||
            !Square.TryParseUci(decision.BestMove[2..], out var to) ||
            !game.IsMoveReachable(from, to))
        {
            SetPhase(JieqiPhase.PausedVerification, $"引擎着法与当前揭棋局面不符：{decision.BestMove}");
            return StepResult.Paused;
        }

        // Send-before re-verification: take a fresh frame and require the board to still
        // match the confirmed state AND an independent full read before clicking.
        var verifyFrame = await _desktop.CaptureAsync(_target!, ct).ConfigureAwait(false);
        var verifyObservation = BoardObservation.Read(verifyFrame, _calibration!);
        if (_lastStable is not null && !verifyObservation.StableWith(_lastStable))
        {
            SetPhase(JieqiPhase.Observing, "落子前画面仍在变化，延后发送");
            return StepResult.WaitForFrame;
        }
        var verifyPixels = verifyFrame.Pixels ?? CapturedPixels.DecodePng(verifyFrame.Png);
        var verifyRead = await _read(verifyPixels, ct).ConfigureAwait(false);
        var verifyMatch = _tracker!.MatchRecognizedPosition(verifyRead, game, verifyObservation);
        if (!verifyMatch.Recognized || verifyMatch.Moves.Count != 0)
        {
            SetPhase(JieqiPhase.PausedVerification, "落子前独立身份核验未通过，已拦截本次输入。");
            return StepResult.WaitForFrame;
        }
        var aPixel = _calibration!.Point(from);
        var bPixel = _calibration.Point(to);
        // Screenshot pixels are not window points: Retina/backing scales differ.
        var (aX, aY) = ExternalCaptureGeometry.ToWindowPoint(aPixel.X, aPixel.Y,
            verifyObservation.Width, verifyObservation.Height, _target!);
        var (bX, bY) = ExternalCaptureGeometry.ToWindowPoint(bPixel.X, bPixel.Y,
            verifyObservation.Width, verifyObservation.Height, _target!);
        SetPhase(JieqiPhase.InputPending, $"发送着法 {decision.BestMove}");
        Log("input", $"{decision.BestMove} @({aPixel.X:F0},{aPixel.Y:F0})->({bPixel.X:F0},{bPixel.Y:F0}) " +
            $"| fen={game.CurrentFen()} | totalPly={game.TotalPly} | history={game.UciMoveList}");
        await _desktop.MoveAsync(_target!, aX, aY, bX, bY, ct).ConfigureAwait(false);
        _pendingBaseMove = decision.BestMove;
        _pendingFrom = from;
        _pendingFrame = verifyObservation;
        _pendingSince = DateTime.Now;
        _inputRetry.Submitted(_clock.Elapsed);
        _moves.Reset();
        return StepResult.Progressed;
    }

    /// <summary>Watches a pending input; if the board never confirms it, pause instead of resending.</summary>
    public string CheckPendingTimeout(TimeSpan limit) =>
        _pendingBaseMove is not null && DateTime.Now - _pendingSince > limit
            ? "已发送的着法长时间未得到棋盘确认，已暂停以避免重复点击。"
            : "";

    private async Task PrepareEngineAsync(CancellationToken ct)
    {
        try { await _engine.PrepareAsync(_settings, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is FileNotFoundException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"{ex.Message} 揭棋模式使用 AB-JChess 引擎，可在设置中指定其程序与权重路径。");
        }
    }

    /// <summary>Serializable snapshot for save/restore across app restarts.</summary>
    public JieqiSessionSnapshot? Snapshot() => _calibration is null || _target is null ? null : new(
        _game.StartFen, _game.UciMoveList, _controllerRed, _calibration with { },
        _target.Id, _target.Title, _settings, LastCommitted);

    /// <summary>
    /// UI projection: everything the jieqi page needs to render, with no controls,
    /// engine handle or capture device attached. The view binds to this instead of
    /// reading session fields directly.
    /// </summary>
    public JieqiTakeoverState Project() => new(
        Phase, Status, _controllerRed, _game.RedToMove, _game.TotalPly, _game.Ply,
        _game.StartFen, _game.CurrentFen(), _game.CurrentFen().Split(' ')[0], _game.Pool.Serialize(),
        _game.Pool.SerializeSide(true), _game.Pool.SerializeSide(false),
        JieqiGame.CountDark(_game.Board, true), JieqiGame.CountDark(_game.Board, false),
        LastCommitted, BestMove, _target?.Title,
        _game.History.Select(m => m.Token).ToArray(), _events.ToArray(),
        CanStart: _tracker is not null && Phase is JieqiPhase.Connected or JieqiPhase.Finished,
        CanStop: Phase is JieqiPhase.Observing or JieqiPhase.Thinking or JieqiPhase.InputPending,
        CanCorrectTurn: _tracker is not null);

    public async ValueTask DisposeAsync()
    {
        Stop();
        if (_history is not null) await _history.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record JieqiSessionSnapshot(
    string StartFen, string MoveTokens, bool ControllerRed, BoardCalibration Calibration,
    long WindowId, string WindowTitle, EngineSettings Settings, string? LastCommitted);
