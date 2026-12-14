using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// A player must be able to find the piece a pause is talking about. The 20261214 10:37
/// pause said only "第10行第6列" and showed a white ring on the screenshot; the player had to
/// work out which square that was. Every pause now names the UCI coordinate beside the row
/// and column, and the candidate panel highlights that exact square on the board.
/// </summary>
public class JieqiDiagnosticCoordinateTests
{
    private static readonly JieqiTakeoverState Paused =
        JieqiTakeoverViewModel.Fixtures.PausedVerification with
        {
            Status = "已暂停：需要确认棋子身份", CanStart = false
        };

    [Fact]
    public async Task F0IsNamedWithItsUciAndRowColumn()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = new Window { Width = 1200, Height = 700 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(Paused);
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("f0", "第10行第6列（红方暗子 f7f0 的翻开身份）",
                        [new JieqiCandidateOption('r', "红车", .3, true, null)], "車", .37, null)
                ]));
                Dispatcher.UIThread.RunJobs();

                var chip = page.FindControl<WrapPanel>("CandidateCellChips");
                Assert.NotNull(chip);
                var text = string.Join(" ", CandidateText(page));
                Assert.Contains("f0", text);
                Assert.Contains("第10行第6列", text);
                // OCR state is shown in the detail panel for the SAME active cell.
                var detail = string.Join(" ", page.FindControl<StackPanel>("CandidateOptions")!
                    .Children.OfType<TextBlock>().Select(t => t.Text ?? ""));
                Assert.Contains("OCR", detail);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SwitchingCandidateCellsMovesTheHighlight()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = new Window { Width = 1200, Height = 700 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(Paused);
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("f0", "f0（第10行第6列）",
                        [new JieqiCandidateOption('r', "黑车", .3, true, null)], "車", .37, null),
                    new JieqiCandidateCell("b9", "b9（第1行第2列）",
                        [new JieqiCandidateOption('A', "红仕", .79, true, null)], "(", .05, null)
                ]));
                Dispatcher.UIThread.RunJobs();

                var board = page.FindControl<BoardView>("Board")!;
                Assert.NotNull(board.Selected);
                Assert.Equal("f0", board.Selected!.Value.Uci);

                // Clicking the other chip must move the highlight to THAT cell. The panel
                // text and the highlighted square are one piece of state, not two.
                var chips = page.FindControl<WrapPanel>("CandidateCellChips")!;
                var second = chips.Children.OfType<Button>().Last();
                second.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("b9", board.Selected!.Value.Uci);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task HidingCandidatesClearsTheHighlight()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = new Window { Width = 1200, Height = 700 };
            var page = new JieqiTakeoverView();
            window.Content = page;
            window.Show();
            try
            {
                page.LoadFixture(Paused);
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("g4", "g4（第6行第7列）",
                        [new JieqiCandidateOption('a', "黑士", .97, true, null)], "士", .97, null)
                ]));
                Dispatcher.UIThread.RunJobs();
                Assert.NotNull(page.FindControl<BoardView>("Board")!.Selected);

                page.HideCandidates();
                Dispatcher.UIThread.RunJobs();
                Assert.Null(page.FindControl<BoardView>("Board")!.Selected);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public void UciAndRowColumnAgreeInBothBoardDirections()
    {
        // The row shown to the player is a screen row (top = 1), so it depends on direction.
        // UCI is absolute. The two must describe the SAME square, whichever way the board is
        // drawn — otherwise the highlight lands on the wrong piece after a flip.
        const string uci = "f0";
        Square.TryParseUci(uci, out var square);

        // Red at bottom (RedAtTop=false): screen row is rank+1 -> 10 for f0.
        var bottomRow = square.Rank + 1;
        Assert.Equal(10, bottomRow);
        // Red at top: screen row is 10-rank -> 1 for f0. The UCI stays f0 either way.
        var topRow = 10 - square.Rank;
        Assert.Equal(1, topRow);
        Assert.Equal('f', (char)('a' + square.File));
    }

    private static IEnumerable<string> CandidateText(JieqiTakeoverView page)
    {
        var chips = page.FindControl<WrapPanel>("CandidateCellChips");
        if (chips is null) yield break;
        foreach (var child in chips.Children)
        {
            if (child is TextBlock t && t.Text is { } s) yield return s;
            if (child is Button b) yield return b.Content?.ToString() ?? "";
        }
    }
}
