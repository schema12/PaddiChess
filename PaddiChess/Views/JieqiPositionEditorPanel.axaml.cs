using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Views;

/// <summary>
/// Shared jieqi position-calibration tools. The host owns the board and the edit draft; this
/// panel edits that draft only and never writes into a live <see cref="JieqiTakeoverSession"/>.
/// The capture chips, identity-pool computation and validation are the same code that the
/// review window used, so the window and the in-place workspace cannot disagree.
/// </summary>
public partial class JieqiPositionEditorPanel : UserControl
{
    private sealed class CaptureChip
    {
        public char Piece;
        public int Value;
        public int Max;
        public Border Badge = null!;
        public TextBlock Count = null!;
        public Border Root = null!;
    }

    private static readonly char[] PoolOrder = "RACPNB".ToCharArray();
    private readonly Dictionary<char, CaptureChip> _redChips = [];
    private readonly Dictionary<char, CaptureChip> _blackChips = [];
    private readonly CaptureChip _redDarkChip = new() { Piece = '\0', Max = 15 };
    private readonly CaptureChip _blackDarkChip = new() { Piece = '\0', Max = 15 };

    private BoardView? _board;
    private PositionEditorState? _editor;
    private Square? _lastClicked;
    private bool _darkSelected;
    private bool _flipped;
    private bool _redToMove = true;

    /// <summary>True while the user has selected the face-down tool.</summary>
    public bool DarkSelected => _darkSelected;

    public JieqiPositionEditorPanel()
    {
        InitializeComponent();
        WireCommon();
        BuildCaptureChips();
    }

    /// <summary>
    /// Attaches the draft the panel edits. The board must be the host's own jieqi board;
    /// the panel never creates a second one.
    /// </summary>
    public void Attach(BoardView board, PositionEditorState editor, bool flipped = false)
    {
        _board = board;
        _editor = editor;
        _flipped = flipped;
        Palette.Attach(editor);
        board.SetupBoard = editor.Board;
        // The direction must be applied now, not only remembered: otherwise the first time
        // the panel opens the live board keeps its previous orientation.
        board.Flipped = _flipped;
        board.Refresh();
        board.SquareClicked -= OnBoardClick;
        board.DoubleTapped -= OnBoardDoubleTapped;
        board.SquareClicked += OnBoardClick;
        board.DoubleTapped += OnBoardDoubleTapped;
        SyncBoard();
        SyncTool();
    }

    /// <summary>Keeps the panel's flip state in step with the live board without
    /// re-attaching it.</summary>
    public void SetFlipped(bool flipped)
    {
        _flipped = flipped;
        if (_board is not null && _board.Flipped != flipped) { _board.Flipped = flipped; _board.Refresh(); }
    }

    public void Detach()
    {
        if (_board is not null)
        {
            _board.SquareClicked -= OnBoardClick;
            _board.DoubleTapped -= OnBoardDoubleTapped;
        }
        _board = null;
        _editor = null;
    }

    public bool Flipped => _flipped;

    /// <summary>Copies the capture counts into the supplied state record.</summary>
    public JieqiCaptureState RedCaptures => CapturesFrom(_redChips, _redDarkChip);
    public JieqiCaptureState BlackCaptures => CapturesFrom(_blackChips, _blackDarkChip);

    public void SetCaptures(JieqiCaptureState? red, JieqiCaptureState? black)
    {
        if (red is { } rc) ApplyCaptures(_redChips, rc, _redDarkChip);
        if (black is { } bc) ApplyCaptures(_blackChips, bc, _blackDarkChip);
        RefreshAllChips();
        RefreshStatus();
    }

    /// <summary>Who moves next in the draft, from the panel's toggle.</summary>
    public bool RedToMove => _redToMove;

    public void SetRedToMove(bool red)
    {
        _redToMove = red;
        TurnButton.Content = red ? "轮到红方" : "轮到黑方";
    }

    /// <summary>Applied pool and FEN for the current draft, or a problem string.</summary>
    public (string? Problem, string Fen, JieqiIdentityPool Pool) Build()
    {
        var problem = ConsistencyProblem();
        if (problem is not null || _editor is null) return (problem, "", ComputedPool());
        var fen = $"{JieqiBoardClassifier.BoardFen(_editor.Board)} {(RedToMove ? 'w' : 'b')} " +
                  $"{ComputedPool().Serialize()} 0 1";
        return (null, fen, ComputedPool());
    }

    private void WireCommon()
    {
        MoveButton.Click += (_, _) => { _editor?.SelectMove(); SyncTool(); };
        EraseButton.Click += (_, _) => { _editor?.SelectErase(); SyncTool(); };
        UndoButton.Click += (_, _) => { _editor?.Undo(); SyncBoard(); };
        ClearButton.Click += (_, _) => { _editor?.ClearKeepingKings(); SyncBoard(); };
        DarkButton.Click += (_, _) =>
        {
            _darkSelected = true;
            ToolHint.Text = "已选暗子：点击棋盘起始格放置；红黑由揭棋规则按坐标确定，无法确定时拒识。";
        };
        StandardButton.Click += (_, _) => StandardOpening();
        TurnButton.Click += (_, _) => SetRedToMove(!RedToMove);
        FlipButton.Click += (_, _) =>
        {
            _flipped = !_flipped;
            if (_board is not null) { _board.Flipped = _flipped; _board.Refresh(); }
        };
    }

    private void BuildCaptureChips()
    {
        BuildRow(RedCapturesPanel, _redChips, black: true);
        BuildRow(BlackCapturesPanel, _blackChips, black: false);
        BuildDarkChip(DarkCapturesPanel, _redDarkChip, "红暗子");
        BuildDarkChip(DarkCapturesPanel, _blackDarkChip, "黑暗子");
    }

    private void BuildRow(WrapPanel host, Dictionary<char, CaptureChip> map, bool black)
    {
        foreach (var type in PoolOrder)
        {
            var piece = black ? char.ToLowerInvariant(type) : type;
            var chip = new CaptureChip { Piece = piece, Max = JieqiIdentityPool.InitialCount(type) };
            AddChip(host, chip, $"{(black ? "黑方被吃" : "红方被吃")} {XiangqiGame.DisplayBoardPiece(piece)} · 左键+1 / 右键-1");
            map[type] = chip;
        }
    }

    private void BuildDarkChip(WrapPanel host, CaptureChip chip, string label) =>
        AddChip(host, chip, $"{label} · 左键+1 / 右键-1", dark: true, caption: label);

    private void AddChip(WrapPanel host, CaptureChip chip, string tip, bool dark = false, string? caption = null)
    {
        var icon = new PieceIcon { Width = 40, Height = 40, Piece = dark ? 'X' : chip.Piece };
        if (dark) icon.Opacity = .55;
        var count = new TextBlock { Text = "0", FontSize = 11, FontWeight = FontWeight.Bold,
            Foreground = Brushes.White, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var badge = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#9F3338")),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new Thickness(0, -4, -4, 0),
            IsVisible = false, Child = count };
        var root = new Border { Width = 46, Height = 46, Margin = new Thickness(0, 2, 10, 2),
            Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(root, tip);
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

    private static void ApplyCaptures(Dictionary<char, CaptureChip> map, JieqiCaptureState state, CaptureChip dark)
    {
        foreach (var c in PoolOrder)
        {
            var n = c switch { 'R' => state.R, 'N' => state.N, 'B' => state.B, 'A' => state.A, 'C' => state.C, 'P' => state.P, _ => 0 };
            if (map.TryGetValue(c, out var chip)) chip.Value = Math.Clamp(n, 0, chip.Max);
        }
        dark.Value = Math.Clamp(state.Unknown, 0, dark.Max);
    }

    private void OnBoardDoubleTapped(object? sender, RoutedEventArgs e)
    {
        if (_lastClicked is not { } square || _editor is null) return;
        _editor.SelectErase();
        _editor.Click(square);
        SyncBoard();
    }

    private void OnBoardClick(Square square)
    {
        if (_editor is null) return;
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
        SyncBoard();
    }

    private void StandardOpening()
    {
        if (_editor is null) return;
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
        if (_board is null || _editor is null) return;
        _board.SetupBoard = _editor.Board;
        _board.Refresh();
        RefreshStatus();
    }

    private void SyncTool()
    {
        if (_editor is null) return;
        ToolHint.Text = _editor.Tool switch
        {
            PositionEditorTool.Place => $"正在放置 {XiangqiGame.DisplayBoardPiece(_editor.PlacementPiece)}：点击格子连续放置。",
            PositionEditorTool.Erase => "擦除工具：点击棋子移除；也可直接双击格子。",
            _ => "选择/移动：先点棋子，再点目标格。",
        };
    }

    private JieqiIdentityPool ComputedPool() => JieqiCaptureReconciliation.ComputePool(
        _editor?.Board ?? new char[10, 9], RedCaptures, BlackCaptures);

    private static JieqiCaptureState CapturesFrom(Dictionary<char, CaptureChip> chips, CaptureChip dark)
        => new(ChipValue(chips, 'R'), ChipValue(chips, 'N'), ChipValue(chips, 'B'),
            ChipValue(chips, 'A'), ChipValue(chips, 'C'), ChipValue(chips, 'P'), dark.Value);

    private static int ChipValue(Dictionary<char, CaptureChip> map, char type)
        => map.TryGetValue(type, out var chip) ? chip.Value : 0;

    private string? ConsistencyProblem()
    {
        if (_editor is null) return "校准备用中。";
        if (JieqiGame.FindKing(_editor.Board, true) is null || JieqiGame.FindKing(_editor.Board, false) is null)
            return "棋盘必须各有一枚明置的红帅和黑将。";
        if (JieqiGame.CountDark(_editor.Board, true) > 0 && ComputedPool().Total(true) < JieqiGame.CountDark(_editor.Board, true))
            return "红方身份池少于棋盘上的红暗子数。";
        if (JieqiGame.CountDark(_editor.Board, false) > 0 && ComputedPool().Total(false) < JieqiGame.CountDark(_editor.Board, false))
            return "黑方身份池少于棋盘上的黑暗子数。";
        return JieqiBoardClassifier.ValidateBoard(_editor.Board);
    }

    private void RefreshStatus()
    {
        var pool = ComputedPool();
        PoolText.Text = $"身份池：红 {pool.SerializeSide(true)}　黑 {pool.SerializeSide(false)}" +
            $"（未知暗子：红{RedCaptures.Unknown} 黑{BlackCaptures.Unknown}）";
        Validation.Text = ConsistencyProblem() ?? "";
    }
}
