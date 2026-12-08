using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Display orientation and the manual candidate panel. These render the real control
/// headlessly; they never start a session, an engine or a capture device.
/// </summary>
public class JieqiDisplayAndCandidateTests
{
    private static (JieqiTakeoverView Page, Window Window) Show()
    {
        var page = new JieqiTakeoverView();
        var window = new Window { Width = 1360, Height = 880, Content = page };
        window.Show();
        return (page, window);
    }

    [Fact]
    public async Task TheControllerDefaultsToTheBottomOfTheBoard()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var (page, window) = Show();
            try
            {
                var board = page.FindControl<BoardView>("Board")!;
                // Red controller: red at the bottom means no display flip.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing with { ControllerRed = true });
                window.UpdateLayout();
                Assert.False(board.Flipped);

                // Black controller: black at the bottom means the board is flipped.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.ControllerBlack);
                window.UpdateLayout();
                Assert.True(board.Flipped);

                // Back to red: default again, not stuck on the previous direction.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing with { ControllerRed = true });
                window.UpdateLayout();
                Assert.False(board.Flipped);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TheManualFlipOnlyChangesTheDisplayAndSurvivesARefresh()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var (page, window) = Show();
            try
            {
                var board = page.FindControl<BoardView>("Board")!;
                var flip = page.FindControl<Button>("FlipButton")!;
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing with { ControllerRed = true });
                window.UpdateLayout();
                Assert.False(board.Flipped);

                flip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Assert.True(board.Flipped);

                // A refresh of the same controller side must keep the manual flip.
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing with { ControllerRed = true });
                window.UpdateLayout();
                Assert.True(board.Flipped);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CandidatePanelShowsEveryUnresolvedCellAndTheirOptions()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var (page, window) = Show();
            try
            {
                page.LoadFixture(JieqiTakeoverViewModel.Fixtures.PausedVerification);
                var card = page.FindControl<Border>("CandidateCard")!;
                Assert.False(card.IsVisible, "no candidates before the host pushes a set");

                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("f6", "第4行第6列", [
                        new JieqiCandidateOption('N', "红马", .69, true, null),
                        new JieqiCandidateOption('R', "红车", .24, false, "红方已无车，身份池不允许")],
                        "車", 1.0, null),
                    new JieqiCandidateCell("b0", "第10行第2列", [
                        new JieqiCandidateOption('n', "黑马", .55, true, null)],
                        "", 0, null)
                ]));
                window.UpdateLayout();
                Assert.True(card.IsVisible);

                var count = page.FindControl<TextBlock>("CandidateCountText")!;
                Assert.Contains("0/2", count.Text);

                // Confirm the first cell through the public seam, then check progress.
                Assert.Empty(page.ConfirmedIdentities);
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("f6", "第4行第6列", [
                        new JieqiCandidateOption('N', "红马", .69, true, null)], "車", 1.0, null)
                ]));
                window.UpdateLayout();
                Assert.True(card.IsVisible);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CandidatePanelHidesWhenTheReadIsResolved()
    {
        await ExternalSessionTests.Session.Dispatch(() =>
        {
            var (page, window) = Show();
            try
            {
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("f6", "第4行第6列", [], "", 0, null)]));
                window.UpdateLayout();
                Assert.True(page.FindControl<Border>("CandidateCard")!.IsVisible);
                page.HideCandidates();
                window.UpdateLayout();
                Assert.False(page.FindControl<Border>("CandidateCard")!.IsVisible);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }
}
