using Avalonia;
using Avalonia.Headless;

namespace PaddiXiangqi.Tests;

/// <summary>Headless Avalonia application used by jieqi UI tests (real Skia drawing).</summary>
public static class JieqiTestApplication
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
}

[CollectionDefinition("Desktop integration", DisableParallelization = true)]
public class DesktopIntegrationCollection { }

[CollectionDefinition("Local recognition", DisableParallelization = true)]
public class LocalRecognitionCollection { }

internal static class JieqiUiSession
{
    public static readonly AwaitedUiSession Session = new(typeof(JieqiTestApplication));
}
