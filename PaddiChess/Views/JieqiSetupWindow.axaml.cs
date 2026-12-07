using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Views;

public sealed record JieqiSetupResult(string Fen, bool ControllerRed, int ThinkSeconds,
    bool SaveSamples, string CapturesSummary, JieqiCaptureState RedCaptures, JieqiCaptureState BlackCaptures,
    bool RedAtTop);

/// <summary>
/// Jieqi review window. Layout and controls mirror ExternalPositionEditorWindow
/// (ordinary-chess review): status / tool row / original image + board / shared piece
/// palette / capture chips / actions. Additions: one unified dark token, double-tap to
/// erase, DarkRole-based dark resolution, and jieqi-specific validation.
/// Capture chips use desktop gestures: left-click +1 (wrap to 0 at cap), right-click -1.
/// </summary>
public partial class JieqiSetupWindow : Window
{
    private sealed class CaptureChip
    {
        public char Piece;           // revealed piece char, or '\0' for dark
        public int Value;
        public int Max;
        public Border Badge = null!;
        public TextBlock Count = null!;
        public Border Root = null!;
    }

    private readonly PositionEditorState _editor;
    private readonly HashSet<Square> _uncertain = [];
    private readonly Dictionary<char, CaptureChip> _redChips = [];
    private readonly Dictionary<char, CaptureChip> _blackChips = [];
    private readonly CaptureChip _redDarkChip = new() { Piece = '\0', Max = 15 };
    private readonly CaptureChip _blackDarkChip = new() { Piece = '\0', Max = 15 };
    private const char DarkToken = '\u0001';
    private byte[]? _png;
    private BoardCalibration? _geometry;
    private bool _darkSelected;
    private Square? _lastClicked;

    // Pool order is R A C P N B (JieqiIdentityPool.PoolOrder).
    private static readonly char[] PoolOrder = "RACPNB".ToCharArray();

    public JieqiSetupWindow()
    {
        InitializeComponent();
        _editor = new(new char[10, 9]);
        WireCommon();
        BuildCaptureChips();
    }

    public JieqiSetupWindow(JieqiRead read, bool suggestRedToMove, bool allowSampleCollection = true,
        JieqiCaptureState? redCaptures = null, JieqiCaptureState? blackCaptures = null,
        string? modelName = null, byte[]? png = null, BoardCalibration? geometry = null)
    {
        InitializeComponent();
        _png = png;
        _geometry = geometry;
        _editor = new(read.ToBoard());
        foreach (var square in read.Uncertain) _uncertain.Add(square);

        var view = Board;
        view.SetupBoard = _editor.Board;
        view.Flipped = read.RedAtTop;
        if (read.Uncertain.Count > 0) view.Selected = read.Uncertain[0];
        TurnBox.SelectedIndex = suggestRedToMove ? 0 : 1;
        SampleCheck.IsEnabled = allowSampleCollection;
        if (!string.IsNullOrEmpty(modelName)) ModelText.Text = $"识别模型：{modelName}";
        Validation.Text = read.Rejected.Count > 0
            ? $"规则拒识暗子 {read.Rejected.Count} 格（红黑无法唯一确定，已按空位处理，必须人工确认）。"
            : "";
        EditorStatus.Text = read.Uncertain.Count == 0
            ? "识别结果无待确认格，可直接核对吃子信息后采用。"
            : $"有 {read.Uncertain.Count} 个待确认格（橙色圈标记），请逐格修正。";

        if (_png is not null)
        {
            Preview.SetImage(_png);
            if (_geometry is not null) Preview.Set(_geometry);
            NoImage.IsVisible = false;
        }
        else NoImage.IsVisible = true;

        WireCommon();
        // Chips must exist before restoring persisted captures: ApplyCaptures is a
        // no-op on an empty map, so calling it before BuildCaptureChips silently
        // discarded the saved capture state and produced a wrong identity pool.
        BuildCaptureChips();
        if (redCaptures is { } rc) ApplyCaptures(_redChips, rc, _redDarkChip);
        if (blackCaptures is { } bc) ApplyCaptures(_blackChips, bc, _blackDarkChip);
        RefreshAllChips();
        view.SquareClicked += OnBoardClick;
        view.DoubleTapped += OnBoardDoubleTapped;
        RefreshStatus();
        SyncTool();
    }

    private void WireCommon()
    {
        Palette.Attach(_editor);
        MoveButton.Click += (_, _) => { _editor.SelectMove(); SyncTool(); };
        EraseButton.Click += (_, _) => { _editor.SelectErase(); SyncTool(); };
        UndoButton.Click += (_, _) => { _editor.Undo(); SyncBoard(); };
        ClearButton.Click += (_, _) => { _editor.ClearKeepingKings(); SyncBoard(); };
        DarkButton.Click += (_, _) =>
        {
            _darkSelected = true;
            ToolHint.Text = "已选暗子：点击棋盘起始格放置；红黑由揭棋规则按坐标确定，无法确定时拒识。";
        };
        StandardButton.Click += (_, _) => StandardOpening();
        TurnButton.Click += (_, _) => TurnBox.SelectedIndex = TurnBox.SelectedIndex == 0 ? 1 : 0;
        // A red-at-top target window was previously unreadable: recognition was called
        // with detectOrientation:false and the review board always assumed black on
        // top, so the user had to click mirrored squares from memory.
        FlipButton.Click += (_, _) => { Board.Flipped = !Board.Flipped; Board.Refresh(); };
        CancelButton.Click += (_, _) => Close(null);
        ConfirmButton.Click += Confirm;
    }

    // ---- capture chips (desktop gesture: left +1 / right -1) ----
    private void BuildCaptureChips()
    {
        BuildRow(RedCapturesPanel, _redChips, black: true);   // red side captured black pieces
        BuildRow(BlackCapturesPanel, _blackChips, black: false); // black side captured red pieces
        BuildDarkChip(DarkCapturesPanel, _redDarkChip, "红暗子");
        BuildDarkChip(DarkCapturesPanel, _blackDarkChip, "黑暗子");
        RefreshAllChips();
    }

    private void BuildRow(WrapPanel host, Dictionary<char, CaptureChip> map, bool black)
    {
        foreach (var type in PoolOrder)
        {
            var piece = black ? char.ToLowerInvariant(type) : type; // captured colour is opponent's
            var chip = new CaptureChip { Piece = piece, Max = JieqiIdentityPool.InitialCount(type) };
            AddChip(host, chip, $"{(black ? "黑方被吃" : "红方被吃")} {XiangqiGame.DisplayBoardPiece(piece)} · 左键+1 / 右键-1");
            map[type] = chip;
        }
    }

    private void BuildDarkChip(WrapPanel host, CaptureChip chip, string label)
    {
        // The badge needs a visible caption for a dark chip, whose icon is the shared
        // "暗" glyph; without it the two dark chips were indistinguishable at a glance.
        AddChip(host, chip, $"{label} · 左键+1 / 右键-1", dark: true, caption: label);
    }

    private void AddChip(WrapPanel host, CaptureChip chip, string tip, bool dark = false, string? caption = null)
    {
        var icon = new PieceIcon { Width = 40, Height = 40, Piece = dark ? 'X' : chip.Piece };
        if (dark) icon.Opacity = .55;
        var count = new TextBlock { Text = "0", FontSize = 11, FontWeight = FontWeight.Bold,
            Foreground = Brushes.White, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var badge = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#9F3338")), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new Thickness(0, -4, -4, 0),
            IsVisible = false, Child = count };
        var root = new Border { Width = 46, Height = 46, Margin = new Thickness(0, 2, 10, 2),
            Cursor = new Cursor(StandardCursorType.Hand) };
        Avalonia.Controls.ToolTip.SetTip(root, tip);
        var grid = new Grid();
        grid.Children.Add(icon);
        grid.Children.Add(badge);
        if (caption is not null)
            grid.Children.Add(new TextBlock
            {
                Text = caption, FontSize = 8, Foreground = new SolidColorBrush(Color.Parse("#52647A")),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, -2)
            });
        root.Child = grid;
        root.PointerPressed += (_, e) =>
        {
            var inc = e.GetCurrentPoint(root).Properties.IsLeftButtonPressed;
            var dec = e.GetCurrentPoint(root).Properties.IsRightButtonPressed;
            if (inc) chip.Value = chip.Value >= chip.Max ? 0 : chip.Value + 1;
            else if (dec) chip.Value = Math.Max(0, chip.Value - 1);
            else return;
            RefreshChip(chip);
            RefreshStatus();
        };
        chip.Root = root; chip.Badge = badge; chip.Count = count;
        host.Children.Add(root);
    }

    private static void RefreshChip(CaptureChip chip)
    {
        chip.Count.Text = chip.Value.ToString();
        chip.Badge.IsVisible = chip.Value > 0;
    }

    private void RefreshAllChips()
    {
        foreach (var chip in _redChips.Values.Concat(_blackChips.Values).Append(_redDarkChip).Append(_blackDarkChip))
            RefreshChip(chip);
    }

    private static void ApplyCaptures(Dictionary<char, CaptureChip> map, JieqiCaptureState state,
        CaptureChip darkChip)
    {
        foreach (var c in PoolOrder)
        {
            var n = c switch { 'R' => state.R, 'N' => state.N, 'B' => state.B, 'A' => state.A, 'C' => state.C, 'P' => state.P, _ => 0 };
            if (map.TryGetValue(c, out var chip)) chip.Value = Math.Clamp(n, 0, chip.Max);
        }
        // The persisted "unknown face-down victim" count has its own chip. Dropping
        // it here made the restored review window disagree with the saved capture
        // record and changed the displayed unknown-capture count to zero.
        darkChip.Value = Math.Clamp(state.Unknown, 0, darkChip.Max);
    }

    private void OnBoardDoubleTapped(object? sender, RoutedEventArgs e)
    {
        if (_lastClicked is not { } square) return;
        _editor.SelectErase();
        _editor.Click(square);
        _uncertain.Remove(square);
        SyncBoard();
    }

    private void OnBoardClick(Square square)
    {
        _lastClicked = square;
        if (_darkSelected)
        {
            var role = JieqiGame.DarkRole(square, true) != '\0' ? 'X'
                : JieqiGame.DarkRole(square, false) != '\0' ? 'x' : '\0';
            if (role == '\0')
            {
                Validation.Text = "暗子只能放在本方起始格；该格无法唯一确定红黑，已拒识。";
                return;
            }
            _editor.Board[square.Rank, square.File] = role;
            _darkSelected = false;
        }
        else _editor.Click(square);
        _uncertain.Remove(square);
        SyncBoard();
    }

    /// <summary>
    /// Standard jieqi start: only the two kings are revealed, every other piece is
    /// face-down on its own start square. The previous version wrote all 32 pieces as
    /// revealed, which is an ordinary-xiangqi opening and cannot be played as jieqi.
    /// </summary>
    private void StandardOpening()
    {
        var board = new char[10, 9];
        const string back = "RNBAKABNR";
        for (var f = 0; f < 9; f++)
        {
            board[9, f] = back[f] == 'K' ? 'K' : 'X';
            board[0, f] = back[f] == 'K' ? 'k' : 'x';
            if (f is 1 or 7) { board[7, f] = 'X'; board[2, f] = 'x'; }
            if (f % 2 == 0) { board[6, f] = 'X'; board[3, f] = 'x'; }
        }
        _editor.ReplaceBoard(board);
        SyncBoard();
        ToolHint.Text = "已按标准揭棋开局摆子（将帅明置，其余为暗子起始格）。";
    }

    private void SyncBoard()
    {
        Board.SetupBoard = _editor.Board;
        Board.Selected = _uncertain.Count > 0 ? _uncertain.First() : null;
        Board.Refresh();
        RefreshStatus();
    }

    private void SyncTool()
    {
        ToolHint.Text = _editor.Tool switch
        {
            PositionEditorTool.Place => $"正在放置 {XiangqiGame.DisplayBoardPiece(_editor.PlacementPiece)}：点击格子连续放置。",
            PositionEditorTool.Erase => "擦除工具：点击棋子移除；也可直接双击格子。",
            _ => "选择/移动：先点棋子，再点目标格。",
        };
        RefreshStatus();
    }

    /// <summary>
    /// Pool shown in the review window. Delegates to the shared rule function so the
    /// window, the takeover session and the tests cannot drift apart; see
    /// <see cref="JieqiCaptureReconciliation.ComputePool"/> for why red chips reduce
    /// the black pool and unknown captures leave it untouched.
    /// </summary>
    private JieqiIdentityPool ComputedPool() => JieqiCaptureReconciliation.ComputePool(
        _editor.Board, CapturesFrom(_redChips, _redDarkChip), CapturesFrom(_blackChips, _blackDarkChip));

    private static JieqiCaptureState CapturesFrom(Dictionary<char, CaptureChip> chips, CaptureChip darkChip)
        => new(ChipValue(chips, 'R'), ChipValue(chips, 'N'), ChipValue(chips, 'B'),
            ChipValue(chips, 'A'), ChipValue(chips, 'C'), ChipValue(chips, 'P'), darkChip.Value);

    private static int ChipValue(Dictionary<char, CaptureChip> map, char type)
        => map.TryGetValue(type, out var chip) ? chip.Value : 0;

    private string? ConsistencyProblem()
    {
        if (JieqiGame.FindKing(_editor.Board, true) is null || JieqiGame.FindKing(_editor.Board, false) is null)
            return "棋盘必须各有一枚明置的红帅和黑将。";
        if (JieqiGame.CountDark(_editor.Board, true) > 0 && ComputedPool().Total(true) < JieqiGame.CountDark(_editor.Board, true))
            return "红方身份池少于棋盘上的红暗子数。";
        if (JieqiGame.CountDark(_editor.Board, false) > 0 && ComputedPool().Total(false) < JieqiGame.CountDark(_editor.Board, false))
            return "黑方身份池少于棋盘上的黑暗子数。";
        var problem = JieqiBoardClassifier.ValidateBoard(_editor.Board);
        if (problem is not null) return problem;
        // Uncertain cells are advisory: they are highlighted and counted in the
        // status text, but the user may accept the board as reviewed. Only real
        // rule violations (kings, identity pools, illegal board) block confirmation.
        return null;
    }

    private void RefreshStatus()
    {
        // Serialize() emits both sides as ONE token; splitting it on spaces always
        // produced an empty black side. SerializeSide keeps each side readable.
        PoolText.Text = $"身份池：红 {ComputedPool().SerializeSide(true)}　黑 {ComputedPool().SerializeSide(false)}" +
            $"（未知暗子：红{_redDarkChip.Value} 黑{_blackDarkChip.Value}）";
        var problem = ConsistencyProblem();
        Validation.Text = problem ?? "";
        ConfirmButton.IsEnabled = problem is null;
        // Advisory note: show how many cells were low-confidence without blocking acceptance.
        if (_uncertain.Count > 0 && string.IsNullOrEmpty(problem))
            EditorStatus.Text = $"识别结果已载入：{_uncertain.Count} 格低置信（橙色圈），确认无误后可直接“确认并连接”；也可逐格修正。";
    }

    private void Confirm(object? sender, RoutedEventArgs e)
    {
        var problem = ConsistencyProblem();
        if (problem is not null) { Validation.Text = problem; return; }
        var redToMove = TurnBox.SelectedIndex == 0;
        var fen = $"{JieqiBoardClassifier.BoardFen(_editor.Board)} {(redToMove ? 'w' : 'b')} {ComputedPool().Serialize()} 0 1";
        var redState = CapturesFrom(_redChips, _redDarkChip);
        var blackState = CapturesFrom(_blackChips, _blackDarkChip);
        var captures = $"红吃 {redState.R}/{redState.N}/{redState.B}/{redState.A}/{redState.C}/{redState.P} 未知{redState.Unknown}；" +
            $"黑吃 {blackState.R}/{blackState.N}/{blackState.B}/{blackState.A}/{blackState.C}/{blackState.P} 未知{blackState.Unknown}";
        // The user may have flipped the review board to match a red-at-top target.
        // The session must calibrate with the same orientation or every pixel and
        // every input coordinate would be mirrored.
        Close(new JieqiSetupResult(fen, ControllerBox.SelectedIndex == 0, (int)(ThinkBox.Value ?? 3),
            SampleCheck.IsEnabled && SampleCheck.IsChecked == true, captures, redState, blackState,
            Board.Flipped));
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowPlacementHelper.Apply(this, 1160, 880, 860, 700);
    }
}
