using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Main-window integration for the jieqi/ordinary mode split. The properties under
/// test are the ones the audit found broken: shared _externalRunning, control-row
/// overwrites, mode switching without stopping the old session, and view visibility.
/// </summary>
[Collection("Desktop integration")]
public class MainWindowJieqiModeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T Get<T>(object target, string name) =>
        (T)target.GetType().GetField(name, Private)!.GetValue(target)!;

    private static void Set(object target, string name, object? value) =>
        target.GetType().GetField(name, Private)!.SetValue(target, value);

    private static MainWindow Open(int width = 1360, int height = 880)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"paddi-jieqi-mode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", Path.Combine(folder, "settings.json"));
        var window = new MainWindow { Width = width, Height = height };
        window.Show();
        window.UpdateLayout();
        return window;
    }

    [Fact]
    public async Task ModeSelectorDrivesExactlyOneViewAndNeverSharesRunningFlag()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = Open();
            var previousPath = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
            try
            {
                var mode = window.FindControl<SafeComboBox>("ExternalGameModeBox")!;
                var jieqiPage = window.FindControl<JieqiTakeoverView>("JieqiPage")!;
                var ordinaryRoot = window.FindControl<Grid>("ExternalWorkspaceRoot")!;

                Assert.Equal(0, mode.SelectedIndex);
                Assert.False(jieqiPage.IsVisible);
                Assert.True(ordinaryRoot.IsVisible);
                Assert.False(Get<bool>(window, "_jieqiRunning"));
                Assert.False(Get<bool>(window, "_externalRunning"));

                mode.SelectedIndex = 1;
                await Task.Delay(50);
                window.UpdateLayout();
                Assert.True(jieqiPage.IsVisible);
                Assert.False(ordinaryRoot.IsVisible);
                Assert.False(Get<bool>(window, "_externalRunning"),
                    "进入揭棋模式不得改写普通模式的 _externalRunning。");

                mode.SelectedIndex = 0;
                await Task.Delay(50);
                window.UpdateLayout();
                Assert.False(jieqiPage.IsVisible);
                Assert.True(ordinaryRoot.IsVisible);
                Assert.False(Get<bool>(window, "_jieqiRunning"),
                    "回到普通模式不得留下揭棋运行标志。");
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previousPath);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OrdinaryRefreshDoesNotWriteJieqiControlsOrState()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = Open();
            var previousPath = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
            try
            {
                var mode = window.FindControl<SafeComboBox>("ExternalGameModeBox")!;
                mode.SelectedIndex = 1;
                await Task.Delay(50);
                window.UpdateLayout();
                var jieqiPage = window.FindControl<JieqiTakeoverView>("JieqiPage")!;
                jieqiPage.LoadFixture(JieqiTakeoverViewModel.Fixtures.Observing);
                var connection = jieqiPage.FindControl<TextBlock>("ConnectionText")!;
                Assert.Equal("观察中 · 揭棋", connection.Text);

                // The ordinary refresh used to overwrite the badge text and hide the
                // jieqi controls because both modes shared one control row.
                typeof(MainWindow).GetMethod("RefreshExternalControls", Private)!
                    .Invoke(window, null);
                window.UpdateLayout();
                Assert.Equal("观察中 · 揭棋", connection.Text);
                Assert.True(jieqiPage.IsVisible);
                Assert.False(Get<bool>(window, "_externalRunning"));
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previousPath);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SwitchingToJieqiWhileOrdinaryModeIsObservingStopsIt()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = Open();
            var previousPath = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
            try
            {
                // Simulate a live ordinary observation without starting a real window
                // capture: the switch handler cancels and awaits its token/task.
                var cts = new CancellationTokenSource();
                Set(window, "_externalCancellation", cts);
                Set(window, "_externalObserving", true);
                Set(window, "_externalTask", Task.Delay(Timeout.Infinite, cts.Token));

                var mode = window.FindControl<SafeComboBox>("ExternalGameModeBox")!;
                mode.SelectedIndex = 1;
                await Task.Delay(150);
                window.UpdateLayout();

                Assert.True(cts.IsCancellationRequested, "切到揭棋模式必须取消普通会话。");
                Assert.False(Get<bool>(window, "_externalRunning"));
                Assert.True(window.FindControl<JieqiTakeoverView>("JieqiPage")!.IsVisible);
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previousPath);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ClosingTheWindowStopsAndAwaitsTheJieqiTask()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = Open();
            var previousPath = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
            var jieqiCts = new CancellationTokenSource();
            var jieqiTask = Task.Delay(Timeout.Infinite, jieqiCts.Token);
            try
            {
                Set(window, "_jieqiCancellation", jieqiCts);
                Set(window, "_jieqiTask", jieqiTask);
                Set(window, "_jieqiRunning", true);

                window.Close();
                var cleanup = Get<Task>(window, "_cleanupTask");
                await cleanup;

                Assert.True(jieqiCts.IsCancellationRequested, "关窗必须取消揭棋循环。");
                Assert.True(jieqiTask.IsCompleted, "关窗必须 await 揭棋任务，避免孤儿进程。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previousPath);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task JieqiPageCommandsAreRoutedOnlyWhenABoardIsPresent()
    {
        await ExternalSessionTests.Session.Dispatch(async () =>
        {
            var window = Open();
            var previousPath = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
            try
            {
                var mode = window.FindControl<SafeComboBox>("ExternalGameModeBox")!;
                mode.SelectedIndex = 1;
                await Task.Delay(50);
                window.UpdateLayout();
                var page = window.FindControl<JieqiTakeoverView>("JieqiPage")!;

                // No session: there is nothing to stop, and the bridge must not throw.
                page.LoadFixture(JieqiTakeoverState.Idle);
                page.RaiseForTest(JieqiViewCommand.Stop);
                Assert.False(Get<bool>(window, "_jieqiRunning"));
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previousPath);
            }
            return true;
        }, CancellationToken.None);
    }
}
