using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using PaddiXiangqi.Sessions;
using PaddiXiangqi.Views;

namespace PaddiXiangqi.Tests;

/// <summary>
/// Main-window integration for the jieqi-only shell: the page owns the whole
/// workspace, permission actions exist when the platform supports takeover, and
/// closing the window stops and awaits the jieqi loop.
/// </summary>
[Collection("Desktop integration")]
public class MainWindowJieqiModeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T Get<T>(object target, string name) =>
        (T)target.GetType().GetField(name, Private)!.GetValue(target)!;

    private static void Set(object target, string name, object? value) =>
        target.GetType().GetField(name, Private)!.SetValue(target, value);

    private static (MainWindow Window, string? PreviousPath, string Folder) Open(int width = 1360, int height = 880)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"paddi-jieqi-mode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var previous = Environment.GetEnvironmentVariable("PADDI_SETTINGS_PATH");
        Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", Path.Combine(folder, "settings.json"));
        var window = new MainWindow { Width = width, Height = height };
        window.Show();
        window.UpdateLayout();
        return (window, previous, folder);
    }

    [Fact]
    public async Task MainWindowHostsOnlyTheJieqiTakeoverPage()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, previous, folder) = Open();
            try
            {
                var page = window.FindControl<JieqiTakeoverView>("JieqiPage");
                Assert.NotNull(page);
                Assert.True(page!.IsVisible);
                Assert.Null(window.FindControl<SafeComboBox>("ExternalGameModeBox"));
                Assert.Null(window.FindControl<Grid>("ExternalWorkspaceRoot"));
                Assert.False(Get<bool>(window, "_jieqiRunning"));
                await Task.CompletedTask;
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previous);
                try { Directory.Delete(folder, true); } catch { }
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindowKeepsItsDeclaredCompactMinimumWidth()
    {
        // The placement helper used to overwrite MinWidth with 900, so the responsive
        // page could never reach its narrow layout. The window's own XAML value is the
        // single source of truth; this pins it and catches a reintroduced override.
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, previous, folder) = Open();
            try
            {
                Assert.Equal(580, window.MinWidth);
                Assert.Equal(640, window.MinHeight);
                await Task.CompletedTask;
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previous);
                try { Directory.Delete(folder, true); } catch { }
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ClosingTheWindowStopsAndAwaitsTheJieqiTask()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, previous, folder) = Open();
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
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previous);
                try { Directory.Delete(folder, true); } catch { }
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task JieqiPageCommandsAreRoutedOnlyWhenABoardIsPresent()
    {
        await JieqiUiSession.Session.Dispatch(async () =>
        {
            var (window, previous, folder) = Open();
            try
            {
                var page = window.FindControl<JieqiTakeoverView>("JieqiPage")!;
                page.LoadFixture(JieqiTakeoverState.Idle);
                page.RaiseForTest(JieqiViewCommand.Stop);
                Assert.False(Get<bool>(window, "_jieqiRunning"));
                await Task.CompletedTask;
            }
            finally
            {
                window.Close();
                await Get<Task>(window, "_cleanupTask");
                Environment.SetEnvironmentVariable("PADDI_SETTINGS_PATH", previous);
                try { Directory.Delete(folder, true); } catch { }
            }
            return true;
        }, CancellationToken.None);
    }
}
