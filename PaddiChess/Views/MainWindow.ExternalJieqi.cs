using Avalonia.Interactivity;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.Engine;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Services;

namespace PaddiXiangqi.Views;

/// <summary>
/// Jieqi mode wiring for the external takeover page. A mode selector dispatches the
/// shared connect/start/stop buttons between the normal-xiangqi flow (untouched) and the
/// jieqi flow, which runs its own recognition read, the confirmation/correction window,
/// and a <see cref="JieqiTakeoverSession"/> driven by the bundled AB-JChess engine.
/// </summary>
public partial class MainWindow
{
    private JieqiTakeoverSession? _jieqiSession;
    private JieqiEngineClient? _jieqiEngine;
    private JieqiSampleStore? _jieqiSamples;

    /// <summary>Snapshot of the last confirmed jieqi session for one target window, so an
    /// app restart can restore the capture records and identity pools that a fresh board
    /// read cannot recover by itself.</summary>
    private sealed record JieqiSessionPersistence(
        long WindowId, string WindowTitle, bool ControllerRed, int ThinkSeconds,
        JieqiCaptureState RedCaptures, JieqiCaptureState BlackCaptures,
        string StartFen, string MoveTokens, string Pool, DateTime SavedAt);

    private static string PersistencePath(long windowId) =>
        Path.Combine(PaddiXiangqi.Services.AppDataPaths.Current.DataDirectory, $"jieqi-session-{windowId}.json");

    private void SaveJieqiPersistence(long windowId, string title, JieqiSetupResult result, JieqiGame game)
    {
        try
        {
            var record = new JieqiSessionPersistence(windowId, title, result.ControllerRed, result.ThinkSeconds,
                result.RedCaptures, result.BlackCaptures, game.StartFen, game.UciMoveList,
                game.Pool.Serialize(), DateTime.Now);
            File.WriteAllText(PersistencePath(windowId),
                System.Text.Json.JsonSerializer.Serialize(record));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JieqiSessionPersistence? LoadJieqiPersistence(long windowId)
    {
        try
        {
            var path = PersistencePath(windowId);
            if (!File.Exists(path)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<JieqiSessionPersistence>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
    private Task? _jieqiTask;
    private CancellationTokenSource? _jieqiCancellation;
    private bool ExternalJieqiMode => ExternalGameModeBox.SelectedIndex == 1;

    private void ExternalModeConnect_Click(object? sender, RoutedEventArgs e)
    {
        if (ExternalJieqiMode) _ = ConnectJieqiExternalAsync(); else ExternalConnect_Click(sender, e);
    }

    private void ExternalModeStart_Click(object? sender, RoutedEventArgs e)
    {
        if (ExternalJieqiMode) _ = StartJieqiAsync(); else ExternalStart_Click(sender, e);
    }

    private void ExternalModeStop_Click(object? sender, RoutedEventArgs e)
    {
        if (ExternalJieqiMode) StopJieqi(); else ExternalStop_Click(sender, e);
    }

    private void ExternalModeResync_Click(object? sender, RoutedEventArgs e)
    {
        if (!ExternalJieqiMode) { ExternalResync_Click(sender, e); return; }
        StopJieqi();
        _ = ConnectJieqiExternalAsync();
    }

    private void ExternalModeDisconnect_Click(object? sender, RoutedEventArgs e)
    {
        if (!ExternalJieqiMode) { ExternalDisconnect_Click(sender, e); return; }
        StopJieqi();
        _jieqiSession = null;
        _ = (_jieqiEngine?.ReleaseResourcesAsync()) ?? Task.CompletedTask;
        ExternalConnectionText.Text = "未连接";
        ExternalStatusText.Text = "已断开揭棋会话。";
        RefreshExternalControls();
    }

    private async Task ConnectJieqiExternalAsync()
    {
        if (_externalRunning || _externalCalibrating || _closing) return;
        if (!await EnsureExternalPermissionsAsync()) return;
        var target = ExternalWindowBox.SelectedItem as ExternalWindow;
        if (target == null) { ExternalStatusText.Text = "先选择要接管的窗口。"; return; }
        if (_externalDesktop == null) return;
        _externalCalibrating = true;
        try
        {
            ExternalStatusText.Text = "正在读取揭棋棋盘…";
            var frame = await _externalDesktop.CaptureAsync(target, _externalPermissionLifetime.Token);
            var geometry = await Task.Run(() => BoardLocator.Locate(frame), _externalPermissionLifetime.Token)
                ?? throw new InvalidOperationException("没有找到可靠棋盘，请检查目标窗口或使用普通模式的定位流程。");
            var pixels = frame.Pixels ?? CapturedPixels.DecodePng(frame.Png);
            // Model is chosen by game mode, never by the user: this is the jieqi path,
            // so it ALWAYS uses the PC/web 16-class Web16 model. A missing or invalid
            // Web16 model throws (no silent fallback to the ordinary model, whose 'x'
            // means something different). The old JieqiUseWeb16Model preference is
            // intentionally ignored so old user configs cannot switch jieqi off Web16.
            const bool web16 = true;
            JieqiRead read;
            try
            {
                // A red-at-top target window used to be read as if black were on top,
                // so the review board was mirrored and the user clicked from memory.
                // The model can verify the canonical king layout, so ask it to.
                read = await JieqiBoardClassifier.ReadWeb16Async(pixels, geometry, detectOrientation: true,
                    _externalPermissionLifetime.Token);
            }
            catch (IOException ex)
            {
                ExternalStatusText.Text = "电脑版揭棋模型加载失败：" + ex.Message + "（未回退到普通象棋模型）";
                return;
            }
            // The read reports the orientation it settled on; carry it into the review
            // window and the session calibration so pixels and board agree from the start.
            geometry = geometry with { RedAtTop = read.RedAtTop };
            var modelName = JieqiBoardClassifierWeb16.ModelName;
            Dispatcher.UIThread.Post(() => ExternalStatusText.Text =
                $"[揭棋] 使用 {modelName}，校对识别完成，请确认局面与吃子信息。");
            var restored = LoadJieqiPersistence(target.Id);
            var setup = new JieqiSetupWindow(read, suggestRedToMove: true, _preferences.JieqiSampleCollection,
                restored?.RedCaptures, restored?.BlackCaptures, modelName, frame.Png, geometry);
            var result = await setup.ShowDialog<JieqiSetupResult?>(this);
            if (result is null) { ExternalStatusText.Text = "已取消揭棋连接。"; return; }

            // Failure-sample collection: only when the user corrected the recognition and
            // consented. Stays on this machine, bounded by the store's retention cap.
            var corrections = CountBoardDiffs(read.ToBoard(), new JieqiRead(result.Fen.Split(' ')[0],
                [], 0, null, [], new double[90], false).ToBoard());
            if (corrections > 0 && result.SaveSamples)
            {
                _jieqiSamples ??= new JieqiSampleStore(JieqiSampleStore.DefaultDirectory);
                _ = _jieqiSamples.SaveAsync(new JieqiSample(frame.Png,
                    JieqiBoardClassifier.BoardFen(read.ToBoard()), result.Fen.Split(' ')[0],
                    corrections, read.Uncertain.Count, read.Error,
                    web16 ? JieqiBoardClassifierWeb16.ModelSha256 : LocalBoardClassifier.ModelSha256,
                    result.CapturesSummary, DateTime.Now));
            }

            _jieqiEngine ??= new JieqiEngineClient();
            var session = new JieqiTakeoverSession(_externalDesktop, _jieqiEngine,
                useV2Model: false, rescueDarks: _preferences.JieqiRescueDarks,
                useWeb16Model: true);
            session.PhaseChanged += (_, status) => Dispatcher.UIThread.Post(() =>
                ExternalStatusText.Text = $"[揭棋] {status}");
            var fields = result.Fen.Split(' ');
            var pool = JieqiIdentityPool.TryParse(fields.ElementAtOrDefault(2))
                ?? throw new InvalidOperationException("身份池字段无效。");
            var redToMove = fields.ElementAtOrDefault(1) == "w";
            var settings = new EngineSettings(20, 2, 256, Math.Clamp(result.ThinkSeconds, 1, 30), 40)
            { UseDepthLimit = false };
            // Pass the user-corrected board so ConnectAsync adopts it instead of
            // re-running recognition (which still misses the revealed king/general).
            // The review window's flip choice is authoritative for calibration too.
            var calibration = geometry with { RedAtTop = result.RedAtTop };
            await session.ConnectAsync(target, calibration, result.ControllerRed, redToMove, pool, settings,
                _externalPermissionLifetime.Token, correctedFen: result.Fen);
            _jieqiSession = session;
            // The review window's ControllerBox/TurnBox are the source of truth used by
            // ConnectAsync. Mirror them into the main-window selectors so the UI matches
            // the live session and later manual changes take effect.
            _externalChangingSide = true;
            _externalChangingTurn = true;
            try
            {
                ExternalSideBox.SelectedIndex = result.ControllerRed ? 0 : 1;
                ExternalTurnBox.SelectedIndex = redToMove ? 0 : 1;
                ExternalAutoTurnCheck.IsChecked = true;
                ExternalAutoSideCheck.IsChecked = false;
            }
            finally { _externalChangingSide = false; _externalChangingTurn = false; }
            SaveJieqiPersistence(target.Id, target.Title, result, session.Game);
            session.StateChanged += () => Dispatcher.UIThread.Post(() =>
            {
                if (_jieqiSession is { } live && live.Target is { } liveTarget)
                    SaveJieqiPersistence(liveTarget.Id, liveTarget.Title, result, live.Game);
            });
            ExternalConnectionText.Text = "已连接 · 揭棋";
            SetJieqiControls();
            ExternalStatusText.Text = $"[揭棋] 校对完成，可开始接管。暗子 红{JieqiGame.CountDark(session.Game.Board, true)}/黑{JieqiGame.CountDark(session.Game.Board, false)}。";
        }
        catch (OperationCanceledException) { ExternalStatusText.Text = "已取消揭棋同步。"; }
        catch (Exception ex) { ExternalStatusText.Text = "揭棋同步未完成：" + ex.Message; }
        finally { _externalCalibrating = false; RefreshExternalControls(); }
    }

    private async Task StartJieqiAsync()
    {
        var session = _jieqiSession;
        if (session is null) { ExternalStatusText.Text = "先连接并完成揭棋校对。"; return; }
        _jieqiCancellation = new CancellationTokenSource();
        _externalRunning = true;
        SetJieqiControls();
        var token = _jieqiCancellation.Token;
        _jieqiTask = session.RunAsync(token);
        try
        {
            await _jieqiTask.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ExternalStatusText.Text = "[揭棋] 接管异常：" + ex.Message;
        }
        finally
        {
            _externalRunning = false;
            SetJieqiControls();
        }
    }

    private void StopJieqi()
    {
        try { _jieqiCancellation?.Cancel(); } catch { }
        _externalRunning = false;
        SetJieqiControls();
    }

    private static int CountBoardDiffs(char[,] recognized, char[,] corrected)
    {
        var count = 0;
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
            if (recognized[r, f] != corrected[r, f]) count++;
        return count;
    }

    private void SetJieqiControls()
    {
        var connected = _jieqiSession is not null;
        var running = _externalRunning;
        ExternalStartButton.IsEnabled = connected && !running;
        ExternalStopButton.IsEnabled = connected && running;
        ExternalResyncButton.IsVisible = connected;
        ExternalDisconnectButton.IsVisible = connected;
        ExternalConnectButton.IsEnabled = !running;
        var phase = _jieqiSession?.Phase;
        ExternalConnectionText.Text = phase switch
        {
            JieqiPhase.Finished => "已结束 · 揭棋",
            JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification => "已暂停 · 需人工核对",
            _ when running => "接管中 · 揭棋",
            _ when connected => "已连接 · 揭棋",
            _ => ExternalConnectionText.Text
        };
        if (connected && _jieqiSession is { } session)
        {
            var side = session.ControllerRed ? "红" : "黑";
            var pool = session.Game.Pool.Serialize();
            ExternalMetricsText.Text = $"揭棋 · {side}方接管 · {session.Game.TotalPly} 手 · 池 {pool}";
        }
    }
}
