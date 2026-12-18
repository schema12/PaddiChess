using Avalonia;

namespace PaddiXiangqi;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Standalone UI preview. This branch must run before any engine or session
        // is created: the point is to render a page from fixed data so layout can
        // be iterated on without a full app or a target window.
        if (args.Length >= 2 && args[0] == "--ui-preview")
        {
            UiPreview.Run(args);
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    // Delegates to App.BuildAvaloniaApp so previewers find the entry point on App.
    public static AppBuilder BuildAvaloniaApp() => App.BuildAvaloniaApp();
}
