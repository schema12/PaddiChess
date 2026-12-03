using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace PaddiXiangqi;

public partial class App : Application
{
    private Views.AboutWindow? _aboutWindow;

    /// <summary>
    /// Avalonia app builder. Kept on <see cref="App"/> (the type previewers and
    /// designers look for) so the XAML previewer can locate the entry point.
    /// <see cref="Program"/> delegates here; runtime behaviour is unchanged.
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Views.MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async void OnAboutClick(object? sender, EventArgs e)
    {
        if (_aboutWindow is { } existing) { existing.Activate(); return; }
        var about = _aboutWindow = new Views.AboutWindow();
        about.Closed += (_, _) => _aboutWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } owner })
            await about.ShowDialog(owner);
        else about.Show();
    }
}
