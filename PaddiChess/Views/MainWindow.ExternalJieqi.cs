using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Services;
using PaddiXiangqi.ViewModels;

namespace PaddiXiangqi.Views;

/// <summary>
/// Jieqi bridge for the takeover workspace.
///
/// This is the ONLY place where the jieqi flow touches MainWindow. It owns a
/// jieqi session, its engine and its cancellation/task, and delegates all UI to
/// <see cref="JieqiTakeoverView"/>.
/// </summary>
public partial class MainWindow
{
    private JieqiTakeoverSession? _jieqiSession;
    private JieqiEngineClient? _jieqiEngine;
    private JieqiHistoryStore? _jieqiHistory;
    private JieqiSampleStore? _jieqiSamples;
    private Task? _jieqiTask;
    private CancellationTokenSource? _jieqiCancellation;
    private bool _jieqiRunning;

    private sealed record JieqiSessionPersistence(
        long WindowId, string WindowTitle, bool ControllerRed, int ThinkSeconds,
        JieqiCaptureState RedCaptures, JieqiCaptureState BlackCaptures,
        string StartFen, string MoveTokens, string Pool, DateTime SavedAt);

    private static string PersistencePath(long windowId) =>
        Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-session-{windowId}.json");

    /// <summary>The logical baseline file is separate from the session persistence: it must
    /// survive an interruption even when the setup result does not, and it must be readable
    /// before a new session exists.</summary>
    private static string BaselinePath(long windowId) =>
        Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-baseline-{windowId}.json");

    private static void SaveJieqiBaseline(long windowId, JieqiLogicalBaseline baseline)
    {
        // Atomic write: crash mid-save leaves either the old committed baseline or the new
        // one, never a truncated file that could be mixed with another root generation.
        var path = BaselinePath(windowId);
        var temporary = path + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(baseline));
            File.Move(temporary, path, overwrite: true);
        }
        catch (IOException) { try { File.Delete(temporary); } catch { } }
        catch (UnauthorizedAccessException) { try { File.Delete(temporary); } catch { } }
    }

    private static JieqiLogicalBaseline? LoadJieqiBaseline(long windowId)
    {
        if (windowId == 0) return null;
        try
        {
            var path = BaselinePath(windowId);
            return File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<JieqiLogicalBaseline>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void ClearJieqiBaseline(long windowId)
    {
        try { File.Delete(BaselinePath(windowId)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>The VISUAL baseline file stores the accepted frame's 90 cell patches with
    /// provenance (capture time, frame sequence, hashes, session/frame id and the position
    /// it was captured at). Continuity recovery compares a fresh observation against this
    /// historical baseline; it must never be built from the frame being tested.</summary>
    private static string VisualBaselinePath(long windowId) =>
        Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-visual-{windowId}.json");

    private static void SaveJieqiVisualBaseline(long windowId, JieqiVisualBaseline? baseline)
    {
        if (baseline is null) return;
        try
        {
            File.WriteAllText(VisualBaselinePath(windowId),
                System.Text.Json.JsonSerializer.Serialize(baseline));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JieqiVisualBaseline? LoadJieqiVisualBaseline(long windowId)
    {
        if (windowId == 0) return null;
        try
        {
            var path = VisualBaselinePath(windowId);
            if (!File.Exists(path)) return null;
            var baseline = System.Text.Json.JsonSerializer.Deserialize<JieqiVisualBaseline>(
                File.ReadAllText(path));
            return baseline?.Restore(out _) is null ? null : baseline;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void ClearJieqiVisualBaseline(long windowId)
    {
        try { File.Delete(VisualBaselinePath(windowId)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static void ClearJieqiPersistence(long windowId)
    {
        try { File.Delete(PersistencePath(windowId)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SaveJieqiPersistence(long windowId, string title, JieqiSetupResult result, JieqiGame game)
    {
        try
        {
            var record = new JieqiSessionPersistence(windowId, title, result.ControllerRed, result.ThinkSeconds,
                result.RedCaptures, result.BlackCaptures, game.StartFen, game.UciMoveList,
                game.Pool.Serialize(), DateTime.Now);
            File.WriteAllText(PersistencePath(windowId), System.Text.Json.JsonSerializer.Serialize(record));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JieqiSessionPersistence? LoadJieqiPersistence(long windowId)
    {
        try
        {
            var path = PersistencePath(windowId);
            return File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<JieqiSessionPersistence>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private bool _jieqiCalibrating;

    private void InitializeJieqiBridge()
    {
        JieqiPage.CommandRequested += OnJieqiCommand;
        JieqiPage.LoadFixture(JieqiTakeoverState.Idle);
        _ = RefreshJieqiWindowsAsync();
    }

    private void RefreshJieqiPage()
    {
        if (_jieqiSession is null)
        {
            // No real session means no connected projection. Leaving the old board and
            // buttons on screen made "重新识别" and "暂停" claim there was no session.
            JieqiPage.LoadFixture(JieqiTakeoverState.Idle);
            JieqiPage.HideCandidates();
            return;
        }
        JieqiPage.Bind(_jieqiSession);
        // A paused identity read exposes the unresolved cells for manual confirmation;
        // every other state hides the panel.
        if (_jieqiSession.Phase is JieqiPhase.PausedAmbiguity)
            JieqiPage.ShowCandidates(_jieqiSession.ProjectCandidates());
        else
            JieqiPage.HideCandidates();
    }

    /// <summary>
    /// Detaches the current session from BOTH the model and the page in one step. Every
    /// path that drops _jieqiSession goes through here, so the UI can never keep showing
    /// a connected board after the underlying session is gone.
    /// </summary>
    private void UnbindJieqiSession()
    {
        _jieqiSession = null;
        JieqiPage.LoadFixture(JieqiTakeoverState.Idle);
        JieqiPage.HideCandidates();
        JieqiPage.SetOperationFeedback(null);
        JieqiPage.EndCalibration();
    }

    private void OnJieqiCommand(object? sender, JieqiViewCommand command)
    {
        switch (command)
        {
            case JieqiViewCommand.RefreshWindows: _ = RefreshJieqiWindowsAsync(); break;
            case JieqiViewCommand.Connect:
                if (JieqiPage.SelectedWindow is not null)
                    _ = ConnectJieqiExternalAsync(JieqiPage.SelectedWindow);
                else
                    JieqiPage.SetNotice("请先刷新并选择一个目标窗口。");
                break;
            case JieqiViewCommand.Start: _ = StartJieqiAsync(); break;
            case JieqiViewCommand.Stop: _ = EndJieqiGameAsync(); break;
            case JieqiViewCommand.Relocate: _ = ConnectJieqiExternalAsync(JieqiPage.SelectedWindow ?? _jieqiSession?.Target); break;
            case JieqiViewCommand.ControllerRed:
                _jieqiPageSelectionTouched = true;
                // Before a session exists the selectors are the connect parameters; the
                // page keeps the value itself, so there is nothing to push to a session yet.
                _jieqiSession?.SetControllerSide(true);
                RefreshJieqiPage();
                break;
            case JieqiViewCommand.ControllerBlack:
                _jieqiPageSelectionTouched = true;
                _jieqiSession?.SetControllerSide(false);
                RefreshJieqiPage();
                break;
            case JieqiViewCommand.TurnRed:
                _jieqiPageSelectionTouched = true;
                _jieqiSession?.SetTurn(true);
                RefreshJieqiPage();
                break;
            case JieqiViewCommand.TurnBlack:
                _jieqiPageSelectionTouched = true;
                _jieqiSession?.SetTurn(false);
                RefreshJieqiPage();
                break;
            case JieqiViewCommand.PauseAndCalibrate:
                // Highest-priority user command: never pass through the mutex that can
                // swallow a click while an unrelated recognition/search command is in flight.
                _ = PauseJieqiForCalibrationAsync();
                break;
            case JieqiViewCommand.ResumeTakeover:
                _ = ResumeJieqiTakeoverAsync();
                break;
            case JieqiViewCommand.CancelCalibration:
                JieqiPage.EndCalibration();
                RefreshJieqiPage();
                break;
            case JieqiViewCommand.ApplyCalibration:
                RunJieqiCommand(ApplyJieqiCalibrationAsync, "应用校正");
                break;
            case JieqiViewCommand.RetryRecognition:
                RunJieqiCommand(RetryJieqiRecognitionAsync, "重新识别");
                break;
            case JieqiViewCommand.ApplyCandidates:
                // The apply reports its own precise result, so the generic start/finish
                // notices would overwrite a failure message.
                RunJieqiCommand(ApplyJieqiCandidatesAsync, "应用人工确认", announce: false);
                break;
            case JieqiViewCommand.NewGame:
                _ = NewJieqiGameAsync();
                break;
            case JieqiViewCommand.RebuildRoot:
                _ = RebuildJieqiRootAsync();
                break;
        }
    }

    /// <summary>
    /// Explicitly discards the recorded line and adopts the current picture as a new root.
    /// This is the ONLY automatic-caller-free path to a new root: a failed continuity check
    /// preserves the old state and pauses instead. The view asks for a second click first.
    /// </summary>
    private async Task RebuildJieqiRootAsync()
    {
        var target = JieqiPage.SelectedWindow ?? _jieqiSession?.Target;
        if (target is null) { JieqiNotice("先选择要接管的窗口。"); return; }
        // A stale _jieqiRunning from a phase-only pause must not block the one action that
        // can actually recover. Cancelling and awaiting the old loop is safe: its generation
        // is invalidated by the new root and its stale results can never commit. Never refuse
        // a rebuild just because a boolean was left true by a pause that did not clear it.
        if (_jieqiRunning) await StopJieqiAsync().ConfigureAwait(true);
        JieqiNotice("[揭棋] 正在以当前画面重建新根：将丢弃原棋谱…");
        // The old ticket describes a move on the discarded position. It is retired explicitly
        // (with a reason) so a later connect cannot resurrect it as an old pending input.
        RetireJieqiTicketForRebuild(target.Id);
        await ConnectJieqiExternalAsync(target, forceRebuildRoot: true).ConfigureAwait(true);
        if (_jieqiSession is { Phase: JieqiPhase.Connected or JieqiPhase.Observing })
        {
            RefreshJieqiPage();
            await StartJieqiAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Starts a genuinely new game from the standard jieqi opening. Everything belonging to
    /// the previous game is released first — session, history channel, persisted line,
    /// orientation memory and the last setup — so nothing can leak across the boundary. The
    /// connect flow is then asked for the standard-opening fast path, which still captures,
    /// locates and settles the board but skips the 90-cell semantic read.
    /// <para>The two selectors on the page supply the controller side and who moves first,
    /// which is why this needs no extra dialog.</para>
    /// </summary>
    private async Task NewJieqiGameAsync()
    {
        var target = JieqiPage.SelectedWindow ?? _jieqiSession?.Target;
        if (target is null) { JieqiNotice("先选择要接管的窗口。"); return; }
        if (_jieqiRunning || _jieqiCalibrating) { JieqiNotice("接管运行中，请先停止再开新局。"); return; }
        await EndJieqiGameAsync().ConfigureAwait(true);
        _jieqiPageSelectionTouched = true;
        var controllerRed = JieqiPage.SelectedControllerRed;
        var redFirst = JieqiPage.SelectedTurnRed;
        JieqiNotice($"[揭棋] 正在按标准初始局面开新局：接管{(controllerRed ? "红" : "黑")}方，" +
            $"{(redFirst ? "红" : "黑")}方先走。");
        await ConnectJieqiExternalAsync(target, freshGame: true,
            controllerRedOverride: controllerRed, firstMoveRed: redFirst).ConfigureAwait(true);
        // ALWAYS enter observation, whichever side we took. Red moves first in jieqi:
        //  - taking red -> the loop sees red to move and asks the engine immediately;
        //  - taking black -> the loop watches red's first move, commits it, then searches
        //    black. Requiring a manual "Start" here was the stale behaviour.
        if (_jieqiSession is { Phase: JieqiPhase.Connected or JieqiPhase.Observing })
            await StartJieqiAsync().ConfigureAwait(true);
    }

    /// <summary>Re-captures and fully re-recognises the current board without relocating,
    /// resetting the side/turn or recreating the session. On success the loop resumes.</summary>
    private async Task RetryJieqiRecognitionAsync()
    {
        var session = _jieqiSession;
        if (session is null) { JieqiNotice("尚未连接，无法重新识别。"); return; }
        // A stale running flag from a pause must not block a fresh recognition: cancel and
        // await the old loop first. RetryRecognition then binds to the CURRENT frame.
        if (_jieqiRunning) await StopJieqiAsync().ConfigureAwait(true);
        try
        {
            JieqiNotice("正在重新截图并完整识别当前局面…");
            var reason = await session.RetryRecognitionAsync(_externalPermissionLifetime.Token).ConfigureAwait(true);
            RefreshJieqiPage();
            if (reason is null)
            {
                JieqiNotice("重新识别成功，正在恢复接管…");
                await StartJieqiAsync().ConfigureAwait(true);
            }
            else JieqiNotice("重新识别仍未确认：" + reason);
        }
        catch (OperationCanceledException) { JieqiNotice("已取消重新识别。"); }
        catch (Exception ex) { JieqiNotice("重新识别失败：" + ex.Message); }
    }

    /// <summary>Applies the player's confirmed identities through the same full board check,
    /// then resumes the loop automatically.</summary>
    private async Task ApplyJieqiCandidatesAsync()
    {
        var session = _jieqiSession;
        if (session is null) return;
        var confirmed = JieqiPage.ConfirmedIdentities;
        if (confirmed.Count == 0) { JieqiNotice("还没有确认任何棋子。"); return; }
        // The identity is bound to the historical move; the current web board is then
        // re-captured and synchronized. The loop must NOT be restarted until that is done.
        JieqiPage.SetApplyBusy(true);
        JieqiPage.SetNotice("历史暗子身份已确认，正在同步网页当前局面…");
        try
        {
            var reason = await session.ApplyManualIdentitiesAsync(confirmed,
                _externalPermissionLifetime.Token).ConfigureAwait(true);
            RefreshJieqiPage();
            if (reason is null)
            {
                JieqiPage.HideCandidates();
                JieqiPage.SetOperationFeedback(null);
                JieqiNotice("网页当前局面已同步，正在恢复接管…");
                await StartJieqiAsync().ConfigureAwait(true);
            }
            else
            {
                // Keep the panel and the player's picks; show the exact failure layer.
                JieqiPage.SetOperationFeedback("人工确认未完成：" + reason);
                JieqiNotice("人工确认未完成：" + reason);
            }
        }
        finally { JieqiPage.SetApplyBusy(false); }
    }

    private int _jieqiCommandBusy;
    private Task? _jieqiCommandTask;

    /// <summary>Runs a page command as ONE tracked async operation. A second click while it
    /// is still running is ignored, and every exception is surfaced on the page and in the
    /// diagnostic log instead of vanishing in an unobserved "_ =" task.</summary>
    private void RunJieqiCommand(Func<Task> action, string name, bool announce = true)
    {
        if (Interlocked.Exchange(ref _jieqiCommandBusy, 1) != 0)
        {
            JieqiNotice($"[揭棋] {name}正在进行中，请等待完成后再操作。");
            return;
        }
        _jieqiCommandTask = RunTracked();

        async Task RunTracked()
        {
            if (announce) JieqiNotice($"[揭棋] {name}：开始。");
            try
            {
                await action().ConfigureAwait(true);
                if (announce) JieqiNotice($"[揭棋] {name}：完成。");
            }
            catch (OperationCanceledException) { JieqiNotice($"[揭棋] {name}：已取消。"); }
            catch (Exception ex)
            {
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "ui-command-error",
                    $"{name}: {ex.GetType().Name}: {ex.Message}", 0, _jieqiSession?.Game.CurrentFen() ?? ""));
                JieqiNotice($"[揭棋] {name}失败：{ex.Message}");
            }
            finally { Interlocked.Exchange(ref _jieqiCommandBusy, 0); }
        }
    }

    /// <summary>
    /// User pause has priority over every background stage. It synchronously cancels the
    /// loop and opens the draft editor IMMEDIATELY (before awaiting engine/capture cleanup),
    /// so a click is reflected in the UI at once. Cleanup continues in the background; a
    /// reconnect that replaced the session while we awaited it simply closes the draft.
    /// </summary>
    private async Task PauseJieqiForCalibrationAsync()
    {
        var session = _jieqiSession;
        if (session is null)
        {
            JieqiNotice("[揭棋] 当前没有接管会话，无法暂停并校正。");
            return;
        }
        if (JieqiPage.IsCalibrating)
        {
            // Already paused with a draft open: a second click must not reset the draft.
            JieqiNotice("[揭棋] 已处于暂停校正状态。");
            return;
        }
        // 1. Synchronous, immediate: mark the session user-paused (cancels its loop and
        //    freezes the move clock), cancel the bridge loop, and open the draft using the
        //    current confirmed state. No await here — the player sees the editor at once.
        session.RequestUserPause();
        StopJieqi();
        var (red, black) = session.CurrentCaptures();
        JieqiPage.BeginCalibration(session.Game, session.Calibration?.RedAtTop ?? false, red, black);
        JieqiPage.SetNotice("[揭棋] 已暂停，可检查或修正局面；完成后点「恢复接管」或「应用校正并继续」。");
        RefreshJieqiPage();
        // 2. Background: wait for in-flight input/engine stages to unwind at a safe boundary.
        await StopJieqiAsync().ConfigureAwait(true);
        if (!ReferenceEquals(_jieqiSession, session))
        {
            JieqiPage.EndCalibration();
            JieqiNotice("[揭棋] 暂停期间会话已更换，草稿已关闭。");
            return;
        }
        JieqiNotice("[揭棋] 已暂停：可逐格核对、补充吃子信息，然后恢复接管。");
    }

    /// <summary>
    /// User resume. Never runs through the command mutex: the player's resume command must
    /// not be swallowed by an unrelated in-flight command. If a draft is open it is closed
    /// without being applied. The safe path is chosen from what is actually true now:
    ///   1. the loop was merely paused and the board is unchanged -> resume directly;
    ///   2. the board changed but a unique legal path proves continuity -> adopt it;
    ///   3. continuity unprovable, or an input ticket is uncertain -> quick resync from
    ///      the current real board (new root, history gap recorded, ticket protected);
    ///   4. after resync, an uncertain ticket still requires the player to confirm the
    ///      board before any automatic move is sent.
    /// </summary>
    private async Task ResumeJieqiTakeoverAsync()
    {
        var session = _jieqiSession;
        if (session is null)
        {
            JieqiNotice("[揭棋] 没有可恢复的会话，请先连接并同步。");
            return;
        }
        if (JieqiPage.IsCalibrating)
        {
            // The player may have supplemented capture chips in the paused editor without
            // applying the board draft. That is ENGINE knowledge only: send it to the
            // session before closing the draft, without touching board/history/ticket.
            var captures = JieqiPage.CalibrationCaptures();
            if (captures is { } chips)
            {
                var (currentRed, currentBlack) = session.CurrentCaptures();
                if (chips.Red != currentRed || chips.Black != currentBlack)
                {
                    var note = session.ApplyCaptureKnowledge(chips.Red, chips.Black);
                    JieqiNotice("[揭棋] " + note);
                }
            }
            JieqiPage.EndCalibration();
        }
        // A stale _jieqiRunning from a phase-only pause must not strand the player with no
        // working resume path. Cancel and await it; the resume flow then decides the safe path
        // from the ACTUAL current page (direct / continuity / current-board resync).
        if (_jieqiRunning) await StopJieqiAsync().ConfigureAwait(true);
        // Clear the user pause first: the session must be allowed to run again. The turn
        // clock resumes from where it was frozen (a pause does not consume move time).
        session.Resume();
        try
        {
            // Observe the current page. If the board is unchanged from the confirmed
            // position, or a unique legal path explains it, resume directly; otherwise
            // resync from the current real board instead of looping in continuity checks.
            var target = session.Target;
            var calibration = session.Calibration;
            if (target is null || calibration is null || _externalDesktop is null)
            {
                await StartJieqiAsync().ConfigureAwait(true);
                return;
            }
            var frame = await _externalDesktop.CaptureAsync(target, _externalPermissionLifetime.Token)
                .ConfigureAwait(true);
            var observation = BoardObservation.Read(frame, calibration);
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            var read = await JieqiBoardClassifier.ReadWeb16Async(pixels, calibration,
                detectOrientation: false, _externalPermissionLifetime.Token).ConfigureAwait(true);
            var continuity = JieqiContinuity.Check(session.Game, read.ToBoard(),
                session.MarkerHintForResume());
            if (continuity.CanResume && continuity.Reached is not null && !session.HasUncertainTicket)
            {
                JieqiNotice("[揭棋] 当前画面与已确认局面一致或可证明连续，直接恢复接管。");
                await StartJieqiAsync().ConfigureAwait(true);
                return;
            }
            // Quick current-board resync: adopt the real board now, record the history gap,
            // protect the input ticket (never re-send it).
            JieqiNotice("[揭棋] 正在按当前真实棋盘重新同步（不要求补齐中间棋步）…");
            var reason = await session.ResyncFromCurrentBoardAsync(_externalPermissionLifetime.Token,
                capturedFrame: frame, capturedRead: read).ConfigureAwait(true);
            RefreshJieqiPage();
            if (reason is not null)
            {
                JieqiNotice("[揭棋] 当前棋盘重新同步未完成：" + reason);
                return;
            }
            if (session.HasUncertainTicket)
            {
                // The old ticket may still be on the page. A fresh board that provably
                // contains the ticket's move confirms it; otherwise it stays Uncertain and
                // the player must confirm the current board before any automatic move.
                if (session.TryConfirmUncertainTicketFromBoard(read.ToBoard()))
                {
                    JieqiNotice("[揭棋] 上一手输入已由当前棋盘确认，恢复接管。");
                    await StartJieqiAsync().ConfigureAwait(true);
                    return;
                }
                session.PauseForVerification(
                    "上一手输入仍未确认（可能已到达网页），不会自动重发；" +
                    "请核对网页局面后点「暂停并校正」并「应用校正并继续」以确认当前局面。");
                RefreshJieqiPage();
                JieqiNotice("[揭棋] 已按当前真实棋盘建立新根，但上一手输入仍为不确定；" +
                    "请核对网页局面后确认当前局面（不会自动重发）。");
                return;
            }
            JieqiNotice("[揭棋] 已按当前真实棋盘重新同步，恢复接管。");
            await StartJieqiAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException) { JieqiNotice("[揭棋] 恢复已取消。"); }
        catch (Exception ex) { JieqiNotice("[揭棋] 恢复失败：" + ex.Message); }
    }

    /// <summary>
    /// Applies the reviewed draft as the new authoritative position. The recorded line is
    /// kept only when it can be replayed onto the corrected board; otherwise the loop starts
    /// a new line from the corrected position and the UI says so.
    /// </summary>
    private async Task ApplyJieqiCalibrationAsync()
    {
        var draft = JieqiPage.CalibrationResult();
        if (draft is null)
        {
            JieqiPage.SetNotice("校准局面未通过校验，请修正后再应用。");
            return;
        }
        var session = _jieqiSession;
        var target = session?.Target;
        var calibration = session?.Calibration;
        if (session is null || target is null || calibration is null)
        {
            JieqiPage.SetNotice("没有正在接管的揭棋会话，无法应用校正。");
            return;
        }
        var (fen, redCaptures, blackCaptures) = draft.Value;
        var line = session.Line;
        // Capture supplementation updates ENGINE knowledge only. The board, history, baseline,
        // running state and ticket are untouched and takeover is not paused.
        if (redCaptures is not null && blackCaptures is not null)
            JieqiNotice("[揭棋] " + session.ApplyCaptureKnowledge(redCaptures, blackCaptures));
        // The player has reviewed and applied the current board in the editor. That is an
        // explicit confirmation of the current position: an uncertain old ticket is retired
        // with a reason (never re-sent) instead of blocking the new session on reconnect.
        session.RetireUncertainTicketAfterUserConfirmation();
        // The live pool must survive the rebuild. The old session is disposed before the
        // reconnect, so it has to be captured here — reading it inside the connect flow
        // would find nothing and fall back to the persisted pool or a rebuild, silently
        // turning revealed pieces back into face-down identities.
        var livePool = session.Game.Pool.Copy();
        var continued = JieqiTakeoverSession.TryContinueLine(line,
            new JieqiRead(fen, [], 0, null, [], [], false).ToBoard(), out _, out _);
        // Disposing the old session releases its history store and engine gate. A fresh
        // session is then connected on the corrected board with fresh observation caches.
        await session.DisposeAsync().ConfigureAwait(true);
        UnbindJieqiSession();
        _jieqiLastSetup = null;
        _jieqiPageSelectionTouched = true;
        // Reuse the normal connect flow's correction path, but neither the old observation
        // cache nor the old move list is silently carried into it when the line cannot replay.
        await ConnectJieqiExternalAsync(target, correctedFen: fen,
            continueFrom: continued ? line : null,
            redCaptures: redCaptures, blackCaptures: blackCaptures,
            carriedPool: livePool).ConfigureAwait(true);
        JieqiPage.SetNotice(continued
            ? "已应用校正并从校正局面继续接管（原棋谱保留）。"
            : "已应用校正；当前局面无法接续原棋谱，新棋谱从校正局面重新开始。");
        // A successful calibration resumes takeover on its own: the player must not have to
        // click "开始接管" again after correcting the board.
        if (_jieqiSession is { Phase: JieqiPhase.Connected or JieqiPhase.Observing })
            await StartJieqiAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Ends the current jieqi game for good. This is the single disposal path used by
    /// both the Stop button and Disconnect: cancel the loop, wait for any in-flight
    /// capture/engine/input to unwind, destroy the session and its history channel,
    /// then clear every per-game state so the next connect starts a genuinely new game.
    /// The JSONL files already written are left on disk; only the ability to continue
    /// the old line is removed.
    /// </summary>
    private async Task EndJieqiGameAsync()
    {
        await StopJieqiAsync().ConfigureAwait(true);
        var session = _jieqiSession;
        session?.Resume(); // clear any user pause before disposing; Stop() is the terminal command
        UnbindJieqiSession();
        if (session is not null) await session.DisposeAsync().ConfigureAwait(true);
        // The session disposes the history store it was given. Drop the reference too,
        // otherwise a later connect would reuse a closed channel and silently lose
        // every event of the new game.
        _jieqiHistory = null;
        // The logical baseline belongs to the game being ended. Leaving it on disk would
        // let the NEXT connect try to prove continuity against a position from another game.
        if (session?.Target is { } ended)
        {
            ClearJieqiBaseline(ended.Id);
            ClearJieqiVisualBaseline(ended.Id);
        }
        _jieqiLastSetup = null;
        _jieqiOrientation = null;
        _jieqiPageSelectionTouched = false;
        if (_jieqiCalibrating)
        {
            JieqiPage.EndCalibration();
            _jieqiCalibrating = false;
        }
        JieqiPage.LoadFixture(JieqiTakeoverState.Idle);
        JieqiNotice("已结束本局并退出会话。选择窗口后点「① 连接并同步」开始下一局。");
        RefreshJieqiPage();
    }

    /// <summary>
    /// Enumerates windows for the jieqi page.
    /// </summary>
    private async Task RefreshJieqiWindowsAsync()
    {
        if (_jieqiCalibrating || _closing) return;
        if (!await EnsureExternalPermissionsAsync())
        {
            JieqiNotice("权限未就绪：请点击窗口顶部的屏幕录制与辅助功能授权按钮，完成后重新检测。");
            return;
        }
        try
        {
            _externalDesktop ??= ExternalDesktop.Create();
            var windows = await _externalDesktop.ListAsync(CancellationToken.None);
            var choices = windows.Where(w => w.Pid != Environment.ProcessId).ToArray();
            var preferred = _jieqiSession?.Target?.Id;
            JieqiPage.SetWindowChoices(choices, preferred);
            if (choices.Length == 0)
                JieqiNotice("没有找到可见窗口，请先打开目标棋盘并退出最小化。");
        }
        catch (Exception ex) { JieqiNotice(ex.Message); }
    }

    /// <summary>
    /// Waits until two consecutive captures show the same board before a review
    /// window is opened. The platform capture stream may hand back a recycled frame;
    /// accepting it would show the previous position and look like a stale re-locate.
    /// </summary>
    private async Task<(ExternalFrame Frame, BoardCalibration Geometry)> ReadSettledJieqiFrameAsync(
        ExternalFrame first, BoardCalibration geometry, CancellationToken ct)
    {
        if (_externalDesktop is null) return (first, geometry);
        var previous = await Task.Run(() => BoardObservation.Read(first, geometry), ct);
        var frame = first;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(ExternalMoveConfirmation.MinimumSeparation, ct);
            var next = await _externalDesktop.CaptureAsync(frame.Window, ct);
            if (!ExternalCaptureGeometry.TryRebaseCalibration(frame, next, geometry, out var nextGeometry))
                throw new InvalidOperationException("识别期间窗口尺寸变化，请重新定位。");
            var observation = await Task.Run(() => BoardObservation.Read(next, nextGeometry), ct);
            // Return BOTH the settled frame and its geometry. Returning only the
            // frame would re-encode cells with the previous frame's geometry when a
            // DPI/backing-scale change happened between captures — a full-board
            // mis-sample that looks like a completely wrong/default recognition.
            if (observation.StableWith(previous)) return (next, nextGeometry);
            previous = observation;
            frame = next;
            geometry = nextGeometry;
        }
        throw new InvalidOperationException("画面仍在变化（棋子动画中），请待落定后再重新定位。未使用旧局面代替。");
    }

    /// <summary>Writes takeover feedback to the page's status line.</summary>
    private void JieqiNotice(string message)
    {
        JieqiPage.SetNotice(message);
    }

    /// <summary>
    /// Records the EXACT bytes and geometry fed to Web16. When the same target window
    /// produces a good board once and an all-dark board the next time, the only way to
    /// tell "input changed" from "model changed" is to compare these values.
    /// </summary>
    private int _jieqiCaptureAttempt;

    // Evidence from the previous refusal, used to tell a recycled/stale capture
    // (identical frame hash) from a stable model misread (different hashes, same
    // result and problem). Both need calibration, but for different reasons.
    private sealed record JieqiRejectEvidence(string Sha, string BoardFen, string? Problem);
    private JieqiRejectEvidence? _jieqiLastReject;

    /// <summary>
    /// Structured, append-only capture diagnostics. The full frame hash, quality signals
    /// and confidence summary are written on every refusal, and the latest rejected image
    /// is kept so a black/incomplete PrintWindow result can be told apart from a real
    /// model failure. Only the latest image is kept; the log stays bounded.
    /// </summary>
    private JieqiRejectEvidence TraceJieqiCapture(string stage, ExternalFrame frame, BoardCalibration geometry,
        JieqiRead read, long captureMs = 0, long inferenceMs = 0)
    {
        var attempt = ++_jieqiCaptureAttempt;
        var bytes = frame.Png;
        var shaFull = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var w = frame.Window;
        var confidence = read.Confidence;
        var low = Enumerable.Range(0, 90).Where(i => confidence.Length > i && confidence[i] < 0.8).ToArray();
        var lowest = low.OrderBy(i => confidence[i]).Take(5)
            .Select(i => $"{new Square(i % 9, i / 9).Uci}={confidence[i]:F2}");

        // Black / near-black pixel ratio, overall and inside the board rectangle. A
        // successful PrintWindow that only cleared to black is caught here, not blamed
        // on the model.
        double allBlack = 0, boardBlack = 0;
        try
        {
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(bytes);
            var stride = pixels.RowBytes;
            var bgra = pixels.Bgra;
            int left = Math.Max(0, (int)Math.Floor(geometry.Left));
            int right = Math.Min(pixels.Width, (int)Math.Ceiling(geometry.Right));
            int top = Math.Max(0, (int)Math.Floor(geometry.Top));
            int bottom = Math.Min(pixels.Height, (int)Math.Ceiling(geometry.Bottom));
            long allCount = 0, allDark = 0, roiCount = 0, roiDark = 0;
            for (var y = 0; y < pixels.Height; y++)
            for (var x = 0; x < pixels.Width; x++)
            {
                var p = y * stride + x * 4;
                var dark = bgra[p] < 24 && bgra[p + 1] < 24 && bgra[p + 2] < 24;
                allCount++; if (dark) allDark++;
                if (x >= left && x < right && y >= top && y < bottom)
                { roiCount++; if (dark) roiDark++; }
            }
            allBlack = allCount == 0 ? 0 : (double)allDark / allCount;
            boardBlack = roiCount == 0 ? 0 : (double)roiDark / roiCount;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException) { }

        var msg = $"{DateTimeOffset.Now:O} stage={stage} attemptId={attempt} " +
            $"frameSha256={shaFull} pngBytes={bytes.Length} captureMs={captureMs} inferenceMs={inferenceMs} " +
            $"window={w.Id}@{w.X:F0},{w.Y:F0} {w.Width:F0}x{w.Height:F0} " +
            $"geom={geometry.Left:F1},{geometry.Top:F1},{geometry.Right:F1},{geometry.Bottom:F1} " +
            $"redAtTop={geometry.RedAtTop} modelSha={JieqiBoardClassifierWeb16.ModelSha256 ?? "none"} " +
            $"blackRatio={allBlack:F4} boardBlackRatio={boardBlack:F4} " +
            $"uncertain={read.Uncertain.Count}/90 problem={read.Problem ?? "none"} " +
            $"lowest=[{string.Join(" ", lowest)}] result={JieqiBoardClassifier.BoardFen(read.ToBoard())}";
        try
        {
            var folder = Path.Combine(AppDataPaths.Current.DataDirectory, "diagnostics");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "jieqi-capture-trace.log"), msg + Environment.NewLine);
            // The trace log above is the bounded record; only the newest rejected frame
            // is kept as an image so a black/cropped capture can be inspected directly.
            if (stage.Contains("REJECTED", StringComparison.OrdinalIgnoreCase))
                File.WriteAllBytes(Path.Combine(folder, "jieqi-rejected-latest.png"), bytes);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new JieqiRejectEvidence(shaFull, JieqiBoardClassifier.BoardFen(read.ToBoard()), read.Problem);
    }

    private JieqiSetupResult? _jieqiLastSetup;
    // True once the user has worked the takeover page's own 接管 / 轮到 selectors. From then
    // on those values win over the calibration's proposal, including across re-locations.
    private bool _jieqiPageSelectionTouched;
    // The board orientation belongs to a (target window, game generation) pair, not to
    // the app. A bare bool? here leaked a confirmed direction from one game/window into
    // the next: the log shows five fresh games in a single session all inheriting the
    // first game's direction. Bind it to the window identity and only reuse it while the
    // same game is being re-located. A new game or another window re-detects from the
    // image; the user can still confirm a flip in the calibration, which writes a new
    // memory for that window.
    private JieqiOrientationMemory? _jieqiOrientation;

    private async Task ConnectJieqiExternalAsync(ExternalWindow? chosen = null,
        string? correctedFen = null, JieqiMoveLine? continueFrom = null,
        JieqiCaptureState? redCaptures = null, JieqiCaptureState? blackCaptures = null,
        JieqiIdentityPool? carriedPool = null, bool freshGame = false,
        bool? controllerRedOverride = null, bool? firstMoveRed = null,
        JieqiTurnBudget? carriedBudget = null, bool forceRebuildRoot = false)
    {
        // Re-locate / re-connect is a fresh lifecycle: stop and release the previous
        // session first, otherwise its loop can keep capturing and posting input while
        // the review dialog is open, and its events get mixed into the new session.
        // Its recorded line survives: a board corrected mid-game continues that history
        // instead of restarting from the corrected position.
        JieqiMoveLine? previousLine = null;
        // The live game's identity pool must be read BEFORE the session is released: it is
        // the only record of identities that were captured face-down, and a re-locate that
        // rebuilds the pool from scratch claims those pieces are still face-down.
        // `carriedPool` lets a caller that already disposed the session pass it in instead.
        JieqiIdentityPool? livePool = carriedPool;
        // The LOGICAL baseline outlives the visual one. It is what a continuity check needs
        // after an interruption: the screenshots are gone, the confirmed line is not.
        JieqiLogicalBaseline? baseline = null;
        if (_jieqiSession is not null)
        {
            previousLine = _jieqiSession.Line;
            livePool = _jieqiSession.Game.Pool.Copy();
            baseline = _jieqiSession.LogicalBaseline();
            // Two-phase replacement: the old session is NOT stopped or unbound here. A
            // failed capture, orientation check, recognition or continuity proof must leave
            // the previous session bound with its pause / correction / retry entries usable.
            // StartJieqiSessionAsync / ResumeFromContinuityAsync detach it only when a
            // replacement has been fully built.
        }
        if (_jieqiCalibrating || _closing) return;
        JieqiNotice($"正在重新捕获当前画面并识别最新局面…");
        if (!await EnsureExternalPermissionsAsync())
        {
            JieqiNotice("权限未就绪：请先完成屏幕录制与辅助功能授权，再回来连接揭棋。");
            return;
        }
        var target = chosen ?? JieqiPage.SelectedWindow;
        if (target is null) { JieqiNotice("先选择要接管的窗口。"); return; }
        if (_externalDesktop is null) return;
        // A re-locate must never reuse a stale ExternalWindow snapshot. Re-enumerate and
        // resolve by STABLE IDENTITY (HWND+PID); the rectangle is refreshed from the live
        // window. If the window is gone or replaced, keep the identity for a retry and
        // surface a precise error instead of clicking the wrong target.
        if (chosen is not null || !string.IsNullOrEmpty(continueFrom?.MoveTokens))
        {
            try
            {
                var live = await _externalDesktop.ListAsync(_externalPermissionLifetime.Token).ConfigureAwait(true);
                var refreshed = live.FirstOrDefault(w => w.SameIdentity(target));
                if (refreshed is not null)
                {
                    _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "relocate-window",
                        $"chosen={target.Id}/{target.Pid} @{target.X:F0},{target.Y:F0} {target.Width:F0}x{target.Height:F0} " +
                        $"refreshed={refreshed.Id}/{refreshed.Pid} @{refreshed.X:F0},{refreshed.Y:F0} " +
                        $"{refreshed.Width:F0}x{refreshed.Height:F0} " +
                        $"geometryDrift={Math.Abs(target.X - refreshed.X):F0},{Math.Abs(target.Y - refreshed.Y):F0}," +
                        $"{Math.Abs(target.Width - refreshed.Width):F0},{Math.Abs(target.Height - refreshed.Height):F0}",
                        0, "", null, "relocate-window"));
                    JieqiPage.SetWindowChoices(live, refreshed.Id);
                    target = refreshed;
                }
                else
                {
                    JieqiNotice($"[揭棋] 目标窗口已关闭或被替换（原 {target.Id}/{target.Pid}）。" +
                        "请刷新窗口列表后重新选择。");
                    return;
                }
            }
            catch (Exception ex)
            {
                JieqiNotice($"[揭棋] 无法刷新目标窗口描述：{ex.Message}");
                return;
            }
        }
        // A session that was disposed earlier (app restart, crash recovery) left its logical
        // baseline on disk; a live one was already captured above.
        baseline ??= LoadJieqiBaseline(target.Id);
        _jieqiCalibrating = true;
        // Per-stage timing so a slow first move can be attributed to capture, location,
        // settling, model, or session setup instead of one opaque "24 seconds".
        // The TOTAL is a separate stopwatch started once here. Mark() restarts only the
        // per-stage one, so the closing line reports the real total instead of the length
        // of whatever stage happened to run last (the old code printed total=0ms because
        // it read the stage stopwatch right after restarting it).
        var total = System.Diagnostics.Stopwatch.StartNew();
        var stage = System.Diagnostics.Stopwatch.StartNew();
        var elapsed = new List<string>();
        void Mark(string name)
        {
            elapsed.Add($"{name}={stage.Elapsed.TotalMilliseconds:F0}ms");
            stage.Restart();
        }
        try
        {
            // Create the trace store BEFORE any recognition: rejected reads are
            // traced too, and a null store here silently lost the diagnostic.
            _jieqiHistory ??= new JieqiHistoryStore();
            JieqiNotice("正在读取揭棋棋盘…");
            var frame = await _externalDesktop.CaptureAsync(target, _externalPermissionLifetime.Token);
            Mark("capture");
            var geometry = await Task.Run(() => BoardLocator.Locate(frame), _externalPermissionLifetime.Token);
            Mark("locate");
            if (geometry is null)
            {
                if (!freshGame)
                    throw new InvalidOperationException("没有找到可靠棋盘，请确认目标窗口显示完整棋盘。");
                // A new game may be opened BEFORE the web client shows the board. That is
                // normal: poll quietly at the existing cadence until it appears, rather than
                // failing the new-game initialization.
                for (var attempt = 0; attempt < 75 && geometry is null && !_closing; attempt++)
                {
                    await Task.Delay(200, _externalPermissionLifetime.Token).ConfigureAwait(true);
                    frame = await _externalDesktop.CaptureAsync(target, _externalPermissionLifetime.Token);
                    geometry = await Task.Run(() => BoardLocator.Locate(frame), _externalPermissionLifetime.Token);
                }
                if (geometry is null)
                {
                    JieqiNotice("[揭棋] 尚未看到网页棋盘，已保持新局等待状态；棋盘出现后请再点「新局」。");
                    return;
                }
                JieqiNotice("[揭棋] 网页棋盘已出现，正在建立新局。");
            }
            // A single CaptureAsync can return a recycled frame from the platform's
            // capture stream. Wait for two settled observations so the calibration
            // is built from the CURRENT board, not a cached one. This mirrors the
            // stable-frame wait.
            var settled = await ReadSettledJieqiFrameAsync(frame, geometry, _externalPermissionLifetime.Token);
            Mark("settle");
            frame = settled.Frame;
            geometry = settled.Geometry;
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            // Model is chosen by game mode, never by the user: this is the jieqi path,
            // so it ALWAYS uses the PC/web 16-class Web16 model. A missing or invalid
            // Web16 model throws (no silent fallback, whose 'x'
            // means something different).
            // Orientation must be decided from the board image (red-piece distribution),
            // NOT from Web16's K/k prediction. When K/k is misread as empty, the model's
            // HasCanonicalKings check flips the image and returns a confident but fully
            // wrong board — exactly the "second connect shows a default-looking board"
            // the user reported.
            // First connect or a genuinely new game: detect from the board image. Re-locating
            // the SAME game on the SAME window reuses the direction the user confirmed last
            // time, so an uncertain K/k read cannot flip an identical board between runs.
            // A different window, a re-locate after a new game, or a calibration whose line
            // could not be continued all re-detect: inheriting a direction across those
            // boundaries was the cross-game state pollution seen in the field logs.
            //
            // Re-locate additionally VERIFIES the remembered direction against the image:
            // the 20261211-124804 run failed twice with "missing revealed king" while the
            // window rectangle had not moved (geometryDrift=0,0,0,0). The remembered flag is
            // a prior, not an authority; both directions are read and scored.
            var sameGame = previousLine is not null || continueFrom is not null;
            var reuseOrientation = JieqiOrientationPolicy.Reuse(_jieqiOrientation, target.Id, target.Pid, sameGame);
            var remembered = reuseOrientation ? _jieqiOrientation!.RedAtTop : (bool?)null;
            bool? detectedOrientation;
            if (!freshGame && baseline is not null)
            {
                detectedOrientation = await ChooseRelocationOrientationAsync(pixels, geometry,
                    remembered, baseline, target).ConfigureAwait(true);
            }
            else
            {
                detectedOrientation = remembered ?? BoardLocator.DetectOrientation(frame, geometry);
            }
            if (detectedOrientation is { } redAtTop)
                geometry = geometry with { RedAtTop = redAtTop };
            else
                JieqiNotice("棋盘朝向无法自动判定；已按默认方向识别，请用页面上的「暂停并校正」翻转视角确认。");
            Mark("orientation");
            // A re-locate that cannot prove a direction must NOT install a mirrored board.
            // The old session is still bound (two-phase replacement), so leave it paused
            // with its correction/retry entries intact.
            if (detectedOrientation is null && !freshGame && _jieqiSession is { } stillBound)
            {
                stillBound.PauseForVerification(
                    "重新定位时两个方向都无法读出完整的明帅/将。\n" +
                    "旧会话与棋谱仍保留；请确认目标窗口方向，或在主界面用「暂停并校正」修正局面后继续。");
                RefreshJieqiPage();
                return;
            }

            // A new standard game needs no semantic recognition at all: the position is the
            // fixed jieqi opening. The capture, the grid and the settled frame are still
            // required — they are what the pixel baseline is built from — but the 90-cell
            // read is skipped, and with it every chance of a misread opening.
            if (freshGame)
            {
                // The controller side is the USER's choice; board orientation only decides
                // how the board is drawn. Standard jieqi always starts with red, so a
                // black-first request is refused with a reason instead of being rewritten.
                // The caller's explicit choice wins over the page selector, which in turn
                // wins over nothing: board orientation never decides who we play.
                var openingControllerRed = controllerRedOverride ?? JieqiPage.SelectedControllerRed;
                var redFirst = true;   // jieqi opening always starts with red
                if (firstMoveRed is false)
                {
                    JieqiNotice("[揭棋] 标准揭棋固定红方先走，不能选择黑方先走。请把「轮到」设为红方后重试。");
                    return;
                }
                // Only seed the page when the user has not touched the selectors; a user's
                // choice must never be silently replaced by the orientation.
                if (!_jieqiPageSelectionTouched)
                    JieqiPage.ShowSelection(openingControllerRed, redFirst);
                var (looksLikeOpening, openingWhy) = JieqiOpeningCheck.Check(pixels, geometry);
                if (!looksLikeOpening)
                {
                    // The web client may have already played red's first move before the first
                    // usable capture. Try to recover exactly that one move from the standard
                    // opening; if it cannot be proven, fall back to the mid-game
                    // recognition below instead of forcing the initial FEN.
                    var openingGame = new JieqiGame();
                    openingGame.LoadFen(JieqiGame.InitialFen);
                    var openingBoard0 = new JieqiRead(JieqiGame.InitialFen.Split(' ')[0], [], 0, null,
                        [], [], false).ToBoard();
                    // A full read is needed only when the board is no longer the clean opening.
                    var midRead = await JieqiBoardClassifier.ReadWeb16Async(pixels, geometry, false,
                        _externalPermissionLifetime.Token).ConfigureAwait(true);
                    var midBoard = midRead.ToBoard();
                    if (JieqiBoardTracker.LinesTo(openingGame, midBoard) is { Count: 1 } redFirstLines &&
                        redFirstLines[0].Length == 1)
                    {
                        var firstMove = redFirstLines[0][0];
                        if (openingGame.TryMove(firstMove.From, firstMove.To,
                                firstMove.RevealedIdentity == '\0' ? null : firstMove.RevealedIdentity,
                                null, out _))
                        {
                            var firstPool = openingGame.Pool.Copy();
                            var firstFen = $"{JieqiBoardClassifier.BoardFen(openingGame.Board)} w {firstPool.Serialize()} 0 2";
                            _jieqiLastSetup = new JieqiSetupResult(firstFen, openingControllerRed, 3, false,
                                "新局：已恢复红方首手 " + firstMove.Token,
                                new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
                                new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0), geometry.RedAtTop);
                            _jieqiOrientation = new JieqiOrientationMemory(target.Id, target.Pid, geometry.RedAtTop);
                            await StartJieqiSessionAsync(target, geometry, openingControllerRed,
                                openingGame.RedToMove, firstPool, _jieqiLastSetup, knownRead: midRead,
                                adoptGame: openingGame, newGame: true).ConfigureAwait(true);
                            JieqiNotice($"[揭棋] 新局：网页已走红方首手 {firstMove.Token}，已自动恢复。");
                            return;
                        }
                    }
                    // Cannot prove the first move: fall through to the mid-game
                    // connect with this frame's full read (do NOT keep the initial FEN).
                    JieqiNotice($"[揭棋] 当前画面不是标准初始局面（{openingWhy}），且红方首手无法唯一恢复，" +
                        "已按当前棋盘转入中局识别。");
                    JieqiRead midReadFallback;
                    try
                    {
                        midReadFallback = await JieqiBoardClassifier.ReadWeb16Async(pixels, geometry, false,
                            _externalPermissionLifetime.Token).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        JieqiNotice($"[揭棋] 当前局面识别失败：{ex.Message}"); return;
                    }
                    if (midReadFallback.Uncertain.Count > 60 || midReadFallback.Problem is not null)
                    {
                        JieqiNotice("[揭棋] 当前局面识别质量不足，请在校正界面确认后再继续。"); return;
                    }
                    // Treat it as a fresh mid-game.
                    var fallbackPool = JieqiPoolReconciliation.Choose(midReadFallback.ToBoard(), null,
                        new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
                        new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0)).Pool;
                    var fallbackFen = $"{JieqiBoardClassifier.BoardFen(midReadFallback.ToBoard())} " +
                        $"{(midReadFallback.RedAtTop ? 'b' : 'w')} {fallbackPool.Serialize()} 0 1";
                    var fallbackSetup = new JieqiSetupResult(fallbackFen, openingControllerRed, 3, false,
                        "新局首手无法恢复，按当前画面重建", new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
                        new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0), geometry.RedAtTop);
                    await StartJieqiSessionAsync(target, geometry, openingControllerRed,
                        !geometry.RedAtTop, fallbackPool, fallbackSetup, knownRead: midReadFallback).ConfigureAwait(true);
                    JieqiNotice("[揭棋] 已按当前真实棋盘建立新局状态。");
                    return;
                }
                var openingPool = JieqiIdentityPool.TryParse(JieqiGame.InitialFen.Split(' ')[2])!;
                var openingBoard = new JieqiRead(JieqiGame.InitialFen.Split(' ')[0], [], 0, null,
                    [], [], false).ToBoard();
                _jieqiLastSetup = new JieqiSetupResult(
                    $"{JieqiGame.InitialFen.Split(' ')[0]} {(redFirst ? 'w' : 'b')} " +
                    $"{openingPool.Serialize()} 0 1",
                    openingControllerRed, 3, false, "新局：标准初始局面", 
                    new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
                    new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
                    detectedOrientation ?? geometry.RedAtTop);
                _jieqiOrientation = new JieqiOrientationMemory(target.Id, target.Pid, geometry.RedAtTop);
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "new-game",
                    $"standard opening controllerRed={openingControllerRed} redFirst={redFirst}", 0,
                    JieqiBoardClassifier.BoardFen(openingBoard)));
                var openingRead = new JieqiRead(JieqiGame.InitialFen.Split(' ')[0], [], 0, null,
                    [], Enumerable.Repeat(1d, 90).ToArray(), geometry.RedAtTop);
                await StartJieqiSessionAsync(target, geometry, openingControllerRed, redFirst, openingPool,
                    _jieqiLastSetup, knownRead: openingRead, newGame: true).ConfigureAwait(true);
                Mark("session-build");
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "stage-timing",
                    "new-game " + string.Join(" ", elapsed) + $" total={total.Elapsed.TotalMilliseconds:F0}ms",
                    0, JieqiGame.InitialFen));
                JieqiNotice("[揭棋] 已按标准初始局面开始新局（未做全盘识别）。");
                return;
            }

            JieqiRead read;
            try
            {
                read = await JieqiBoardClassifier.ReadWeb16Async(pixels, geometry, detectOrientation: false,
                    _externalPermissionLifetime.Token);
            }
            catch (IOException ex)
            {
                JieqiNotice("电脑版揭棋模型加载失败：" + ex.Message);
                return;
            }
            // Geometry is authoritative: a failed king read must never flip the board
            // or the review display.
            read = read with { RedAtTop = geometry.RedAtTop };

            // Quality gate: an all-low-confidence or structurally invalid read means
            // the sampled image/geometry is wrong (a stale frame, a mis-located grid,
            // or UI overlays on the target). Showing that as a "review" board fools the
            // user into thinking the model produced a default board. Refuse it with a
            // precise message instead; the user can retry with a clean, settled view.
            if (read.Uncertain.Count > 60 || read.Problem is not null)
            {
                var evidence = TraceJieqiCapture("web16-REJECTED", frame, geometry, read);
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "reject",
                    $"低置信 {read.Uncertain.Count}/90, problem={read.Problem ?? "none"}", 0, read.BoardFen));
                var lowCells = string.Join("，", read.Uncertain.Take(6).Select(sq =>
                    $"{new Square(sq.File, sq.Rank).Uci} {read.Confidence[sq.Rank * 9 + sq.File]:P0}"));

                // Classify repeated refusals using the exact bytes and result that were
                // fed to Web16. An identical frame hash means the capture did not produce
                // a new image (the platform stream can hand back the same frame); a
                // different hash with the same result/problem is a stable model misread
                // against this layout — no amount of blind retrying fixes either.
                var previous = _jieqiLastReject;
                _jieqiLastReject = evidence;
                var repeatHint = "";
                if (previous is not null && previous.Sha == evidence.Sha)
                    repeatHint = "连续两次截到完全相同的画面（校验值一致），本次没有拿到新帧；" +
                        "请检查窗口是否最小化/被遮挡，或稍后再试。";
                else if (previous is not null && previous.BoardFen == evidence.BoardFen &&
                         previous.Problem == evidence.Problem)
                    repeatHint = "连续两次画面不同但识别结果和问题完全相同，说明该布局下模型稳定读错；" +
                        "重试不会改变结果，请直接校正局面。";

                JieqiNotice($"本次识别质量不足：{read.Uncertain.Count}/90 格低置信" +
                    (read.Problem is null ? "" : $"；规则问题：{read.Problem}") +
                    (lowCells.Length == 0 ? "" : $"；低置信格：{lowCells}") +
                    "。未使用前一次结果。" + repeatHint +
                    (repeatHint.Length == 0
                        ? "请让棋盘静止后点「① 连接并同步」重新捕获；"
                        : "") +
                    "若仍失败，点「暂停并校正」在主界面直接修正局面。");
                return;
            }

            _jieqiLastReject = null;
            TraceJieqiCapture("web16-input", frame, geometry, read);
            var modelName = JieqiBoardClassifierWeb16.ModelName;
            JieqiNotice($"[揭棋] 使用 {modelName}，校对识别完成，请确认局面与吃子信息。");

            // A re-locate or a reconnect after an interruption asks a different question
            // than a fresh connect: is this board a legal successor of the position we last
            // confirmed? That is answered from the LOGICAL baseline, not from the pixel
            // difference — a difference cannot say how many moves happened or whether the
            // pool is still consistent. Only a proven-continuous position resumes
            // automatically; everything else goes to the player.
            // Set when continuity failed and the current board must become a clean mid-game
            // root: skip loading the previous session's persisted pool/captures below.
            var rebuildFromCurrentBoard = false;
            if (correctedFen is null && !freshGame && baseline is not null)
            {
                JieqiGame? saved = baseline.Restore();
                JieqiContinuityResult continuity;
                if (saved is null)
                {
                    continuity = new JieqiContinuityResult(JieqiContinuityVerdict.ManualResyncRequired,
                        "保存的上一局面无法重放");
                }
                else
                {
                    // The current frame is a FRESH observation with its own provenance; the
                    // baseline is the previously accepted frame loaded from disk (or the
                    // live session). They are never the same object, so Unchanged can only
                    // be returned when a real historical baseline shows no pixel change.
                    // Without one, the candidate simulation must prove the successor or the
                    // result is Unprovable (ManualResyncRequired).
                    var visualBaseline = _jieqiSession?.VisualBaseline
                        ?? LoadJieqiVisualBaseline(target.Id);
                    var fresh = JieqiObservationBatch.Capture(frame, geometry,
                        "connect-" + Guid.NewGuid().ToString("N"), 0, DateTimeOffset.UtcNow);
                    continuity = JieqiLineSimulator.CheckContinuity(saved, read,
                        visualBaseline, fresh,
                        baseline.LastMarker ?? baseline.LastCommittedOrigin);
                }
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "continuity",
                    $"verdict={continuity.Verdict} reason={continuity.Reason} " +
                    $"explored={continuity.Explored} saved={baseline.CurrentFen} read={read.BoardFen} " +
                    $"root={baseline.RootKind}",
                    baseline.TotalPly, read.BoardFen));
                if (continuity.CanResume && continuity.Reached is not null && saved is not null)
                {
                    // B. RecoverContinuity: the current board is a proven successor. Missing
                    // moves are appended to the authoritative game and the visual baseline
                    // is re-established; the ticket is settled only by its own proven move.
                    await ResumeFromContinuityAsync(target, frame, geometry, saved, continuity,
                        baseline, read, carriedBudget).ConfigureAwait(true);
                    return;
                }
                if (!forceRebuildRoot)
                {
                    // C is a LOSSY operation and never automatic. Keep the authoritative
                    // state and pause; the player retries the re-locate or explicitly asks
                    // for a new root from the current picture.
                    _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "continuity-unproven",
                        $"reason={continuity.Reason}：保留原棋谱与新根等待明确选择", baseline.TotalPly,
                        read.BoardFen));
                    var unproven =
                        "当前画面无法由上一已确认局面唯一证明连续：" + continuity.Reason + "\n" +
                        "原棋谱、身份池与输入票据均已保留，未自动重建新根。\n" +
                        "请核对网页局面后重试「重新定位」；若确认原棋谱已作废，请点「以当前画面重建新根」。";
                    if (_jieqiSession is { } stillLive)
                    {
                        stillLive.PauseForVerification(unproven);
                        RefreshJieqiPage();
                    }
                    else
                    {
                        JieqiNotice("[揭棋] " + unproven);
                    }
                    return;
                }
                // The user explicitly asked for a new root. Everything from the old game is
                // dropped and the current picture becomes authoritative; the discard is
                // logged and reported, never silent.
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "rebuild-root",
                    $"用户明确重建新根；原棋谱={baseline.CurrentFen}，原因={continuity.Reason}",
                    baseline.TotalPly, read.BoardFen));
                rebuildFromCurrentBoard = true;
                previousLine = null;
                livePool = null;
                carriedPool = null;
                baseline = null;
                ClearJieqiVisualBaseline(target.Id);
                redCaptures = null;
                blackCaptures = null;
                _jieqiLastSetup = null;
                JieqiNotice("[揭棋] 已按你的选择以当前画面重建新根：原棋谱已丢弃，之后出现的「局面一致」只证明新根。");
            }

            // A re-locate is a NEW identification of the CURRENT board: never
            // pre-fill capture counts from the previous session's persistence, which
            // would show stale context and skew the identity pool. Only the very
            // first connect for this window restores a prior session.
            var isRelocate = _jieqiLastSetup is not null;
            var restored = isRelocate || rebuildFromCurrentBoard ? null : LoadJieqiPersistence(target.Id);
            JieqiSetupResult result;
            if (correctedFen is not null)
            {
                // In-place calibration already produced an authoritative board; no review
                // dialog. Reuse the normal result shape so persistence and sample handling
                // below stay on one path.
                var rc = redCaptures ?? new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0);
                var bc = blackCaptures ?? new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0);
                var sides = controllerRedOverride ?? JieqiPage.SelectedControllerRed;
                // The corrected FEN carries a pool computed from the corrected board and the
                // real capture record. That is the authoritative pool for a calibration: the
                // live pool describes the board BEFORE the correction, so it must not
                // override a pool the player has just verified.
                var correctedFields = correctedFen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var correctedPool = JieqiIdentityPool.TryParse(correctedFields.ElementAtOrDefault(2));
                var correctedBoard = new JieqiRead(correctedFields[0], [], 0, null, [], [], false).ToBoard();
                var poolSource = correctedPool ?? livePool;
                var (readPool, poolReason) = poolSource is not null
                    ? (poolSource, "沿用校正局面自带的身份池")
                    : JieqiPoolReconciliation.Choose(correctedBoard, null, rc, bc);
                JieqiNotice($"[揭棋] 身份池：{poolReason}（{readPool.Serialize()}）");
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "pool",
                    $"calibrated={readPool.Serialize()} live={livePool?.Serialize() ?? "-"} " +
                    $"reason={poolReason}", 0, correctedFields[0]));
                var fenFields = correctedFields.ToArray();
                fenFields[2] = readPool.Serialize();
                result = new JieqiSetupResult(string.Join(' ', fenFields), sides, 3, false,
                    $"红吃 {rc.R}/{rc.N}/{rc.B}/{rc.A}/{rc.C}/{rc.P} 未知{rc.Unknown}；" +
                    $"黑吃 {bc.R}/{bc.N}/{bc.B}/{bc.A}/{bc.C}/{bc.P} 未知{bc.Unknown}",
                    rc, bc, detectedOrientation ?? geometry.RedAtTop);
            }
            else
            {
                // Initial connect and re-locate no longer open a modal review window: the
                // page itself is the review surface. The recognised board is adopted as-is
                // and the player can correct it in place with "暂停并校正" — the same UI as
                // every other correction. Persisted capture counts still seed the pool.
                var rc = restored?.RedCaptures ?? new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0);
                var bc = restored?.BlackCaptures ?? new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0);
                var sides = JieqiPage.SelectedControllerRed;
                var redToMoveNow = JieqiPage.SelectedTurnRed;
                var readFen = JieqiBoardClassifier.BoardFen(read.ToBoard());
                // The pool is CARRIED from the live game, not re-derived from scratch. A
                // re-locate used to fall back to the full initial pool whenever the
                // persisted one looked short, which claimed identities were still face-down
                // after they had been revealed and made every later commit fail the
                // bookkeeping check ("已揭示数量超过初始数减去身份池").
                var restoredPool = JieqiIdentityPool.TryParse(restored?.Pool);
                var (readPool, poolReason) = JieqiPoolReconciliation.Choose(
                    read.ToBoard(), livePool ?? restoredPool, rc, bc);
                JieqiNotice($"[揭棋] 身份池：{poolReason}（{readPool.Serialize()}）");
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "pool",
                    $"connect={readPool.Serialize()} live={livePool?.Serialize() ?? "-"} " +
                    $"restored={restoredPool?.Serialize() ?? "-"} reason={poolReason}",
                    0, readFen));
                result = new JieqiSetupResult(
                    $"{readFen} {(redToMoveNow ? 'w' : 'b')} {readPool.Serialize()} 0 1",
                    sides, 3, false,
                    $"红吃 {rc.R}/{rc.N}/{rc.B}/{rc.A}/{rc.C}/{rc.P} 未知{rc.Unknown}；" +
                    $"黑吃 {bc.R}/{bc.N}/{bc.B}/{bc.A}/{bc.C}/{bc.P} 未知{bc.Unknown}",
                    rc, bc, detectedOrientation ?? geometry.RedAtTop);
                JieqiNotice(read.Problem is null
                    ? $"[揭棋] 使用 {modelName}，已识别当前局面；如不正确请点「暂停并校正」。"
                    : $"[揭棋] 识别存在规则问题（{read.Problem}），请点「暂停并校正」修正。");
            }
            _jieqiLastSetup = result;
            // The review/calibration window's RedAtTop is the user's final direction
            // decision. Bind it to THIS window so a later same-game re-locate reuses it,
            // while a new game on the same window starts from a fresh image detection.
            _jieqiOrientation = new JieqiOrientationMemory(target.Id, target.Pid, result.RedAtTop);

            var corrections = CountBoardDiffs(read.ToBoard(), new JieqiRead(result.Fen.Split(' ')[0],
                [], 0, null, [], new double[90], false).ToBoard());
            if (corrections > 0 && result.SaveSamples)
            {
                _jieqiSamples ??= new JieqiSampleStore(JieqiSampleStore.DefaultDirectory);
                _ = _jieqiSamples.SaveAsync(new JieqiSample(frame.Png,
                    JieqiBoardClassifier.BoardFen(read.ToBoard()), result.Fen.Split(' ')[0],
                    corrections, read.Uncertain.Count, read.Error,
                    JieqiBoardClassifierWeb16.ModelSha256,
                    result.CapturesSummary, DateTime.Now));
            }

            var diagLevel = Enum.TryParse<JieqiDiagnosticLevel>(_preferences.JieqiDiagnosticLevel, true, out var parsed)
                ? parsed : JieqiDiagnosticLevel.Deep;
            var run = new JieqiDiagnosticRun(
                $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}",
                DateTimeOffset.Now.ToString("O"),
                typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "unknown",
                JieqiBoardClassifierWeb16.ModelSha256 ?? "none");
            var diagnostics = new JieqiDiagnosticSink(
                Path.Combine(AppDataPaths.Current.DataDirectory, "jieqi-history"), run, diagLevel);
            var fields = result.Fen.Split(' ');
            var pool = JieqiIdentityPool.TryParse(fields.ElementAtOrDefault(2))
                ?? throw new InvalidOperationException("身份池字段无效。");
            var redToMove = fields.ElementAtOrDefault(1) == "w";
            // The calibration produces both values; the two selectors on the takeover page
            // can override them before connecting. They used to be ignored here, so a choice
            // made on the page had no effect on the session at all and the loop sat waiting
            // for a side that never came to move.
            var controllerRed = JieqiPage.SelectedControllerRed;
            var sideToMoveRed = JieqiPage.SelectedTurnRed;
            // Seed the page from the calibration only when the user has not expressed a
            // preference of their own yet — the selectors keep their last position.
            if (!_jieqiPageSelectionTouched)
            {
                JieqiPage.ShowSelection(result.ControllerRed, redToMove);
                controllerRed = result.ControllerRed;
                sideToMoveRed = redToMove;
            }
            await StartJieqiSessionAsync(target, geometry, controllerRed, sideToMoveRed, pool, result,
                diagnostics, continueFrom ?? previousLine, read,
                clearSupersededState: rebuildFromCurrentBoard, newGame: freshGame).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { JieqiNotice("已取消揭棋同步。"); }
        catch (Exception ex) { JieqiNotice("揭棋同步未完成：" + ex.Message); }
        finally { _jieqiCalibrating = false; }
    }

    /// <summary>
    /// Stops the previous takeover loop and detaches its page binding. Called only from the
    /// two places that have FINISHED building a replacement session; a failed capture or
    /// verification never reaches here, so the old pause/correction entries stay usable.
    /// </summary>
    private async Task DetachJieqiForReplacementAsync()
    {
        await StopJieqiAsync().ConfigureAwait(true);
        UnbindJieqiSession();
    }

    /// <summary>
    /// Creates the session, connects it on the given position and binds the page. Shared by
    /// the recognised-connect path and the standard-opening fast path, so both get the same
    /// persistence, event wiring and auto-resume behaviour.
    /// </summary>
    private async Task StartJieqiSessionAsync(ExternalWindow target, BoardCalibration geometry,
        bool controllerRed, bool sideToMoveRed, JieqiIdentityPool pool, JieqiSetupResult result,
        JieqiDiagnosticSink? diagnostics = null, JieqiMoveLine? continueFrom = null,
        JieqiRead? knownRead = null, JieqiGame? adoptGame = null, bool clearSupersededState = false,
        bool newGame = false, JieqiTurnBudget? carriedBudget = null)
    {
        // A re-locate must resume the CURRENT root, not fall back to r1 and restore a
        // superseded ticket/baseline. Capture it before the old session is detached.
        var inheritedRoot = !clearSupersededState && !newGame && _jieqiSession is { } outgoing
            ? ((long?)outgoing.RootGeneration, outgoing.RootId)
            : ((long?)null, (string?)null);
        // Two-phase replacement: detach the previous session only now that its replacement
        // is about to be created. All verification happened before this call.
        await DetachJieqiForReplacementAsync().ConfigureAwait(true);
        // Every session comes through here. The engine is created ONCE and shared by the
        // session, Prepare, Search and disposal — a fresh process that starts directly with
        // New Game used to reach here with _jieqiEngine still null.
        var desktop = _externalDesktop ?? throw new InvalidOperationException("截图设备尚未初始化，无法建立接管会话。");
        var engine = _jieqiEngine ??= new JieqiEngineClient();
        diagnostics ??= CreateJieqiDiagnostics();
        var session = new JieqiTakeoverSession(desktop, engine,
            history: _jieqiHistory,
            detailedGlyphReader: JieqiRevealIdentity.OcrDetailed,
            tracedGlyphReader: JieqiRevealIdentity.OcrTraced,
            diagnostics: diagnostics,
            ticketStore: new JieqiInputTicketFileStore(
                Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-ticket-{target.Id}.json")))
        {
            InheritedBudget = carriedBudget,
            // A value tuple is never null, so `is { }` would always match and `Item1!.Value`
            // would throw when the generation is null (new game / clean root). Check the
            // nullable members themselves instead.
            InheritedRoot = inheritedRoot.Item1 is { } generation && inheritedRoot.Item2 is { } rootId
                ? (generation, rootId) : null
        };
        var settings = new EngineSettings(20, 2, 256, Math.Clamp(result.ThinkSeconds, 1, 30), 40)
        { UseDepthLimit = false };
        var calibration = geometry with { RedAtTop = result.RedAtTop };
        await session.ConnectAsync(target, calibration, controllerRed, sideToMoveRed, pool, settings,
            _externalPermissionLifetime.Token, correctedFen: result.Fen,
            continueFrom: continueFrom, knownRead: knownRead, adoptGame: adoptGame,
            newGame: newGame).ConfigureAwait(true);
        _jieqiSession = session;
        if (clearSupersededState)
        {
            // A superseded state means this position was explicitly rebuilt from a picture.
            // The marker travels with the baseline so a later "unchanged" is never mistaken
            // for proof that the discarded game continued.
            session.MarkRebuiltRoot();
            ClearJieqiBaseline(target.Id);
            ClearJieqiVisualBaseline(target.Id);
            ClearJieqiPersistence(target.Id);
        }
        SaveJieqiPersistence(target.Id, target.Title, result, session.Game);
        SaveJieqiBaseline(target.Id, session.LogicalBaseline());
        SaveJieqiVisualBaseline(target.Id, session.VisualBaseline);
        session.StateChanged += () => Dispatcher.UIThread.Post(() =>
        {
            // Always use the setup result of the CURRENT session, captured in a
            // field, so a re-locate cannot keep writing the first result's metadata.
            if (_jieqiSession is { } live && live.Target is { } liveTarget && _jieqiLastSetup is { } setup)
            {
                SaveJieqiPersistence(liveTarget.Id, liveTarget.Title, setup, live.Game);
                // The logical and visual baselines are written on every state change, so an
                // interruption at any moment leaves a position that can be checked for
                // continuity, with the accepted frame's pixels as the historical reference.
                SaveJieqiBaseline(liveTarget.Id, live.LogicalBaseline());
                SaveJieqiVisualBaseline(liveTarget.Id, live.VisualBaseline);
            }
            RefreshJieqiPage();
        });
        JieqiPage.Bind(session);
        JieqiNotice($"[揭棋] 已连接，可开始接管。暗子 红{JieqiGame.CountDark(session.Game.Board, true)}/黑{JieqiGame.CountDark(session.Game.Board, false)}。");
    }

    /// <summary>
    /// Resumes a session on a position already proven to be a legal successor of the saved
    /// one. Nothing is re-sent: the moves that happened while the loop was away are already
    /// on the board and in the reconstructed game, so recovery only has to re-establish the
    /// visual baseline and hand control back.
    /// </summary>
    private async Task ResumeFromContinuityAsync(ExternalWindow target, ExternalFrame frame,
        BoardCalibration geometry, JieqiGame saved, JieqiContinuityResult continuity,
        JieqiLogicalBaseline baseline, JieqiRead read, JieqiTurnBudget? carriedBudget = null)
    {
        var desktop = _externalDesktop ?? throw new InvalidOperationException("截图设备尚未初始化，无法恢复接管。");
        // Two-phase replacement: this path is only reached after the current frame was
        // proven to continue the saved position, so detaching the old session is safe here.
        await DetachJieqiForReplacementAsync().ConfigureAwait(true);
        var engine = _jieqiEngine ??= new JieqiEngineClient();
        var session = new JieqiTakeoverSession(desktop, engine,
            history: _jieqiHistory,
            detailedGlyphReader: JieqiRevealIdentity.OcrDetailed,
            tracedGlyphReader: JieqiRevealIdentity.OcrTraced,
            diagnostics: CreateJieqiDiagnostics(),
            ticketStore: new JieqiInputTicketFileStore(
                Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-ticket-{target.Id}.json")))
        {
            InheritedBudget = carriedBudget,
            // Continuity recovery keeps the SAME root (it extends the confirmed history).
            InheritedRoot = (baseline.RootGeneration, baseline.RootId)
        };
        var settings = new EngineSettings(20, 2, 256, 3, 40) { UseDepthLimit = false };
        var calibration = geometry with { RedAtTop = baseline.LastMarker is null
            ? geometry.RedAtTop : geometry.RedAtTop };
        // Connect on the recovered position and KEEP the confirmed history. The old code
        // used recovered.CurrentFen() as a brand-new StartFen with empty move tokens, which
        // silently dropped every move recovered from the gap. The engine must receive the
        // ORIGINAL start plus the full token sequence (confirmed moves + recovered path).
        var recovered = continuity.Reached ?? saved;
        var pool = JieqiIdentityPool.TryParse(recovered.Pool.Serialize())!;
        await session.ConnectAsync(target, calibration, JieqiPage.SelectedControllerRed,
            recovered.RedToMove, pool, settings, _externalPermissionLifetime.Token,
            correctedFen: recovered.CurrentFen(), knownRead: read,
            adoptGame: continuity.Reached).ConfigureAwait(true);
        _jieqiSession = session;
        if (baseline.RootKind == "Rebuilt") session.MarkRebuiltRoot();
        // ConnectAsync may have paused because an unconfirmed ticket cannot be proven from
        // this position. That pause is the truth; adopting the continuity would overwrite it
        // with "Connected" and pretend an unverified input was settled.
        if (session.Phase is JieqiPhase.PausedVerification or JieqiPhase.PausedAmbiguity)
        {
            session.StateChanged += () => Dispatcher.UIThread.Post(RefreshJieqiPage);
            JieqiPage.Bind(session);
            SaveJieqiBaseline(target.Id, session.LogicalBaseline());
            JieqiNotice($"[揭棋] 连续性已证明，但输入票据仍未确认，已保持暂停：{session.Status}");
            return;
        }
        // The observation the pixel baseline is built from must be this frame, and the marker
        // currently on screen belongs to whatever happened while we were away: it is consumed
        // as a reference, never treated as a fresh move.
        var observation = BoardObservation.Read(frame, calibration);
        session.AdoptContinuity(continuity, frame, observation, baseline.LastMarker);
        // The recovered game carries the WHOLE capture record: the moves replayed out of the
        // saved baseline were applied with their known victim identities. Writing zeros here
        // threw that away, and the persisted record is what a later connect rebuilds the pool
        // from — so a captured advisor came back as "still available" and the next confirmed
        // advisor of that kind was refused as a third one. Take the counts from the game that
        // was actually adopted, never from a blank literal.
        var (recoveredRed, recoveredBlack) = session.CurrentCaptures();
        _jieqiLastSetup = new JieqiSetupResult(recovered.CurrentFen(),
            JieqiPage.SelectedControllerRed, 3, false, "按连续性验证恢复",
            recoveredRed, recoveredBlack,
            calibration.RedAtTop);
        SaveJieqiPersistence(target.Id, target.Title, _jieqiLastSetup, session.Game);
        SaveJieqiBaseline(target.Id, session.LogicalBaseline());
        SaveJieqiVisualBaseline(target.Id, session.VisualBaseline);
        session.StateChanged += () => Dispatcher.UIThread.Post(RefreshJieqiPage);
        JieqiPage.Bind(session);
        JieqiNotice($"[揭棋] 已恢复接管：{continuity.Reason}。当前轮到" +
            $"{(session.Game.RedToMove ? "红" : "黑")}方。");
    }

    /// <summary>Retires a persisted input ticket when the recorded line is discarded. The
    /// ticket's move may or may not have reached the page; it is kept as Rejected with a
    /// reason so the user can see why it will never be reissued on the new root.</summary>
    private static void RetireJieqiTicketForRebuild(long windowId)
    {
        var path = Path.Combine(AppDataPaths.Current.DataDirectory, $"jieqi-ticket-{windowId}.json");
        var store = new JieqiInputTicketFileStore(path);
        if (store.Load() is not { } ticket) return;
        if (ticket.Status is JieqiInputTicketStatus.Confirmed or JieqiInputTicketStatus.Rejected) return;
        // Retire the ticket from the ACTIVE set without rewriting its execution result: an
        // Uncertain move stays Uncertain in the audit. The retirement flag is what stops a
        // reconnect from restoring it as a blocker for the new root.
        store.Save(ticket.RetireForRootReset());
    }

    private JieqiDiagnosticSink CreateJieqiDiagnostics()
    {
        var level = Enum.TryParse<JieqiDiagnosticLevel>(_preferences.JieqiDiagnosticLevel, true, out var parsed)
            ? parsed : JieqiDiagnosticLevel.Deep;
        var run = new JieqiDiagnosticRun(
            $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}",
            DateTimeOffset.Now.ToString("O"),
            typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "unknown",
            JieqiBoardClassifierWeb16.ModelSha256 ?? "none");
        return new JieqiDiagnosticSink(
            Path.Combine(AppDataPaths.Current.DataDirectory, "jieqi-history"), run, level);
    }

    private async Task StartJieqiAsync()
    {
        var session = _jieqiSession;
        if (session is null) { JieqiNotice("先连接并完成揭棋校对。"); return; }
        if (_jieqiRunning) return;
        _jieqiCancellation = new CancellationTokenSource();
        _jieqiRunning = true;
        var token = _jieqiCancellation.Token;
        var recoveries = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                _jieqiTask = session.RunAsync(token);
                RefreshJieqiPage();
                await _jieqiTask.ConfigureAwait(true);
                // A pause that a re-locate can answer must NOT be handed to the player.
                // The loop stops for two different reasons: something the screen can settle
                // by re-reading it (a board that moved on, an unconfirmed submission whose
                // anchor went stale), and something only a person can settle (a reveal no
                // reader could name). Only the first is retried automatically, and only a
                // bounded number of times for the same game.
                if (token.IsCancellationRequested) break;
                if (session.Phase is not (JieqiPhase.PausedVerification or JieqiPhase.PausedAmbiguity))
                    break;
                if (recoveries >= AutomaticRecoveryLimit) break;
                if (session.PendingRevealCells is { Count: > 0 }) break;  // a person must name it
                recoveries++;
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "auto-recovery",
                    $"第 {recoveries}/{AutomaticRecoveryLimit} 次自动重新定位：{session.Status}",
                    session.Game.TotalPly, session.Game.CurrentFen()));
                JieqiNotice($"[揭棋] 自动恢复（第 {recoveries}/{AutomaticRecoveryLimit} 次）：重新捕获并定位当前画面…");
                // Re-locate keeps the recorded line, the pool and the capture ledger; it is
                // not a new game. The connect flow proves continuity or rebuilds a mid-game
                // root from the CURRENT frame — both are re-locations of this same game.
                // The turn clock travels with it: a re-location must not hand the move a
                // fresh 30 s, which would let one move spend the budget twice.
                await ConnectJieqiExternalAsync(session.Target, carriedBudget: session.TurnBudget)
                    .ConfigureAwait(true);
                var resumed = _jieqiSession;
                if (resumed is null || resumed.Phase is not (JieqiPhase.Connected or JieqiPhase.Observing))
                {
                    JieqiNotice("[揭棋] 自动恢复未能重建可信局面，已暂停等待人工核对。");
                    break;
                }
                session = resumed;
            }
        }
        catch (Exception ex)
        {
            JieqiNotice("[揭棋] 接管异常：" + ex.Message);
        }
        finally
        {
            _jieqiRunning = false;
            RefreshJieqiPage();
        }
    }

    /// <summary>How many automatic re-locations one takeover start may spend. Each one
    /// re-captures and re-reads the whole board, so an unbounded retry would loop on a
    /// problem that re-reading cannot fix.</summary>
    private const int AutomaticRecoveryLimit = 2;

    private void StopJieqi()
    {
        try { _jieqiCancellation?.Cancel(); } catch { }
        _jieqiRunning = false;
        RefreshJieqiPage();
    }

    /// <summary>Cancel and await the jieqi loop, then release only the jieqi engine.</summary>
    private async Task StopJieqiAsync()
    {
        StopJieqi();
        var task = _jieqiTask;
        if (task is not null)
        {
            try { await task; } catch { }
        }
        _jieqiTask = null;
        var engine = _jieqiEngine;
        if (engine is not null) await engine.ReleaseResourcesAsync();
    }

    /// <summary>Called from MainWindow cleanup.</summary>
    private async Task CleanupJieqiAsync()
    {
        await StopJieqiAsync();
        if (_jieqiHistory is not null) await _jieqiHistory.DisposeAsync();
    }

    /// <summary>
    /// Re-location orientation: score BOTH directions on this frame. The remembered flag
    /// is only a tie-breaker. A direction loses on a missing/duplicate king, on more
    /// uncertain cells, or on a larger read error; a provable continuity with the saved
    /// line is a strong bonus. If neither direction yields canonical kings, return null so
    /// the caller keeps the old session and asks for a correction instead of installing a
    /// mirrored board.
    /// </summary>
    private async Task<bool?> ChooseRelocationOrientationAsync(CapturedPixels pixels,
        BoardCalibration geometry, bool? remembered, JieqiLogicalBaseline baseline, ExternalWindow target)
    {
        var saved = baseline.Restore();
        var candidates = new List<(bool RedAtTop, JieqiRead Read, long Score)>();
        foreach (var direction in new[] { false, true })
        {
            JieqiRead read;
            try
            {
                read = await JieqiBoardClassifier.ReadWeb16Async(pixels,
                    geometry with { RedAtTop = direction }, false,
                    _externalPermissionLifetime.Token).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now,
                    "orientation-read-failed", $"redAtTop={direction} {ex.Message}", 0, "", null,
                    "orientation-read-failed"));
                continue;
            }
            var board = read.ToBoard();
            var kings = JieqiOrientationPolicy.HasCanonicalKings(board);
            JieqiContinuityResult? continuity = null;
            if (saved is not null && kings)
                continuity = await Task.Run(() => JieqiContinuity.Check(saved, board,
                    baseline.LastMarker ?? baseline.LastCommittedOrigin),
                    _externalPermissionLifetime.Token).ConfigureAwait(true);
            var score = (kings ? 0L : 1_000_000L)
                + read.Uncertain.Count * 10L
                + (long)(read.Error * 1000)
                + (continuity?.CanResume == true ? -100_000L : 0L)
                + (remembered == direction ? -1L : 0L);
            candidates.Add((direction, read, score));
            _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now, "orientation-candidate",
                $"redAtTop={direction} kings={kings} uncertain={read.Uncertain.Count} " +
                $"error={read.Error:F3} continuity={continuity?.Verdict.ToString() ?? "none"} score={score}",
                baseline.TotalPly, read.BoardFen, null, "orientation-candidate"));
        }
        if (candidates.Count == 0) return remembered;
        var best = candidates.OrderBy(c => c.Score).First();
        if (!JieqiOrientationPolicy.HasCanonicalKings(best.Read.ToBoard()))
        {
            _jieqiHistory?.AppendAsync(new JieqiHistoryEvent(DateTimeOffset.Now,
                "orientation-none", "两个方向都没有完整的明帅/将；保留旧会话", baseline.TotalPly,
                best.Read.BoardFen, null, "orientation-none"));
            JieqiNotice("[揭棋] 重新定位：两个方向都没有读到完整的明帅/将，已保留旧会话；" +
                "请用「暂停并校正」确认方向后再继续。");
            return null;
        }
        return best.RedAtTop;
    }

    private static int CountBoardDiffs(char[,] recognized, char[,] corrected)
    {
        var count = 0;
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
            if (recognized[r, f] != corrected[r, f]) count++;
        return count;
    }
}
