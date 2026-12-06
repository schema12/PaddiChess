using Avalonia.Controls;
using Avalonia.Interactivity;
using PaddiXiangqi.Sessions;

namespace PaddiXiangqi.Views;

/// <summary>
/// Standalone preview host for the jieqi takeover page. It deliberately creates no
/// MainWindow, engine, capture device, permission check or session: the page is fed
/// fixed projections so layout and state text can be iterated on in seconds.
/// </summary>
public partial class JieqiPreviewWindow : Window
{
    public JieqiPreviewWindow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateSizeText();
        ShowState("connected");
        UpdateSizeText();
    }

    /// <summary>Renders one of the named fixture states.</summary>
    public void ShowState(string state)
    {
        Page.LoadFixture(state switch
        {
            "observing" => JieqiTakeoverViewModel.Fixtures.Observing,
            "thinking" => JieqiTakeoverViewModel.Fixtures.Thinking,
            "pending" => JieqiTakeoverViewModel.Fixtures.InputPending,
            "paused" => JieqiTakeoverViewModel.Fixtures.PausedVerification,
            "black" => JieqiTakeoverViewModel.Fixtures.ControllerBlack,
            _ => JieqiTakeoverViewModel.Fixtures.Connected
        });
    }

    private void State_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) ShowState(tag);
    }

    private void UpdateSizeText() =>
        SizeText.Text = $"{ClientSize.Width:F0} × {ClientSize.Height:F0}";
}
