using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Headless acceptance for the standalone jieqi page. These tests render the real
/// control at the workstation sizes and at the compact vertical layout from fixed
/// fixtures and save PNGs, so a layout change is verified without starting the
/// application, an engine, a capture device or a session.
/// </summary>
public class JieqiTakeoverViewTests
{
    private static readonly (int Width, int Height)[] Sizes =
        [(580, 700), (620, 700), (720, 960), (720, 1400), (1000, 800), (1200, 700), (1360, 880)];

    private static void Capture(Window window, string name)
    {
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui"));
        Directory.CreateDirectory(folder);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(folder, name + ".png"));
    }

    [Fact]
    public async Task PageRendersEveryFixtureAtBothWindowSizes()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var states = new (string Name, JieqiTakeoverState State)[]
            {
                ("connected", JieqiTakeoverViewModel.Fixtures.Connected),
                ("observing", JieqiTakeoverViewModel.Fixtures.Observing),
                ("thinking", JieqiTakeoverViewModel.Fixtures.Thinking),
                ("pending", JieqiTakeoverViewModel.Fixtures.InputPending),
                ("paused", JieqiTakeoverViewModel.Fixtures.PausedVerification),
                ("black", JieqiTakeoverViewModel.Fixtures.ControllerBlack)
            };
            foreach (var (width, height) in Sizes)
            {
                foreach (var (name, state) in states)
                {
                    var window = new Window { Width = width, Height = height };
                    var page = new JieqiTakeoverView();
                    window.Content = page;
                    window.Show();
                    try
                    {
                        page.LoadFixture(state);
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();

                        AssertContained(page, window, "JieqiTakeoverView");
                        var board = page.FindControl<BoardView>("Board")!;
                        Assert.True(board.Bounds.Width > 300, $"{name} {width}x{height}: 棋盘宽 {board.Bounds.Width}");
                        Assert.True(board.Bounds.Height > 330, $"{name} {width}x{height}: 棋盘高 {board.Bounds.Height}");

                        // The page shows its own state, not a placeholder.
                        var connection = page.FindControl<TextBlock>("ConnectionText")!;
                        Assert.False(string.IsNullOrWhiteSpace(connection.Text));
                        Assert.NotEqual("未连接", connection.Text);
                        var turn = page.FindControl<TextBlock>("TurnText")!;
                        Assert.Contains("走棋", turn.Text);

                        if (name == "observing")
                        {
                            Assert.Equal("观察中 · 揭棋", connection.Text);
                            Assert.Equal("黑方走棋", turn.Text);
                            var last = page.FindControl<TextBlock>("LastMoveText")!;
                            Assert.Equal("上一手 h2h6C", last.Text);
                            // The move list must not be empty when a last move is shown.
                            var moves = page.FindControl<TextBlock>("MoveListText")!;
                            Assert.Contains("h2h6C", moves.Text);
                        }
                        if (name == "paused")
                        {
                            Assert.Contains("需核对", connection.Text);
                        }
                        if (name == "black")
                        {
                            var side = page.FindControl<TextBlock>("SideText")!;
                            Assert.Equal("接管黑方", side.Text);
                        }

                        Capture(window, $"jieqi-page-{name}-{width}x{height}");
                    }
                    finally { window.Close(); }
                }
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WideWindowsPutSummaryAndMovesBesideTheBoardAndNarrowKeepsTheStack()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            // A shown headless Window does not reliably resize in place, so each width
            // gets its own window; the page still runs the real SizeChanged path.
            static (JieqiTakeoverView Page, Window Window) Open(int width, int height)
            {
                var page = new JieqiTakeoverView();
                var window = new Window { Width = width, Height = height, Content = page };
                window.Show();
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing);
                window.UpdateLayout();
                return (page, window);
            }

            var wide = Open(1360, 880);
            try
            {
                var boardCard = wide.Page.FindControl<Border>("BoardCard")!;
                // Wide: summary left / board center / moves right.
                Assert.Equal(1, Grid.GetColumn(boardCard));
                Assert.Same(wide.Page.FindControl<StackPanel>("InfoPanel"),
                    wide.Page.FindControl<ScrollViewer>("LeftScroll")!.Content);
                Assert.Same(wide.Page.FindControl<StackPanel>("MovesPanel"),
                    wide.Page.FindControl<ScrollViewer>("RightScroll")!.Content);
            }
            finally { wide.Window.Close(); }

            var medium = Open(1000, 800);
            try
            {
                // Medium: board left, both card groups in one scrolling side column.
                var boardCard = medium.Page.FindControl<Border>("BoardCard")!;
                Assert.Equal(0, Grid.GetColumn(boardCard));
                var sideStack = medium.Page.FindControl<StackPanel>("SideStack")!;
                Assert.Contains(medium.Page.FindControl<StackPanel>("InfoPanel"), sideStack.Children);
                Assert.Contains(medium.Page.FindControl<StackPanel>("MovesPanel"), sideStack.Children);
                Assert.True(medium.Page.FindControl<ScrollViewer>("SideScroll")!.IsVisible);
            }
            finally { medium.Window.Close(); }

            var narrow = Open(620, 700);
            try
            {
                // Narrow: the original stack returns and the page scrolls.
                var boardCard = narrow.Page.FindControl<Border>("BoardCard")!;
                Assert.Equal(0, Grid.GetColumn(boardCard));
                var normal = narrow.Page.FindControl<Grid>("NormalWorkspace")!;
                Assert.Contains(narrow.Page.FindControl<StackPanel>("InfoPanel"), normal.Children);
                Assert.Contains(narrow.Page.FindControl<StackPanel>("MovesPanel"), normal.Children);
                Assert.False(narrow.Page.FindControl<ScrollViewer>("SideScroll")!.IsVisible);
            }
            finally { narrow.Window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task VerticalCardsFoldAndConfirmedMovesRenderAsNumberedRows()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var window = new Window { Width = 720, Height = 1400 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing);
                window.UpdateLayout();

                // The visible score sheet is built from the same tokens as MoveListText;
                // the plain text stays available for the empty state / automation.
                var rows = page.FindControl<StackPanel>("MoveRows")!;
                Assert.Equal(5, rows.Children.Count);
                Assert.Equal("5", page.FindControl<TextBlock>("MoveCountText")!.Text);
                Assert.False(page.FindControl<TextBlock>("MoveListText")!.IsVisible);

                var summary = page.FindControl<StackPanel>("SummaryBody")!;
                var summaryChevron = page.FindControl<Button>("SummaryChevron")!;
                summaryChevron.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.False(summary.IsVisible);
                summaryChevron.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.True(summary.IsVisible);

                var moves = page.FindControl<StackPanel>("MovesBody")!;
                var movesChevron = page.FindControl<Button>("MovesChevron")!;
                movesChevron.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.False(moves.IsVisible);

                var settings = page.FindControl<StackPanel>("SettingsPanel")!;
                var settingsChevron = page.FindControl<Button>("SettingsChevron")!;
                settingsChevron.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.False(settings.IsVisible);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BoardRendersTheFixtureJieqiPositionWithDarkPieces()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var window = new Window { Width = 1360, Height = 880 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing);
                window.UpdateLayout();
                var board = page.FindControl<BoardView>("Board")!;
                // The page binds the board to a real jieqi game, not to a fixture
                // game and not to a setup snapshot.
                Assert.NotNull(board.JieqiGame);
                Assert.Null(board.SetupBoard);
                Assert.Equal(JieqiTakeoverViewModel.Fixtures.Observing.CurrentFen, board.JieqiGame!.CurrentFen());
                // The fixture's own move list and last move must agree with that board.
                Assert.Equal(5, board.JieqiGame.TotalPly);
                Assert.Equal("h2h6C", board.JieqiGame.LastMove?.Token);
                Assert.True(JieqiGame.CountDark(board.JieqiGame.Board, true) > 0);
                Assert.True(JieqiGame.CountDark(board.JieqiGame.Board, false) > 0);
                // Real render pass: a face-down piece must not throw (X/x glyphs).
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task IdleStateStillShowsAnUsableConnectRow()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverState.Idle);
                window.UpdateLayout();

                // The regression: switching to jieqi used to leave every control
                // greyed out with no window selector and no connect button.
                var connect = page.FindControl<Button>("ConnectButton")!;
                var refresh = page.FindControl<Button>("RefreshWindowsButton")!;
                var windowBox = page.FindControl<SafeComboBox>("WindowBox")!;
                var start = page.FindControl<Button>("StartButton")!;
                var relocate = page.FindControl<Button>("RelocateButton")!;
                Assert.True(connect.IsEnabled, "未连接时连接按钮必须可用");
                Assert.Equal("连接并同步", connect.Content);
                Assert.True(refresh.IsEnabled, "未连接时刷新窗口按钮必须可用");
                Assert.True(windowBox.IsEnabled, "未连接时必须能选择目标窗口");
                Assert.False(start.IsEnabled, "未连接时不应允许开始接管");
                Assert.False(relocate.IsEnabled, "未连接时重新定位应禁用");

                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, c) => commands.Add(c);
                connect.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Contains(JieqiViewCommand.Connect, commands);
                Assert.Contains(JieqiViewCommand.RefreshWindows, commands);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StopButtonWorksInEveryPausedPhaseAndDisablesWhenIdle()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                var stop = page.FindControl<Button>("StopButton")!;
                var connect = page.FindControl<Button>("ConnectButton")!;
                var relocate = page.FindControl<Button>("RelocateButton")!;

                page.LoadFixture(JieqiTakeoverState.Idle);
                window.UpdateLayout();
                Assert.False(stop.IsEnabled, "未连接时停止应禁用");
                Assert.True(connect.IsEnabled, "停止后连接必须重新启用");
                Assert.False(relocate.IsEnabled, "停止后重新定位必须禁用");

                // Both paused phases and Finished own a live session, so the page must
                // expose Stop. CanStop comes from the real session projection (covered
                // by the session test), not from the page's own phase list.
                foreach (var phase in new[] { JieqiPhase.Connected, JieqiPhase.Observing,
                             JieqiPhase.Thinking, JieqiPhase.InputPending,
                             JieqiPhase.PausedAmbiguity, JieqiPhase.PausedVerification,
                             JieqiPhase.Finished })
                {
                    var state = JieqiTakeoverViewModel.Fixtures.Observing with { Phase = phase, CanStop = true };
                    page.LoadFixture(state);
                    window.UpdateLayout();
                    Assert.True(stop.IsEnabled, $"{phase} 时停止按钮必须可点击");
                }

                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, c) => commands.Add(c);
                stop.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Contains(JieqiViewCommand.Stop, commands);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectFeedbackIsVisibleInTheJieqiPage()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverState.Idle);
                window.UpdateLayout();
                var status = page.FindControl<TextBlock>("StatusText")!;

                page.SetNotice("正在检查屏幕录制与输入权限…");
                Assert.Equal("正在检查屏幕录制与输入权限…", status.Text);

                // A live phase takes over from the connect notice again.
                page.ApplyState(JieqiTakeoverViewModel.Fixtures.Observing);
                window.UpdateLayout();
                Assert.Equal("观察中：等待对方落子。", status.Text);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WindowChoicesCanBeSetAndSelectedWithoutASession()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverState.Idle);
                var windows = new[]
                {
                    new ExternalWindow(11, 200, "天天象棋", 0, 0, 800, 600),
                    new ExternalWindow(12, 201, "记事本", 0, 0, 700, 500)
                };
                page.SetWindowChoices(windows);
                window.UpdateLayout();

                var box = page.FindControl<SafeComboBox>("WindowBox")!;
                Assert.Equal(2, box.ItemCount);
                // The "象棋" window is preferred when several are available.
                Assert.Equal(0, box.SelectedIndex);
                Assert.Equal(windows[0].Id, page.SelectedWindow!.Id);

                box.SelectedIndex = 1;
                window.UpdateLayout();
                Assert.Equal(windows[1].Id, page.SelectedWindow!.Id);
                Assert.Contains("记事本", page.FindControl<TextBlock>("TargetText")!.Text);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectedStateSwapsConnectForRelocate()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Connected);
                window.UpdateLayout();
                Assert.False(page.FindControl<Button>("ConnectButton")!.IsEnabled);
                Assert.Equal("连接并同步", page.FindControl<Button>("ConnectButton")!.Content);
                Assert.True(page.FindControl<Button>("RelocateButton")!.IsEnabled);
                Assert.True(page.FindControl<Button>("StartButton")!.IsEnabled);
                Assert.False(page.FindControl<SafeComboBox>("WindowBox")!.IsEnabled);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FixturesDoNotEnableCommandsWithoutASession()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1200, Height = 700, Content = page };
            window.Show();
            try
            {
                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, command) => commands.Add(command);

                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Connected);
                window.UpdateLayout();
                // A fixture reports CanStart, but no session is bound, so a click must
                // not pretend a takeover began.
                var start = page.FindControl<Button>("StartButton")!;
                start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.Contains(JieqiViewCommand.Start, commands);
                Assert.False(page.IsBound);

                // Changing side/turn in a preview must not emit commands: the selectors
                // are display-only until a session exists.
                commands.Clear();
                var side = page.FindControl<SafeComboBox>("SideBox")!;
                side.SelectedIndex = 1;
                window.UpdateLayout();
                Assert.Empty(commands);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PageReflectsStateChangesWithoutRebuildingControls()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Connected);
                window.UpdateLayout();
                var connection = page.FindControl<TextBlock>("ConnectionText")!;
                Assert.Equal("已连接 · 揭棋", connection.Text);

                page.ApplyState(JieqiTakeoverViewModel.Fixtures.InputPending);
                window.UpdateLayout();
                Assert.Equal("落子待确认 · 揭棋", connection.Text);

                page.ApplyState(JieqiTakeoverViewModel.Fixtures.PausedVerification);
                window.UpdateLayout();
                Assert.Equal("已暂停 · 需核对落子", connection.Text);
                Assert.Contains("未得到棋盘确认", page.FindControl<TextBlock>("StatusText")!.Text);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EmptyProjectionLeavesTheBoardUnboundInsteadOfThrowing()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1200, Height = 700, Content = page };
            window.Show();
            try
            {
                page.ApplyState(JieqiTakeoverState.Idle);
                window.UpdateLayout();
                var board = page.FindControl<BoardView>("Board")!;
                Assert.Null(board.JieqiGame);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    private static void AssertContained(Control control, Window window, string name)
    {
        var bounds = control.TranslatePoint(new Point(0, 0), window) ?? new Point(double.NaN, double.NaN);
        Assert.True(double.IsFinite(bounds.X) && double.IsFinite(bounds.Y), $"{name} 没有布局位置");
        Assert.True(bounds.X >= -1, $"{name} 左边越界：{bounds.X}");
        Assert.True(bounds.Y >= -1, $"{name} 上边越界：{bounds.Y}");
        Assert.True(bounds.X + control.Bounds.Width <= window.ClientSize.Width + 1,
            $"{name} 右边越界：{bounds.X + control.Bounds.Width} > {window.ClientSize.Width}");
        Assert.True(bounds.Y + control.Bounds.Height <= window.ClientSize.Height + 1,
            $"{name} 下边越界：{bounds.Y + control.Bounds.Height} > {window.ClientSize.Height}");
    }
}

/// <summary>
/// The review window is the other jieqi-only page; it must render from a synthetic
/// read so its layout and pool text can be checked without the Web16 model.
/// </summary>
public class JieqiSetupPreviewTests
{
    [Fact]
    public async Task ReviewWindowRendersFromAFixedReadAndShowsBothPools()
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var window = JieqiSetupPreview.Create(1160, 880);
            window.Show();
            try
            {
                window.UpdateLayout();
                var board = window.FindControl<BoardView>("Board")!;
                Assert.NotNull(board.SetupBoard);
                Assert.True(JieqiGame.CountDark(board.SetupBoard!, true) > 0);
                Assert.True(JieqiGame.CountDark(board.SetupBoard!, false) > 0);

                var pool = window.FindControl<TextBlock>("PoolText")!;
                // Both sides must be readable: the combined pool token has no space,
                // so a split-based render showed a permanently empty black side.
                Assert.Contains("红 R2A2C1P4N1B2", pool.Text);
                Assert.Contains("黑 r1a1c1p4n2b2", pool.Text);
                Assert.Contains("未知暗子：红1 黑1", pool.Text);

                // Both sides' chips must be restored, including the separate unknown
                // face-down chip. A direction bug would invert the N/R reductions;
                // dropping the dark chip would show 红0 黑0 here.
                Assert.Contains("C1P4N1", (pool.Text ?? "").Split('　').First());
                var validation = window.FindControl<TextBlock>("Validation")!;
                Assert.True(string.IsNullOrEmpty(validation.Text),
                    "预览局面应自洽，实际：" + validation.Text);

                var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui"));
                Directory.CreateDirectory(folder);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame!.Save(Path.Combine(folder, "jieqi-setup-preview-1160x880.png"));
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1366, 768)]
    [InlineData(1600, 900)]
    public async Task JieqiSetupWindowKeepsActionsVisibleAtWorkstationSizes(int width, int height)
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var window = JieqiSetupPreview.Create(width, height);
            window.Show();
            try
            {
                window.UpdateLayout();
                var confirm = window.FindControl<Button>("ConfirmButton")!;
                var cancel = window.FindControl<Button>("CancelButton")!;
                var confirmPos = confirm.TranslatePoint(new Point(0, 0), window)!.Value;
                var cancelPos = cancel.TranslatePoint(new Point(0, 0), window)!.Value;
                Assert.True(confirmPos.Y + confirm.Bounds.Height <= window.Bounds.Height,
                    $"确认按钮超出窗口：{confirmPos.Y + confirm.Bounds.Height} > {window.Bounds.Height}");
                Assert.True(cancelPos.Y + cancel.Bounds.Height <= window.Bounds.Height,
                    $"取消按钮超出窗口：{cancelPos.Y + cancel.Bounds.Height} > {window.Bounds.Height}");
                var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui"));
                Directory.CreateDirectory(folder);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame!.Save(Path.Combine(folder, $"jieqi-setup-fit-{width}x{height}.png"));
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(720, 1600)]
    [InlineData(1360, 880)]
    [InlineData(1200, 700)]
    [InlineData(620, 700)]
    public async Task CalibrationWorkspaceRendersAtBothSizes(int width, int height)
    {
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var window = new Window { Width = width, Height = height };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Connected);
                var game = new JieqiGame();
                page.BeginCalibration(game, flipped: false);
                window.UpdateLayout();
                Assert.True(page.IsCalibrating);
                Assert.True(page.FindControl<Grid>("CalibrationWorkspace")!.IsVisible);
                Assert.False(page.FindControl<Grid>("NormalWorkspace")!.IsVisible);
                var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../artifacts/ui"));
                Directory.CreateDirectory(folder);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame!.Save(Path.Combine(folder, $"jieqi-calibration-{width}x{height}.png"));

                page.EndCalibration();
                window.UpdateLayout();
                Assert.False(page.IsCalibrating);
                Assert.False(page.FindControl<Grid>("CalibrationWorkspace")!.IsVisible);
                Assert.True(page.FindControl<Grid>("NormalWorkspace")!.IsVisible);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TheSideSelectorsWorkBeforeConnectingAndCarryIntoTheConnect()
    {
        // The takeover page's 接管 / 轮到 selectors are the connect parameters. They used to
        // be disabled until a session existed, so a choice made here before connecting was
        // impossible to express and the session took the review window's default — which is
        // how a takeover ended up waiting for a side that was never going to move.
        await JieqiUiSession.Session.Dispatch(() =>
        {
            var page = new JieqiTakeoverView();
            var window = new Window { Width = 1360, Height = 880, Content = page };
            window.Show();
            try
            {
                page.LoadFixture(JieqiTakeoverState.Idle);
                window.UpdateLayout();

                var side = page.FindControl<SafeComboBox>("SideBox")!;
                var turn = page.FindControl<SafeComboBox>("TurnBox")!;
                Assert.True(side.IsEnabled, "未连接时接管方选择必须可用");
                Assert.True(turn.IsEnabled, "未连接时轮到谁选择必须可用");

                Assert.True(page.SelectedControllerRed);
                Assert.True(page.SelectedTurnRed);
                var commands = new List<JieqiViewCommand>();
                page.CommandRequested += (_, c) => commands.Add(c);
                // LoadFixture is the preview seam and deliberately raises no commands, so
                // drive the selector the way the real page does.
                turn.SelectedIndex = 1;
                page.RaiseForTest(JieqiViewCommand.TurnBlack);
                Assert.Contains(JieqiViewCommand.TurnBlack, commands);
                Assert.False(page.SelectedTurnRed, "页面必须保留用户选的黑方行棋");
                Assert.True(page.SelectedControllerRed, "接管方没有被动过");

                // ShowSelection seeds the page before the user touches it, and raises no
                // commands. Once touched, the connect flow reads these values instead of
                // the review window's.
                var before = commands.Count;
                page.ShowSelection(controllerRed: false, turnRed: false);
                Assert.False(page.SelectedControllerRed);
                Assert.False(page.SelectedTurnRed);
                Assert.Equal(before, commands.Count);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }
}
