using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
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
    /// <summary>Width-adaptive arrangement of the normal page.</summary>
    private enum PageLayout { Narrow, TwoColumn, ThreeColumn }

    private readonly JieqiTakeoverViewModel _model = new();
    private PageLayout _layout = PageLayout.Narrow;
    private bool _layoutApplied;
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
    // Snapshot of the draft's starting board, used only for the "已编辑 N 格" hint.
    private char[,]? _calibrationOriginal;
    private bool _calibrating;
    // Number of move rows currently drawn, so a projection refresh that did not add a
    // move never yanks the player's scroll position back to the end of the list.
    private int _renderedMoveCount;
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

    /// <summary>Raised when the user asks to connect, refresh windows, start, stop,
    /// relocate or change side/turn.</summary>
    public event EventHandler<JieqiViewCommand>? CommandRequested;

    public JieqiTakeoverView()
    {
        InitializeComponent();
        _model.Changed += Render;
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        Render();
        // The first measure happens after the constructor; apply the wide/narrow
        // arrangement once the viewport is known.
        Dispatcher.UIThread.Post(UpdateResponsiveLayout, DispatcherPriority.Loaded);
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
        // The calibration draft has its own board so the normal page can stay fully
        // stacked; both boards follow the same display direction.
        if (CalibrationBoard is not null && CalibrationBoard.Flipped != flipped)
        {
            CalibrationBoard.Flipped = flipped;
            CalibrationBoard.Refresh();
        }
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
        CalibrationBoard.Flipped = flipped;
        CalibrationBoard.Refresh();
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
        // The selectors are the unified takeover-side / side-to-move configuration. A live
        // session is the authority: reflect its current values without raising commands.
        // While the draft is open it is the authority, so a background projection refresh
        // must not overwrite the side/turn the player is editing.
        if (IsBound && !_calibrating) ShowSelection(state.ControllerRed, state.RedToMove);
        // The bottom line must never contradict the badge and the Start button.
        // A paused session is CONNECTED, so the old rule ("a connection notice outranks the
        // idle projection once connected") fell through to the session's own Status — but the
        // wording produced right after connecting ("已连接，可开始接管") is a NOTICE that was
        // set once and never cleared. The pause line now names the real reason and the
        // unified 「开始接管」 entry, which stays clickable while paused.
        RenderStatusLine();
        // Connect is available only while no session exists; once connected the
        // "重新定位" button re-runs the geometry/correction flow.
        var connected = _model.IsConnected;
        ConnectButton.IsEnabled = !connected && !_model.IsRunning;
        RefreshWindowsButton.IsEnabled = !connected && !_model.IsRunning;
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
        RenderMoves(state);
        Board.Refresh();
        RefreshCalibrationState();
    }

    /// <summary>
    /// Chooses the arrangement from the actual viewport width:
    ///   &gt;= 1180: summary left / board center / moves right;
    ///   &gt;= 900: board left / one scrolling side column;
    ///   otherwise: the original vertical stack.
    /// In the wide modes the page never scrolls as a whole: the board column gets the
    /// viewport height and the board scales inside it, while each side column scrolls
    /// on its own. In the narrow mode the page scrolls and the board is capped so the
    /// expanded header and the board still share one screen.
    /// </summary>
    private void UpdateResponsiveLayout()
    {
        if (Bounds.Width <= 1) return;
        if (_calibrating)
        {
            // The draft page is a vertical document with its own board; let it scroll.
            PageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            PageRoot.RowDefinitions = new RowDefinitions("Auto,Auto");
            UpdateBoardLimits();
            return;
        }

        var mode = Bounds.Width >= 1180 ? PageLayout.ThreeColumn
            : Bounds.Width >= 900 ? PageLayout.TwoColumn
            : PageLayout.Narrow;
        if (mode != _layout || !_layoutApplied)
        {
            _layout = mode;
            ApplyLayout(mode);
            _layoutApplied = true;
        }
        else
        {
            ApplyPageScrolling(mode == PageLayout.Narrow);
        }
        UpdateBoardLimits();
    }

    private void ApplyLayout(PageLayout mode)
    {
        // The two card groups can live directly in the workspace grid or inside a
        // side ScrollViewer. Detach them from every possible host before re-adding.
        LeftScroll.Content = null;
        RightScroll.Content = null;
        SideScroll.Content = null;
        SideStack.Children.Clear();
        NormalWorkspace.Children.Remove(InfoPanel);
        NormalWorkspace.Children.Remove(MovesPanel);
        LeftScroll.IsVisible = false;
        RightScroll.IsVisible = false;
        SideScroll.IsVisible = false;

        switch (mode)
        {
            case PageLayout.ThreeColumn:
                ApplyPageScrolling(false);
                NormalWorkspace.ColumnDefinitions = new ColumnDefinitions("300,*,340");
                NormalWorkspace.RowDefinitions = new RowDefinitions("*");
                Grid.SetRow(BoardCard, 0); Grid.SetColumn(BoardCard, 1);
                LeftScroll.Content = InfoPanel;
                LeftScroll.IsVisible = true;
                Grid.SetRow(LeftScroll, 0); Grid.SetColumn(LeftScroll, 0);
                RightScroll.Content = MovesPanel;
                RightScroll.IsVisible = true;
                Grid.SetRow(RightScroll, 0); Grid.SetColumn(RightScroll, 2);
                break;

            case PageLayout.TwoColumn:
                ApplyPageScrolling(false);
                NormalWorkspace.ColumnDefinitions = new ColumnDefinitions("*,380");
                NormalWorkspace.RowDefinitions = new RowDefinitions("*");
                Grid.SetRow(BoardCard, 0); Grid.SetColumn(BoardCard, 0);
                SideStack.Children.Add(InfoPanel);
                SideStack.Children.Add(MovesPanel);
                SideScroll.Content = SideStack;
                SideScroll.IsVisible = true;
                Grid.SetRow(SideScroll, 0); Grid.SetColumn(SideScroll, 1);
                break;

            default:
                ApplyPageScrolling(true);
                NormalWorkspace.ColumnDefinitions = new ColumnDefinitions("*");
                NormalWorkspace.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
                Grid.SetRow(BoardCard, 0); Grid.SetColumn(BoardCard, 0);
                NormalWorkspace.Children.Add(InfoPanel);
                Grid.SetRow(InfoPanel, 1); Grid.SetColumn(InfoPanel, 0);
                NormalWorkspace.Children.Add(MovesPanel);
                Grid.SetRow(MovesPanel, 2); Grid.SetColumn(MovesPanel, 0);
                break;
        }
    }

    private void ApplyPageScrolling(bool scroll)
    {
        PageScroll.VerticalScrollBarVisibility = scroll
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
        PageRoot.RowDefinitions = new RowDefinitions(scroll ? "Auto,Auto" : "Auto,*");
    }

    private void UpdateBoardLimits()
    {
        var width = Math.Max(220, Math.Min(540, Bounds.Width - 40));
        if (_calibrating)
        {
            CalibrationViewbox.MaxWidth = width;
            CalibrationViewbox.MaxHeight = Math.Clamp(Bounds.Height - 300, 240, 600);
            return;
        }
        if (_layout != PageLayout.Narrow)
        {
            BoardViewbox.MaxWidth = 540;
            BoardViewbox.MaxHeight = 600;
            return;
        }
        // Narrow: the board gets a fixed share of the viewport instead of everything the
        // header leaves over. This deliberately ignores the header height, so collapsing
        // the settings reveals more summary/move content below rather than growing the
        // board back into the freed space.
        BoardViewbox.MaxWidth = width;
        BoardViewbox.MaxHeight = Math.Clamp(Bounds.Height * 0.55, 280, 600);
    }

    /// <summary>
    /// The confirmed-move card. The plain text projection stays named MoveListText (empty
    /// state + automation seam); the visible list is drawn as numbered rows with a side
    /// dot so a long history reads like a score sheet instead of one wrapped paragraph.
    /// </summary>
    private void RenderMoves(JieqiTakeoverState state)
    {
        var tokens = state.MoveTokens;
        MoveListText.Text = tokens.Count == 0
            ? "尚未确认任何着法。"
            : string.Join("　", tokens.Select((token, index) => $"{index + 1}.{token}"));
        MoveListText.IsVisible = tokens.Count == 0;
        MoveScroll.IsVisible = tokens.Count > 0;
        MoveCountPill.IsVisible = tokens.Count > 0;
        MoveCountText.Text = tokens.Count.ToString();
        MoveRows.Children.Clear();
        var grew = tokens.Count > _renderedMoveCount;
        _renderedMoveCount = tokens.Count;
        if (tokens.Count == 0) return;

        // The replayed board supplies reveal/capture facts; a projection that could not
        // be replayed still lists its canonical tokens, so no move silently disappears.
        var history = _board is not null && _board.History.Count == tokens.Count ? _board.History : null;
        var startRed = !state.StartFen.Contains(" b ", StringComparison.Ordinal);
        for (var i = 0; i < tokens.Count; i++)
        {
            var red = startRed == (i % 2 == 0);
            var haveMove = history is not null;
            var move = haveMove ? history![i] : default;
            var detail = haveMove && move.RevealedIdentity != '\0'
                ? "翻暗得" + PieceName(move.RevealedIdentity)
                : "走子";
            if (haveMove && move.CapturedIdentity != '\0')
                detail += " · 吃" + PieceName(move.CapturedIdentity);
            var coordinates = haveMove ? $"{move.From.Uci}→{move.To.Uci}" : tokens[i];
            AddMoveRow(i, red, detail, coordinates, tokens[i]);
        }
        // Newest moves are at the bottom; follow the live end only when the line grew, so
        // a refresh that changes status text does not undo the player's scroll position.
        if (grew) Dispatcher.UIThread.Post(() => MoveScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void AddMoveRow(int index, bool red, string detail, string coordinates, string token)
    {
        var row = new Border
        {
            Background = index % 2 == 0 ? Brush.Parse("#F7F9FC") : Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 5)
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("26,14,*,Auto"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        grid.Children.Add(new TextBlock
        {
            Text = $"{index + 1}.",
            FontSize = 11,
            Foreground = Brush.Parse("#9AA3AF"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        });
        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = Brush.Parse(red ? "#B3282D" : "#2F2A26"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        Grid.SetColumn(dot, 1);
        grid.Children.Add(dot);
        var text = new TextBlock
        {
            Text = $"{(red ? "红方" : "黑方")} {detail}（{coordinates}）",
            FontSize = 12,
            Foreground = Brush.Parse("#1F2937"),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);
        var canonical = new TextBlock
        {
            Text = token,
            FontSize = 10,
            Foreground = Brush.Parse("#9AA3AF"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        Grid.SetColumn(canonical, 3);
        grid.Children.Add(canonical);
        row.Child = grid;
        MoveRows.Children.Add(row);
    }

    private static string PieceName(char piece) => char.ToUpperInvariant(piece) switch
    {
        'R' => "车", 'N' => "马", 'B' => char.IsUpper(piece) ? "相" : "象",
        'A' => char.IsUpper(piece) ? "仕" : "士", 'K' => char.IsUpper(piece) ? "帅" : "将",
        'C' => "炮", 'P' => char.IsUpper(piece) ? "兵" : "卒", _ => "子"
    };

    /// <summary>
    /// The one line a paused page shows. It names the pause, the reason the session recorded,
    /// and the action that can actually resolve it: Start is the unified start/resume entry
    /// and is always clickable while a session exists and the loop is not running.
    /// </summary>
    private static string PauseAction(JieqiTakeoverViewModel model) =>
        model.HasCandidateCells
            ? "请在下方候选格确认身份；确认后会自动重新同步网页局面。"
            : model.Phase == JieqiPhase.PausedAmbiguity
                ? "可点「开始接管」按当前画面重新同步，或点「暂停并校正」直接核对。"
                : "可点「开始接管」重新同步当前画面后继续。";

    private string PauseLine(JieqiTakeoverViewModel model)
    {
        var reason = string.IsNullOrWhiteSpace(model.StatusText) ? null : model.StatusText;
        // A pause caused by an unnameable dark piece is answered by naming it in place;
        // every other pause is answered by the unified 「开始接管」 entry, which re-reads the
        // current page and keeps the old root when provable or adopts the current board.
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

    private void Pause_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.PauseAndCalibrate);

    private void Resend_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.ResendPending);

    private void ApplyCalibration_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.ApplyCalibration);

    private void CancelCalibration_Click(object? sender, RoutedEventArgs e) => Raise(JieqiViewCommand.CancelCalibration);

    /// <summary>Opens the in-place calibration editor on a copy of the confirmed board.
    /// <para>The side to move and both sides' capture records come from the live session.
    /// The editor defaults to "red to move, nothing captured", so a mid-game draft used to
    /// produce a different FEN than the position it was opened on — even with no edit.</para>
    /// <para>The draft is FLIPPED so the takeover side sits at the bottom of the board,
    /// matching the header 「接管」 selector and the live display.</para></summary>
    public void BeginCalibration(JieqiGame game, bool flipped,
        JieqiCaptureState? redCaptures = null, JieqiCaptureState? blackCaptures = null)
    {
        if (game is null) return;
        if (_calibrationDraft is not null) _calibrationDraft.Changed -= CalibrationDraft_Changed;
        _calibrationDraft = new((char[,])game.Board.Clone());
        _calibrationOriginal = (char[,])game.Board.Clone();
        _calibrationDraft.Changed += CalibrationDraft_Changed;
        _calibrating = true;
        // Keep the takeover side at the bottom in the draft: flipped == controller is black.
        var controllerRed = CurrentState.ControllerRed;
        var draftFlipped = !controllerRed;
        // The calibration page is a complete vertical page with its own board, so the
        // normal page (and its board) can be hidden while the draft is open.
        Editor.Attach(CalibrationBoard, _calibrationDraft, draftFlipped);
        // Set both BEFORE the first status refresh so the panel never shows a default state
        // that disagrees with the board beside it.
        Editor.SetRedToMove(game.RedToMove);
        Editor.SetCaptures(redCaptures, blackCaptures);
        // Seed the header 「轮到」 from the draft turn too (no command raised).
        ShowSelection(controllerRed, game.RedToMove);
        RefreshCalibrationState();
        UpdateDraftHint();
        UpdateResponsiveLayout();
    }

    /// <summary>Closes the editor and returns the board to the live projection.</summary>
    public void EndCalibration()
    {
        _calibrating = false;
        if (_calibrationDraft is not null) _calibrationDraft.Changed -= CalibrationDraft_Changed;
        _calibrationDraft = null;
        _calibrationOriginal = null;
        DraftHint.Text = "草稿编辑中";
        Editor.Detach();
        // The draft board must not keep a stale setup once the page returns to live play.
        CalibrationBoard.SetupBoard = null;
        CalibrationBoard.JieqiGame = null;
        CalibrationBoard.Refresh();
        // Return the board display to the live projection's orientation.
        if (IsBound) ApplyDisplayOrientation(CurrentState.ControllerRed);
        RefreshCalibrationState();
        UpdateResponsiveLayout();
    }

    private void CalibrationDraft_Changed(object? sender, EventArgs e) => UpdateDraftHint();

    /// <summary>Live "已编辑 N 格" counter: how many squares differ from the position the
    /// editor opened on. Selection changes refresh it too, but only board differences count.</summary>
    private void UpdateDraftHint()
    {
        if (_calibrationDraft is null || _calibrationOriginal is null) return;
        var changed = 0;
        for (var rank = 0; rank < 10; rank++)
            for (var file = 0; file < 9; file++)
                if (_calibrationDraft.Board[rank, file] != _calibrationOriginal[rank, file])
                    changed++;
        DraftHint.Text = changed == 0 ? "草稿编辑中" : $"草稿编辑中 · 已编辑 {changed} 格";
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

    /// <summary>The draft FEN, pool and captures the host must apply. The side to move in
    /// the FEN is the one the player chose in the editor draft (草稿中的「轮到」), so the
    /// unified side-to-move correction flows through the same apply path.</summary>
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
        // Calibration is its own full page: the live header (start/pause/end, target,
        // side/turn) is replaced by the draft header, notice and draft selectors.
        HeaderCard.IsVisible = !busy;
        CalibrationWorkspace.IsVisible = busy;
        NormalWorkspace.IsVisible = !busy;
        CalibrationTurnText.Text = $"{(CurrentState.ControllerRed ? "接管红方" : "接管黑方")} · " +
            $"{(CurrentState.RedToMove ? "红方走棋" : "黑方走棋")}";
        // Start is the SINGLE takeover entry (fresh start + resume). Its availability is
        // a running-state decision, never a Phase whitelist: as long as a live session
        // exists (connected, not Idle/Finished), the user has not ended it, and no
        // automatic loop is running, Start stays clickable — regardless of WHY the loop
        // paused (identity, ticket, continuity, turn, network...).
        var canStart = _model.IsConnected && !_model.IsRunning;
        StartButton.IsEnabled = canStart;
        // Pause stays available during any live session so the user can always stop the loop.
        PauseButton.IsEnabled = _model.CanEnterCalibration;
        // The calibration action bar uses the same Start command; no second resume state.
        ResumeInCalibrationButton.IsEnabled = canStart;
        StopButton.IsEnabled = _model.CanStop;
        var connected = _model.IsConnected;
        ConnectButton.IsEnabled = !connected && !_model.IsRunning;
        RelocateButton.IsEnabled = connected && !_model.IsRunning;
        ResendButton.IsVisible = _model.CanResendPending;
        SideBox.IsEnabled = _model.CanCorrectTurn || !connected;
        TurnBox.IsEnabled = _model.CanCorrectTurn || !connected;
    }

    private void Side_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || SideBox.SelectedIndex < 0) return;
        var controllerRed = SideBox.SelectedIndex == 0;
        // Unified config: the header selector and the draft share one takeover side; the
        // draft display keeps that side at the bottom.
        if (_calibrating) Editor?.SetFlipped(!controllerRed);
        Raise(controllerRed ? JieqiViewCommand.ControllerRed : JieqiViewCommand.ControllerBlack);
    }

    private void Turn_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || TurnBox.SelectedIndex < 0) return;
        var turnRed = TurnBox.SelectedIndex == 0;
        // Unified config: while the draft is open the header 「轮到」 edits the draft's turn
        // as well, so the editor toggle and the header can never disagree.
        if (_calibrating) Editor?.SetRedToMove(turnRed);
        Raise(turnRed ? JieqiViewCommand.TurnRed : JieqiViewCommand.TurnBlack);
    }

    /// <summary>Calibration page selectors: the same takeover-side / side-to-move commands
    /// as the live header, so the draft and the session use one rule set.</summary>
    private void CalibrationSide_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || CalibrationSideBox.SelectedIndex < 0) return;
        var controllerRed = CalibrationSideBox.SelectedIndex == 0;
        Editor?.SetFlipped(!controllerRed);
        Raise(controllerRed ? JieqiViewCommand.ControllerRed : JieqiViewCommand.ControllerBlack);
    }

    private void CalibrationTurn_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsBound || CalibrationTurnBox.SelectedIndex < 0) return;
        var turnRed = CalibrationTurnBox.SelectedIndex == 0;
        Editor?.SetRedToMove(turnRed);
        Raise(turnRed ? JieqiViewCommand.TurnRed : JieqiViewCommand.TurnBlack);
    }

    private void ToggleSettings_Click(object? sender, RoutedEventArgs e)
    {
        ToggleFold(SettingsPanel, sender as Button);
        // Collapsing the settings changes the header height, which is the budget the
        // narrow layout uses to size the board inside one screen.
        Dispatcher.UIThread.Post(UpdateResponsiveLayout, DispatcherPriority.Loaded);
    }

    private void ToggleSummary_Click(object? sender, RoutedEventArgs e) =>
        ToggleFold(SummaryBody, sender as Button);

    private void ToggleMoves_Click(object? sender, RoutedEventArgs e) =>
        ToggleFold(MovesBody, sender as Button);

    private static void ToggleFold(Control body, Button? chevron)
    {
        body.IsVisible = !body.IsVisible;
        if (chevron is not null) chevron.Content = body.IsVisible ? "⌃" : "⌄";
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
        CalibrationSideBox.SelectedIndex = controllerRed ? 0 : 1;
        CalibrationTurnBox.SelectedIndex = turnRed ? 0 : 1;
        IsBound = wasBound;
    }

    private void Raise(JieqiViewCommand command)
    {
        // Starting any action retires the previous operation's feedback; the new
        // action sets its own result when it completes.
        if (_operationFeedback is not null)
        {
            _operationFeedback = null;
            RenderStatusLine();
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
    ApplyCalibration,
    CancelCalibration,
    ApplyCandidates,
    NewGame,
    ResendPending
}
