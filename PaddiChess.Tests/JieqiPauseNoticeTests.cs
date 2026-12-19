using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PaddiXiangqi.Core;
using PaddiXiangqi.External;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// The 20261213 18:25 field report: the page's badge said the session was paused, while the
/// bottom line still read "已连接，可开始接管" — two different things at once. Phase 6 makes
/// 「开始接管」 the unified start/resume entry, so the paused line names the pause, its real
/// reason and the unified action that resolves it (「开始接管」), never a stale notice.
/// </summary>
public class JieqiPauseNoticeTests
{
    private static JieqiTakeoverState Paused(JieqiPhase phase, string status) =>
        JieqiTakeoverViewModel.Fixtures.PausedVerification with
        { Phase = phase, Status = status };

    private static (Window Window, JieqiTakeoverView Page) Show(JieqiTakeoverState state)
    {
        var window = new Window { Width = 1200, Height = 700 };
        var page = new JieqiTakeoverView();
        window.Content = page;
        window.Show();
        page.LoadFixture(state);
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return (window, page);
    }

    private static string StatusLine(JieqiTakeoverView page) =>
        page.FindControl<TextBlock>("StatusText")!.Text ?? "";

    [Fact]
    public async Task APausedPageNeverAdvertisesThatTakeoverCanStart()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            foreach (var phase in new[] { JieqiPhase.PausedAmbiguity, JieqiPhase.PausedVerification })
            {
                var (window, page) = Show(Paused(phase, "上次发送的着法 g3g4 无法由当前局面确认。"));
                try
                {
                    // A stale connect notice must not survive into a paused page.
                    page.SetNotice("[揭棋] 已连接，可开始接管。校对识别完成，请确认局面与吃子信息。");
                    Dispatcher.UIThread.RunJobs();

                    var line = StatusLine(page);
                    Assert.DoesNotContain("可开始接管", line);
                    // It states the real reason …
                    Assert.Contains("g3g4", line);
                    // … and the unified action that can actually resolve it.
                    Assert.Contains("开始接管", line);

                    // Phase 6: the unified Start entry is clickable while paused.
                    var start = page.FindControl<Button>("StartButton")!;
                    Assert.True(start.IsEnabled);
                }
                finally { window.Close(); }
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task APauseWaitingOnADarkPiecePointsAtTheCandidatePanel()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, page) = Show(Paused(JieqiPhase.PausedAmbiguity,
                "第6行第7列的棋子身份无法确认。"));
            try
            {
                page.ShowCandidates(new JieqiCandidateSet([
                    new JieqiCandidateCell("g4", "第6行第7列（红方暗子 g3g4 的翻开身份）",
                        [new JieqiCandidateOption('R', "红车", 0.75, true, null)], "車", 0.75, null)
                ]));
                Dispatcher.UIThread.RunJobs();

                var line = StatusLine(page);
                // The candidate panel is the answer, not a re-locate that would read the same
                // unreadable square again.
                Assert.Contains("候选", line);
                Assert.DoesNotContain("请点击「重新定位」重新读取棋盘，或点", line);

                // Hiding the panel restores the unified start advice.
                page.HideCandidates();
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("开始接管", StatusLine(page));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AConnectedPageStillShowsTheConnectNotice()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, page) = Show(JieqiTakeoverViewModel.Fixtures.Connected);
            try
            {
                page.SetNotice("[揭棋] 已连接，可开始接管。");
                Dispatcher.UIThread.RunJobs();
                // Not paused, so the notice is the right thing to show.
                Assert.Contains("可开始接管", StatusLine(page));
                Assert.True(page.FindControl<Button>("StartButton")!.IsEnabled);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task APausedPageWithNoRecordedReasonStillNamesAnAction()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, page) = Show(Paused(JieqiPhase.PausedVerification, ""));
            try
            {
                var line = StatusLine(page);
                Assert.False(string.IsNullOrWhiteSpace(line));
                Assert.Contains("开始接管", line);
                Assert.DoesNotContain("可开始接管", line);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
}
