using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;

namespace PaddiXiangqi.Views;

public sealed record JieqiSetupResult(string Fen, bool ControllerRed, int ThinkSeconds,
    bool SaveSamples, string CapturesSummary, JieqiCaptureState RedCaptures, JieqiCaptureState BlackCaptures);

/// <summary>
/// Takeover confirmation for jieqi mode: shows what recognition found (revealed pieces,
/// face-down candidates, uncertain cells), lets the user correct every cell, record
/// captured pieces (including unknown-identity darks), derives the identity pools from
/// board minus captures, and refuses inconsistent states before the engine starts.
/// </summary>
public partial class JieqiSetupWindow : Window
{
    private char[,] _board;
    private readonly HashSet<Square> _uncertain = [];
    private static readonly (char Type, string Label)[] RedPieces = [('R', "俥"), ('N', "傌"), ('B', "相"), ('A', "仕"), ('C', "炮"), ('P', "兵")];
    private static readonly (char Type, string Label)[] BlackPieces = [('r', "車"), ('n', "馬"), ('b', "象"), ('a', "士"), ('c', "砲"), ('p', "卒")];

    // Parameterless construction supports the Avalonia designer/runtime XAML loader.
    public JieqiSetupWindow()
    {
        InitializeComponent();
        _board = new char[10, 9];
    }

    public JieqiSetupWindow(JieqiRead read, bool suggestRedToMove, bool allowSampleCollection = true,
        JieqiCaptureState? redCaptures = null, JieqiCaptureState? blackCaptures = null,
        string? modelName = null)
    {
        InitializeComponent();
        SampleCheck.IsEnabled = allowSampleCollection;
        if (redCaptures is { } rc) { RedCapR.Value = rc.R; RedCapN.Value = rc.N; RedCapB.Value = rc.B;
            RedCapA.Value = rc.A; RedCapC.Value = rc.C; RedCapP.Value = rc.P; RedCapUnknown.Value = rc.Unknown; }
        if (blackCaptures is { } bc) { BlackCapR.Value = bc.R; BlackCapN.Value = bc.N; BlackCapB.Value = bc.B;
            BlackCapA.Value = bc.A; BlackCapC.Value = bc.C; BlackCapP.Value = bc.P; BlackCapUnknown.Value = bc.Unknown; }
        _board = read.ToBoard();
        foreach (var square in read.Uncertain) _uncertain.Add(square);
        TurnBox.SelectedIndex = suggestRedToMove ? 0 : 1;
        ThinkSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(Slider.Value)) ThinkText.Text = $"{(int)ThinkSlider.Value} 秒";
        };
        foreach (var box in new NumericUpDown[] { RedCapR, RedCapN, RedCapB, RedCapA, RedCapC, RedCapP,
            BlackCapR, BlackCapN, BlackCapB, BlackCapA, BlackCapC, BlackCapP, RedCapUnknown, BlackCapUnknown })
            box.ValueChanged += (_, _) => RefreshPool();
        BoardCanvas.PointerPressed += OnBoardClick;
        UncertainText.Text = read.Uncertain.Count == 0
            ? "识别结果无待确认格。"
            : $"待确认格 {read.Uncertain.Count} 个（橙色圈标记），请逐个修正后再确认。";
        if (!string.IsNullOrEmpty(modelName)) ModelText.Text = $"识别模型：{modelName}";
        if (read.Rejected.Count > 0)
            ProblemText.Text = $"规则拒识暗子 {read.Rejected.Count} 格（暗子红黑无法唯一确定，已按空位处理，必须人工确认）。";
        RenderBoard();
        RefreshPool();
    }

    private static string Glyph(char piece) => char.ToUpperInvariant(piece) switch
    {
        'R' => char.IsUpper(piece) ? "俥" : "車", 'N' => char.IsUpper(piece) ? "傌" : "馬",
        'B' => char.IsUpper(piece) ? "相" : "象", 'A' => char.IsUpper(piece) ? "仕" : "士",
        'C' => char.IsUpper(piece) ? "炮" : "砲", 'P' => char.IsUpper(piece) ? "兵" : "卒",
        'K' => char.IsUpper(piece) ? "帥" : "將", _ => "?"
    };

    private void RenderBoard()
    {
        var canvas = BoardCanvas;
        canvas.Children.Clear();
        var dx = canvas.Width / 9; var dy = canvas.Height / 10;
        var grid = new Pen(new SolidColorBrush(Color.FromRgb(128, 92, 52)), 1.2);
        for (var f = 0; f < 9; f++) canvas.Children.Add(new Line { StartPoint = new Point((f + 0.5) * dx, 0), EndPoint = new Point((f + 0.5) * dx, canvas.Height), Stroke = grid.Brush, StrokeThickness = 1.2 });
        for (var r = 0; r < 10; r++) canvas.Children.Add(new Line { StartPoint = new Point(0, (r + 0.5) * dy), EndPoint = new Point(canvas.Width, (r + 0.5) * dy), Stroke = grid.Brush, StrokeThickness = 1.2 });
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            var piece = _board[r, f];
            var center = new Point((f + 0.5) * dx, (r + 0.5) * dy);
            if (piece != '\0')
            {
                var dark = JieqiGame.IsDark(piece);
                var brush = new SolidColorBrush(dark ? Color.FromRgb(96, 74, 52)
                    : char.IsUpper(piece) ? Color.FromRgb(170, 42, 50) : Color.FromRgb(32, 40, 45));
                canvas.Children.Add(new Ellipse { Width = dx * .55, Height = dy * .44, Margin = new Thickness(center.X - dx * .275, center.Y - dy * .22, 0, 0), Fill = brush });
                if (!dark)
                    canvas.Children.Add(new TextBlock
                    {
                        Text = Glyph(piece), Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeight.Bold,
                        Margin = new Thickness(center.X - 9, center.Y - 12, 0, 0)
                    });
            }
            if (_uncertain.Contains(new Square(f, r)))
                canvas.Children.Add(new Ellipse
                {
                    Width = dx * .62, Height = dy * .5,
                    Margin = new Thickness(center.X - dx * .31, center.Y - dy * .25, 0, 0),
                    Stroke = new SolidColorBrush(Color.FromRgb(230, 145, 30)), StrokeThickness = 2.2
                });
        }
    }

    private void OnBoardClick(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(BoardCanvas);
        var dx = BoardCanvas.Width / 9; var dy = BoardCanvas.Height / 10;
        var file = (int)(point.Position.X / dx); var rank = (int)(point.Position.Y / dy);
        if (file is < 0 or > 8 || rank is < 0 or > 9) return;
        var square = new Square(file, rank);
        char value;
        if (ToolDark.IsChecked == true)
        {
            var role = JieqiGame.DarkRole(square, true) != '\0' ? 'X' : JieqiGame.DarkRole(square, false) != '\0' ? 'x' : '\0';
            if (role == '\0')
            {
                ProblemText.Text = "暗子只能放在本方起始格（揭棋规则）。";
                return;
            }
            value = role;
        }
        else if (ToolEmpty.IsChecked == true) value = '\0';
        else if (ToolRed.IsChecked == true) value = RedPieces[RedPieceBox.SelectedIndex].Type;
        else value = BlackPieces[BlackPieceBox.SelectedIndex].Type;
        _board[rank, file] = value;
        _uncertain.Remove(square);
        ProblemText.Text = "";
        RenderBoard();
        RefreshPool();
    }

    private static int CapInt(NumericUpDown box) => (int)(box.Value ?? 0m);

    private JieqiIdentityPool ComputedPool()
    {
        var pool = new JieqiIdentityPool { Red = [2, 2, 2, 5, 2, 2], Black = [2, 2, 2, 5, 2, 2] };
        for (var r = 0; r < 10; r++) for (var f = 0; f < 9; f++)
        {
            var piece = _board[r, f];
            if (piece == '\0' || JieqiGame.IsDark(piece)) continue;
            pool.Deduct(char.IsUpper(piece), char.ToUpperInvariant(piece));
        }
        foreach (var (slot, box) in new[] { (0, RedCapR), (1, RedCapA), (2, RedCapC), (3, RedCapP), (4, RedCapN), (5, RedCapB) })
            pool.Red[slot] = Math.Max(0, pool.Red[slot] - CapInt(box));
        foreach (var (slot, box) in new[] { (0, BlackCapR), (1, BlackCapA), (2, BlackCapC), (3, BlackCapP), (4, BlackCapN), (5, BlackCapB) })
            pool.Black[slot] = Math.Max(0, pool.Black[slot] - CapInt(box));
        return pool;
    }

    private string? ConsistencyProblem()
    {
        if (JieqiGame.FindKing(_board, true) is null || JieqiGame.FindKing(_board, false) is null)
            return "棋盘必须各有一枚明置的红帅和黑将。";
        if (JieqiGame.CountDark(_board, true) > 0 && ComputedPool().Total(true) < JieqiGame.CountDark(_board, true))
            return "红方身份池少于棋盘上的红暗子数。";
        if (JieqiGame.CountDark(_board, false) > 0 && ComputedPool().Total(false) < JieqiGame.CountDark(_board, false))
            return "黑方身份池少于棋盘上的黑暗子数。";
        var problem = JieqiBoardClassifier.ValidateBoard(_board);
        if (problem is not null) return problem;
        if (_uncertain.Count > 0) return $"还有 {_uncertain.Count} 个待确认格未处理。";
        return null;
    }

    private void RefreshPool()
    {
        var pool = ComputedPool();
        PoolText.Text = $"身份池：红 {RedPart(pool.Serialize())}　黑 {BlackPart(pool.Serialize())}" +
            $"　（吃掉的未知暗子不参与扣减：红{RedCapUnknown.Value ?? 0} 黑{BlackCapUnknown.Value ?? 0}）";
        var problem = ConsistencyProblem();
        ProblemText.Text = problem ?? "";
        ConfirmButton.IsEnabled = problem is null;
    }

    private static string RedPart(string serialized) => serialized == "-" ? "-" :
        serialized.TakeWhile(char.IsUpper).Count() == 0 ? "-" : new string(serialized.TakeWhile(char.IsUpper).ToArray());

    private static string BlackPart(string serialized) => serialized == "-" ? "-" :
        new string(serialized.SkipWhile(char.IsUpper).ToArray());

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);

    private void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        var problem = ConsistencyProblem();
        if (problem is not null) { ProblemText.Text = problem; return; }
        var redToMove = TurnBox.SelectedIndex == 0;
        var fen = $"{JieqiBoardClassifier.BoardFen(_board)} {(redToMove ? 'w' : 'b')} {ComputedPool().Serialize()} 0 1";
        var captures = $"红吃 R{CapInt(RedCapR)} N{CapInt(RedCapN)} B{CapInt(RedCapB)} A{CapInt(RedCapA)} " +
            $"C{CapInt(RedCapC)} P{CapInt(RedCapP)} 未知{CapInt(RedCapUnknown)}；" +
            $"黑吃 R{CapInt(BlackCapR)} N{CapInt(BlackCapN)} B{CapInt(BlackCapB)} A{CapInt(BlackCapA)} " +
            $"C{CapInt(BlackCapC)} P{CapInt(BlackCapP)} 未知{CapInt(BlackCapUnknown)}";
        var redState = new JieqiCaptureState(CapInt(RedCapR), CapInt(RedCapN), CapInt(RedCapB),
            CapInt(RedCapA), CapInt(RedCapC), CapInt(RedCapP), CapInt(RedCapUnknown));
        var blackState = new JieqiCaptureState(CapInt(BlackCapR), CapInt(BlackCapN), CapInt(BlackCapB),
            CapInt(BlackCapA), CapInt(BlackCapC), CapInt(BlackCapP), CapInt(BlackCapUnknown));
        Close(new JieqiSetupResult(fen, ControllerBox.SelectedIndex == 0, (int)ThinkSlider.Value,
            SampleCheck.IsEnabled && SampleCheck.IsChecked == true, captures, redState, blackState));
    }
}
