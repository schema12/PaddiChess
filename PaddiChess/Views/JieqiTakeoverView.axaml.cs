using Avalonia.Controls;
using Avalonia.Interactivity;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Views;

/// <summary>
/// Jieqi takeover page. Owns its board, turn badge, identity pools, move list and
/// control row; it never reads or writes MainWindow state directly. Everything it
/// shows comes from a <see cref="JieqiTakeoverState"/> projection, which can be a
/// live session's or a fixed fixture's.
///
/// The control is intentionally usable with no session: <see cref="LoadFixture"/>
/// renders any phase for previews and screenshot tests, and every command is
/// suppressed while <see cref="Bind"/> has not attached a real session.
/// </summary>
public partial class JieqiTakeoverView : UserControl
{
    private readonly JieqiTakeoverViewModel _model = new();
    private JieqiGame? _board;
    private IReadOnlyList<ExternalWindow> _windows = [];
    private ExternalWindow? _selectedWindow;
    // Connection feedback (permission check, model load, review result, errors) is
    // written here by the bridge. It is distinct from the session Status projection:
    // rendering a state must not wipe an in-flight progress or error message.
    private string? _notice;
    // The in-place calibration draft. While it is open, the board shows this draft and no
    // live session is driving it: the host stops the loop before handing us the position.
    private PositionEditorState? _calibrationDraft;
    private bool _calibrating;
    // Candidate confirmation state: the set the host pushed and the player's picks so far.
    private JieqiCandidateSet _candidates = JieqiCandidateSet.Empty;
    private readonly Dictionary<string, char> _confirmed = new();
    private string? _activeCandidateCell;
    // The MoveStepId the current confirmation belongs to: a refresh of the same step must
    // keep the player's picks, a different step starts a fresh confirmation.
    private int _candidateVersion;
    // Set while the host is applying the confirmed identities, so a second click cannot
    // submit the same confirmation twice.
    private bool _applyBusy;
    // The most recent operation result (success or failure layer) shown while paused.
    private string? _operationFeedback;
    // Rebuilding a root discards the recorded line, so it takes two clicks: the first asks,
    // the second confirms. Any other action clears it.
    private bool _rebuildArmed;

    /// <summary>Raised when the user asks to connect, refresh windows, start, stop,
    /// relocate or change side/turn.</summary>
    public event EventHandler<JieqiViewCommand>? CommandRequested;

    public JieqiTakeoverView()
    {
        InitializeComponent();
        _model.Changed += Render;
        Render();
    }

    /// <summary>True when a real session is attached; previews leave it false.</summary>
    public bool IsBound { get; private set; }

    /// <summary>The projection currently rendered (fixture or live).</summary>
    public JieqiTakeoverState CurrentState => _model.Snapshot;

    /// <summary>The window the user picked, used by the bridge when connecting.</summary>
    public ExternalWindow? SelectedWindow => _selectedWindow;

    /// <summary>Shows connection feedback that is not part of a session projection.</summary>
    public void SetNotice(string message)
    {
        _notice = message;
        RenderStatusLine();
    }

    /// <summary>
    /// Fills the target-window picker. Called by the bridge after enumerating windows;
    /// previews can pass a short synthetic list so the row is still renderable.
    /// </summary>
    public void SetWindowChoices(IReadOnlyList<ExternalWindow> windows, long? preferredId = null)
    {
        _windows = windows ?? [];
        var keep = WindowBox.SelectedIndex >= 0 && WindowBox.SelectedIndex < _windows.Count
            ? _windows[WindowBox.SelectedIndex].Id
            : preferredId;
        WindowBox.ItemsSource = _windows.Select(w => w.Title).ToArray();
        var index = _windows.ToList().FindIndex(w => w.Id == keep);
        if (index < 0 && _windows.Count > 0 && preferredId is null)
            index = _windows.ToList().FindIndex(w => w.Title.Contains("象棋", StringComparison.OrdinalIgnoreCase));
        WindowBox.SelectedIndex = index >= 0 ? index : (_windows.Count > 0 ? 0 : -1);
    }

    /// <summary>The projection currently rendered (fixture or live).</summary>
    private void SyncSelectedWindow()
    {
        _selectedWindow = WindowBox.SelectedIndex >= 0 && WindowBox.SelectedIndex < _windows.Count
            ? _windows[WindowBox.SelectedIndex]
            : null;
    }

    /// <summary>Preview/test seam: render a projection without any session behind it.</summary>
    public void LoadFixture(JieqiTakeoverState state)
    {
        IsBound = false;
        ApplyState(state);
    }

    /// <summary>Attaches the page to a live session projection.</summary>
    public void Bind(JieqiTakeoverSession session)
    {
        IsBound = true;
        ApplyState(session.Project());
    }

    public void ApplyState(JieqiTakeoverState state)
    {
        _model.Apply(state);
        // The board renders from the same projection the text does, so a fixture and
        // a live session can never disagree about what is on the board. The projection
        // carries the engine's own replay input (start FEN plus tokens), so the board
        // keeps the same move history the page lists instead of a bare FEN.
        if (state.CurrentFen.Length > 0)
        {
            _board ??= new JieqiGame();
            if (!TryReplay(state, _board))
            {
                // Inconsistent projection: fall back to the plain position. The page
                // still renders; only the history-backed board is unavailable.
                _board.LoadFen(state.CurrentFen);
            }
            Board.JieqiGame = _board;
            Board.SetupBoard = null;
        }
        else
        {
            Board.JieqiGame = null;
            _board = null;
        }
        ApplyDisplayOrientation(state.ControllerRed);
        Render();
    }

    // The user's explicit flip wins over the default "controller at the bottom". It is a
    // display-only state: it never touches BoardCalibration.RedAtTop, the sampling order,
    // the engine FEN or the move record.
    private bool _manualFlip;
    private bool? _lastControllerRed;

    /// <summary>Default: the controller sits at the bottom of the board. A manual flip
    /// overrides it until the controller side changes.</summary>
    private void ApplyDisplayOrientation(bool controllerRed)
    {
        if (_lastControllerRed != controllerRed)
        {
            _manualFlip = false; // a new controller side resets to the default
            _lastControllerRed = controllerRed;
        }
        var flipped = _manualFlip ? controllerRed : !controllerRed;
        if (Board.Flipped != flipped) { Board.Flipped = flipped; Board.Refresh(); }
        Editor?.SetFlipped(flipped);
        if (FlipButton is not null) FlipButton.Content = flipped ? "黑方在下" : "红方在下";
    }

    /// <summary>Manual flip button: switches the display only, both boards together.</summary>
    private void FlipDisplay_Click(object? sender, RoutedEventArgs e)
    {
        _manualFlip = !_manualFlip;
        var state = _model.Snapshot;
        var flipped = _manualFlip ? state.ControllerRed : !state.ControllerRed;
        Board.Flipped = flipped;
        Board.Refresh();
        Editor?.SetFlipped(flipped);
        if (FlipButton is not null) FlipButton.Content = flipped ? "黑方在下" : "红方在下";
    }

    /// <summary>Host pushes the unresolved cells for manual confirmation.</summary>
    public void ShowCandidates(JieqiCandidateSet set)
    {
        var sameStep = set.Cells.Count > 0 && set.Version == _candidateVersion &&
                       _candidates.Cells.Select(c => c.Uci).SequenceEqual(set.Cells.Select(c => c.Uci));
        _candidates = set;
        if (!sameStep)
        {
            _confirmed.Clear();
            _candidateVersion = set.Version;
            _activeCandidateCell = set.Cells.FirstOrDefault()?.Uci;
            _operationFeedback = null;
        }
        else if (_activeCandidateCell is null || set.Cells.All(c => c.Uci != _activeCandidateCell))
            _activeCandidateCell = set.Cells.FirstOrDefault()?.Uci;
        _model.HasCandidateCells = set.Cells.Count > 0;
        RenderCandidates();
        // The pause line names the panel that just appeared.
        RenderStatusLine();
    }

    public void HideCandidates()
    {
        _candidates = JieqiCandidateSet.Empty;
        _confirmed.Clear();
        _candidateVersion = 0;
        _activeCandidateCell = null;
        _applyBusy = false;
        _model.HasCandidateCells = false;
        RenderCandidates();
        RenderStatusLine();
    }

    /// <summary>Host calls this when an apply starts/finishes so the button is disabled
    /// and a second click cannot submit the same confirmation again.</summary>
    public void SetApplyBusy(bool busy)
    {
        _applyBusy = busy;
        RenderCandidates();
    }

    /// <summary>Result of the most recent manual apply, shown on the paused status line
    /// even while the session's own pause reason is older.</summary>
    public void SetOperationFeedback(string? feedback)
    {
        _operationFeedback = feedback;
        RenderStatusLine();
    }

    /// <summary>What the player has confirmed so far, keyed by UCI.</summary>
    public IReadOnlyDictionary<string, char> ConfirmedIdentities => _confirmed;

    private void RenderCandidates()
    {
        if (CandidateCard is null) return;
        var show = _candidates.Cells.Count > 0;
        CandidateCard.IsVisible = show;
        // The chip list and the board must point at the SAME square. "第10行第6列" alone
        // made the player count rows; highlighting the square closes that loop, and changing
        // the active chip moves the highlight with it.
        if (Board is not null)
        {
            Board.Selected = show && Square.TryParseUci(_activeCandidateCell ?? "", out var active)
                ? active : null;
            Board.Refresh();
        }
        if (!show) return;
        CandidateCountText.Text = $"已确认 {_confirmed.Count}/{_candidates.Cells.Count} 格";
        CandidateCellChips.Children.Clear();
        foreach (var cell in _candidates.Cells)
        {
            var done = _confirmed.ContainsKey(cell.Uci);
            var active = cell.Uci == _activeCandidateCell;
            var button = new Button
            {
                Content = (done ? "✓ " : "") + cell.Label + (done ? $" = {_confirmed[cell.Uci]}" : ""),
                FontSize = 11, Padding = new Avalonia.Thickness(8, 4),
                Background = active ? Avalonia.Media.Brush.Parse("#FCE9B6") : null
            };
            var uci = cell.Uci;
            button.Click += (_, _) => { _activeCandidateCell = uci; RenderCandidates(); };
            CandidateCellChips.Children.Add(button);
        }
        CandidateOptions.Children.Clear();
        var current = _candidates.Cells.FirstOrDefault(c => c.Uci == _activeCandidateCell)
            ?? _candidates.Cells[0];
        CandidateTitle.Text = $"待确认：{current.Label}";
        var detail = new TextBlock
        {
            Text = (string.IsNullOrEmpty(current.OcrText)
                ? "OCR：无结果"
                : $"OCR：{current.OcrText} {current.OcrConfidence:P0}") +
                (current.Note is null ? "" : $" · {current.Note}"),
            FontSize = 11, Foreground = Avalonia.Media.Brush.Parse("#7A5C12"), TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        CandidateOptions.Children.Add(detail);
        var row = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        foreach (var option in current.Options)
        {
            var label = option.Identity == '\0' ? option.Label : $"{option.Label} {option.ModelProbability:P0}";
            var button = new Button
            {
                Content = label, FontSize = 12, Padding = new Avalonia.Thickness(10, 5),
                IsEnabled = option.PoolAvailable
            };
            Avalonia.Controls.ToolTip.SetTip(button, option.DisabledReason ?? option.Label);
            if (!option.PoolAvailable) button.Opacity = 0.55;
            var uci = current.Uci;
            var identity = option.Identity;
            button.Click += (_, _) => ConfirmCell(uci, identity);
            row.Children.Add(button);
        }
        CandidateOptions.Children.Add(row);
        if (_confirmed.Count > 0)
        {
            var apply = new Button
            {
                Content = _applyBusy ? "正在应用…"
                    : _confirmed.Count == _candidates.Cells.Count ? "应用确认并继续" : "全部确认后可应用",
                FontSize = 12, Padding = new Avalonia.Thickness(12, 5),
                IsEnabled = !_applyBusy && _confirmed.Count == _candidates.Cells.Count
            };
            apply.Classes.Add("primary");
            apply.Click += (_, _) => Raise(JieqiViewCommand.ApplyCandidates);
            CandidateOptions.Children.Add(apply);
        }
    }

    private void ConfirmCell(string uci, char identity)
    {
        _confirmed[uci] = identity;
        // Advance to the next unconfirmed cell for fast multi-cell confirmation.
        var next = _candidates.Cells.FirstOrDefault(c => !_confirmed.ContainsKey(c.Uci));
        if (next is not null) _activeCandidateCell = next.Uci;
        RenderCandidates();
    }

    private void RetryRecognition_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.RetryRecognition);

    private void NewGame_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.NewGame);

    /// <summary>
    /// Rebuilds the position by replaying the projection's own tokens from its start
    /// FEN. Returns false when the projection is internally inconsistent, so the page
    /// never shows a board whose history disagrees with the move list beside it.
    /// </summary>
    private static bool TryReplay(JieqiTakeoverState state, JieqiGame target)
    {
        if (state.StartFen.Length == 0) return false;
        try { target.LoadFen(state.StartFen); }
        catch (FormatException) { return false; }
        foreach (var token in state.MoveTokens)
            if (!target.TryMoveToken(token, out _)) return false;
        return target.TotalPly == state.TotalPly && target.CurrentFen() == state.CurrentFen;
    }

    private void Render()
    {
        var state = _model.Snapshot;
        ConnectionText.Text = _model.ConnectionText;
        ConnectionBadge.Classes.Set("connected", state.Phase == JieqiPhase.Connected);
        ConnectionBadge.Classes.Set("running", _model.IsRunning);
        ConnectionBadge.Classes.Set("waiting", _model.NeedsAttention);
        TurnText.Text = _model.TurnText;
        SideText.Text = _model.SideText;
        ProgressText.Text = _model.ProgressText;
        DarkCountText.Text = _model.DarkCountText;
        LastMoveText.Text = _model.LastMoveText;
        RedPoolText.Text = "红 " + state.RedPoolText;
        BlackPoolText.Text = "黑 " + state.BlackPoolText;
        TargetText.Text = _model.TargetText;
        // The bottom line must never contradict the badge and the Start button.
        // A paused session is CONNECTED, so the old rule ("a connection notice outranks the
        // idle projection once connected") fell through to the session's own Status — but the
        // wording produced right after connecting ("已连接，可开始接管") is a NOTICE that was
        // set once and never cleared. With Start disabled by the pause, the page said both
        // "已暂停·需核对落子" and "已连接，可开始接管".
        RenderStatusLine();
        StartButton.IsEnabled = _model.CanStart;
        StopButton.IsEnabled = _model.CanStop;
        // Connect is available only while no session exists; once connected the
        // "重新定位" button re-runs the connect/correction flow.
        var connected = _model.IsConnected;
        ConnectButton.IsEnabled = !connected && !_model.IsRunning;
        ConnectButton.Content = connected ? "① 已连接" : "① 连接并同步";
        RefreshWindowsButton.IsEnabled = !connected && !_model.IsRunning;
        RelocateButton.IsEnabled = connected && !_model.IsRunning;
        // The two selectors are also the connect parameters: before a session exists they
        // say which side this takeover will control and who moves first. They used to be
        // disabled until a session existed, so a choice made on this page before connecting
        // could not be expressed at all, and the session silently took the calibration's
        // default. They stay usable while no move is being played.
        SideBox.IsEnabled = _model.CanCorrectTurn || !connected;
        TurnBox.IsEnabled = _model.CanCorrectTurn || !connected;
        WindowBox.IsEnabled = !connected && !_model.IsRunning;
        if (!connected && _selectedWindow is not null)
            TargetText.Text = "目标窗口：" + _selectedWindow.Title;
        MoveListText.Text = state.MoveTokens.Count == 0
            ? "尚未确认任何着法。"
            : string.Join("　", state.MoveTokens.Select((token, index) => $"{index + 1}.{token}"));
        Board.Refresh();
        RefreshCalibrationState();
    }

    /// <summary>
    /// The one line a paused page shows. It names the pause, the reason the session recorded,
    /// and the action that can actually resolve it. Start stays disabled while paused — that
    /// safety rule is untouched; this only stops the page from advertising an action it has
    /// just refused.
    /// </summary>
    private static string PauseAction(JieqiTakeoverViewModel model) =>
        model.HasCandidateCells
            ? "请在下方候选格确认身份；确认后会自动重新同步网页局面。"
            : model.Phase == JieqiPhase.PausedAmbiguity
                ? "请点击「重新定位」重新读取棋盘，或点「暂停并校正」直接核对。"
                : "请点击「重新定位」重新读取棋盘后继续。";

    private string PauseLine(JieqiTakeoverViewModel model)
    {
        var reason = string.IsNullOrWhiteSpace(model.StatusText) ? null : model.StatusText;
        // A pause caused by an unnameable dark piece is answered by naming it in place; every
        // other pause is answered by re-reading the board, which is what 重新定位 does. The
        // candidate panel is the difference between the two.
        var action = PauseAction(model);
        return reason is null ? action : reason + "\n" + action;
    }

    private void RenderStatusLine()
    {
        // Priority: the most recent operation result (success/failure layer, rebuild
        // confirmation warning) is what the player just caused and must stay visible; a
        // paused session's own reason comes next; a connect notice only applies while no
        // session is bound.
        if (_operationFeedback is not null)
        {
            var guidance = _model.NeedsAttention ? "\n" + PauseAction(_model) : "";
            StatusText.Text = _operationFeedback + guidance;
            return;
        }
        var noticeLine = _notice is not null && !_model.IsConnected ? _notice : null;
        var statusLine = string.IsNullOrEmpty(_model.StatusText)
            ? "连接后持续同步并准备着法；开始接管后才发送落子。"
            : _model.StatusText;
        StatusText.Text = _model.NeedsAttention ? PauseLine(_model) : noticeLine ?? statusLine;
    }

    private void Connect_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Connect);

    private void RefreshWindows_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.RefreshWindows);

    private void Window_Changed(object? sender, SelectionChangedEventArgs e)
    {
        SyncSelectedWindow();
        if (_selectedWindow is not null && !_model.IsConnected)
            TargetText.Text = "目标窗口：" + _selectedWindow.Title;
    }

    private void Start_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Start);

    private void Stop_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Stop);

    private void Relocate_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.Relocate);

    private void RebuildRoot_Click(object? sender, RoutedEventArgs e)
    {
        if (!_rebuildArmed)
        {
            _rebuildArmed = true;
            _operationFeedback = "重建新根会丢弃当前已确认棋谱，并以网页当前画面建立新的基准。\n" +
                "请再点一次「确认丢弃原棋谱并重建」；点其他任何按钮可取消。";
            RenderStatusLine();
            return;
        }
        _rebuildArmed = false;
        _operationFeedback = null;
        Raise(JieqiViewCommand.RebuildRoot);
    }

    /// <summary>Any other command cancels an armed rebuild, so it can never fire by accident.</summary>
    public void CancelArmedRebuild() => _rebuildArmed = false;

    private void Pause_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.PauseAndCalibrate);

    private void Resume_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.ResumeTakeover);

    private void ApplyCalibration_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.ApplyCalibration);

    private void CancelCalibration_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.CancelCalibration);

    /// <summary>Opens the in-place calibration editor on a copy of the confirmed board.
    /// <para>The side to move and both sides' capture records come from the live session.
    /// The editor defaults to "red to move, nothing captured", so a mid-game draft used to
    /// produce a different FEN than the position it was opened on — even with no edit.</para></summary>
    public void BeginCalibration(JieqiGame game, bool flipped,
        JieqiCaptureState? redCaptures = null, JieqiCaptureState? blackCaptures = null)
    {
        if (game is null) return;
        _calibrationDraft = new((char[,])game.Board.Clone());
        _calibrating = true;
        Editor.Attach(Board, _calibrationDraft, flipped);
        // Set both BEFORE the first status refresh so the panel never shows a default state
        // that disagrees with the board beside it.
        Editor.SetRedToMove(game.RedToMove);
        Editor.SetCaptures(redCaptures, blackCaptures);
        RefreshCalibrationState();
    }

    /// <summary>Closes the editor and returns the board to the live projection.</summary>
    public void EndCalibration()
    {
        _calibrating = false;
        _calibrationDraft = null;
        Editor.Detach();
        RefreshCalibrationState();
    }

    /// <summary>True while the board is showing an editable draft, not a live session.</summary>
    public bool IsCalibrating => _calibrating;

    /// <summary>The capture chips currently in the editor draft (board edits ignored), so a
    /// resume without applying the board draft can still send supplemental capture knowledge
    /// to the engine without relocating or resetting the session.</summary>
    public (JieqiCaptureState Red, JieqiCaptureState Black)? CalibrationCaptures()
    {
        if (!_calibrating) return null;
        return (Editor.RedCaptures, Editor.BlackCaptures);
    }

    /// <summary>The draft FEN, pool and captures the host must apply.</summary>
    public (string Fen, JieqiCaptureState Red, JieqiCaptureState Black)? CalibrationResult()
    {
        if (!_calibrating) return null;
        var (problem, fen, _) = Editor.Build();
        if (problem is not null || _calibrationDraft is null) return null;
        return (fen, Editor.RedCaptures, Editor.BlackCaptures);
    }

    private void RefreshCalibrationState()
    {
        var busy = _calibrating;
        // Calibration is a distinct layout, but the pause/resume controls stay reachable:
        // the player has the highest priority to stop or resume takeover at any stage,
        // including while a draft editor is open. Internal busy flags must never grey out
        // pause/resume — only the absence of a live session should.
        CalibrationWorkspace.IsVisible = busy;
        NormalWorkspace.IsVisible = !busy;
        CalibrationTurnText.Text = $"{(CurrentState.ControllerRed ? "接管红方" : "接管黑方")} · " +
            $"{(CurrentState.RedToMove ? "红方走棋" : "黑方走棋")}";
        var canPause = IsBound && _model.CanEnterCalibration;
        // Resume belongs to a PAUSED session (user pause or a verification pause), not to
        // a freshly connected session that has simply not started yet. NeedsAttention is
        // the projection's paused-state flag; a calibration draft does not clear it.
        var canResume = IsBound && _model.IsConnected && _model.NeedsAttention;
        StartButton.IsEnabled = !busy && _model.CanStart;
        PauseButton.IsEnabled = canPause;
        ResumeButton.IsEnabled = canResume;
        ResumeInCalibrationButton.IsEnabled = canResume;
        StopButton.IsEnabled = !busy && _model.CanStop;
        // "重新识别" only makes sense against a live, bound session. An unbound page must
        // not offer a button that then reports "尚未连接" when clicked.
        RetryRecognitionButton.IsEnabled = !busy && IsBound && _model.IsConnected && !_model.IsRunning;
        RebuildRootButton.IsEnabled = !busy && IsBound && _model.IsConnected && !_model.IsRunning;
        ConnectButton.IsEnabled = !busy && !_model.IsConnected && !_model.IsRunning;
        RelocateButton.IsEnabled = !busy && _model.IsConnected && !_model.IsRunning;
        SideBox.IsEnabled = !busy && (_model.CanCorrectTurn || !_model.IsConnected);
        TurnBox.IsEnabled = !busy && (_model.CanCorrectTurn || !_model.IsConnected);
    }

    private void Side_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || SideBox.SelectedIndex < 0) return;
        Raise(SideBox.SelectedIndex == 0 ? JieqiViewCommand.ControllerRed : JieqiViewCommand.ControllerBlack);
    }

    private void Turn_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || TurnBox.SelectedIndex < 0) return;
        Raise(TurnBox.SelectedIndex == 0 ? JieqiViewCommand.TurnRed : JieqiViewCommand.TurnBlack);
    }

    /// <summary>Which side this takeover controls, as chosen on this page.</summary>
    public bool SelectedControllerRed => SideBox.SelectedIndex != 1;

    /// <summary>Who moves next, as chosen on this page.</summary>
    public bool SelectedTurnRed => TurnBox.SelectedIndex != 1;

    /// <summary>Puts both selectors where a caller says, without raising commands: the
    /// calibration's answer is the starting point, and the page may then be corrected.</summary>
    public void ShowSelection(bool controllerRed, bool turnRed)
    {
        var wasBound = IsBound;
        IsBound = false;
        SideBox.SelectedIndex = controllerRed ? 0 : 1;
        TurnBox.SelectedIndex = turnRed ? 0 : 1;
        IsBound = wasBound;
    }

    private void Raise(JieqiViewCommand command)
    {
        if (command != JieqiViewCommand.RebuildRoot)
        {
            _rebuildArmed = false;
            // Starting any other action retires the previous operation's feedback; the new
            // action sets its own result when it completes.
            if (_operationFeedback is not null)
            {
                _operationFeedback = null;
                RenderStatusLine();
            }
        }
        CommandRequested?.Invoke(this, command);
    }

    /// <summary>Test seam: raises a command as if the user had clicked the button.</summary>
    public void RaiseForTest(JieqiViewCommand command) => Raise(command);
}

/// <summary>Commands the page can ask its owner to perform; the page never acts itself.</summary>
public enum JieqiViewCommand
{
    Connect,
    RefreshWindows,
    Start,
    Stop,
    Relocate,
    ControllerRed,
    ControllerBlack,
    TurnRed,
    TurnBlack,
    PauseAndCalibrate,
    ResumeTakeover,
    ApplyCalibration,
    CancelCalibration,
    RetryRecognition,
    ApplyCandidates,
    NewGame,
    RebuildRoot
}
