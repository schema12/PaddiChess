using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace PaddiXiangqi;

/// <summary>
/// Standalone UI preview entry point. It renders a page from fixed fixtures so a
/// layout change can be checked in seconds, without constructing MainWindow, an
/// engine, a capture device, a permission prompt or a session.
///
/// Usage:
///   Paddi象棋 --ui-preview jieqi [--state observing] [--size 1360x880] [--shot out.png]
///   Paddi象棋 --ui-preview jieqi-setup [--size 1160x880] [--shot out.png]
///
/// Without --shot the preview opens as an interactive window. With --shot the page
/// is laid out, captured to a PNG and the process exits; both paths avoid the real
/// application startup. Headless (display-less) screenshots live in the test
/// project, which references Avalonia.Headless.
/// </summary>
internal static class UiPreview
{
    public static void Run(string[] args)
    {
        var page = args[1];
        var state = Option(args, "--state") ?? "connected";
        var (width, height) = ParseSize(Option(args, "--size"));
        var shot = Option(args, "--shot");

        // The startup values must be set BEFORE the desktop lifetime starts: that call
        // blocks on the UI loop, so anything assigned after it never runs.
        PreviewHost.Page = page;
        PreviewHost.State = state;
        PreviewHost.Shot = shot;
        PreviewHost.Size = new Size(width, height);

        AppBuilder.Configure<PreviewApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .StartWithClassicDesktopLifetime([]);
    }

    private static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    private static (int Width, int Height) ParseSize(string? text)
    {
        if (text is null) return (1360, 880);
        var parts = text.Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) &&
            w is >= 800 and <= 4000 && h is >= 600 and <= 4000)
            return (w, h);
        throw new ArgumentException($"无效尺寸 '{text}'，示例：1360x880");
    }
}

/// <summary>
/// Startup values for the preview path, consumed by <see cref="PreviewApp"/>.
/// Static because the desktop lifetime is created inside Avalonia's builder.
/// </summary>
internal static class PreviewHost
{
    public static string Page { get; set; } = "jieqi";
    public static string State { get; set; } = "connected";
    public static string? Shot { get; set; }
    public static Size Size { get; set; } = new(1360, 880);
}

/// <summary>
/// Preview application. It derives from the real <see cref="App"/> so the shared
/// Fluent theme and AppStyles load through the normal compiled XAML path, but it
/// overrides startup to create only the preview window: MainWindow, the recognition
/// host, engines and sessions are never constructed.
/// </summary>
internal sealed class PreviewApp : App
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = Build(PreviewHost.Page, PreviewHost.State, PreviewHost.Size);
            desktop.MainWindow = window;
            if (PreviewHost.Shot is { } shot)
            {
                // Capture after the first real layout pass. A posted job can be lost if
                // the dispatcher idles before the window is measured, so drive it from
                // the layout-completed callback and keep a timeout as a backstop.
                window.LayoutUpdated += OnFirstLayout;

                void OnFirstLayout(object? sender, EventArgs e)
                {
                    window.LayoutUpdated -= OnFirstLayout;
                    Dispatcher.UIThread.Post(() => CaptureAndExit(window, shot), DispatcherPriority.Background);
                }

                var watchdog = new System.Threading.Timer(_ =>
                    Dispatcher.UIThread.Post(() => CaptureAndExit(window, shot)), null,
                    TimeSpan.FromSeconds(20), System.Threading.Timeout.InfiniteTimeSpan);
                window.Closed += (_, _) => watchdog.Dispose();
            }
        }
        // Deliberately does not call base: base assigns Views.MainWindow.
    }

    private static Window Build(string page, string state, Size size) => page switch
    {
        "jieqi" => CreateJieqi(size, state),
        "jieqi-setup" => CreateSetup(size),
        _ => throw new ArgumentException($"未知预览页面 '{page}'。可用：jieqi、jieqi-setup。")
    };

    private static Window CreateJieqi(Size size, string state)
    {
        var window = new Views.JieqiPreviewWindow { Width = size.Width, Height = size.Height };
        window.ShowState(state);
        return window;
    }

    private static Window CreateSetup(Size size) =>
        Views.JieqiSetupPreview.Create((int)size.Width, (int)size.Height);

    private static void CaptureAndExit(Window window, string path)
    {
        try
        {
            window.UpdateLayout();
            var size = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width)),
                Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height)));
            using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
            bitmap.Render(window);
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            bitmap.Save(path);
            Console.WriteLine($"saved {path} ({size.Width}x{size.Height}, {PreviewHost.Page}, {PreviewHost.State})");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("预览截图失败：" + ex.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            if (Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown();
        }
    }
}
