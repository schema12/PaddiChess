using Avalonia.Controls;

namespace PaddiXiangqi.Views;

public partial class MainWindow
{
    private Task? _cleanupTask;

    private bool _shutdownReady;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownReady) return;
        e.Cancel = true;
        if (_cleanupTask != null) return;
        BeginCleanup();
        try { await _cleanupTask!; }
        catch (Exception ex)
        {
            // The engine/capture cleanup uses finally blocks. Do not let an async
            // Closing handler crash the process after those resources are released.
            System.Diagnostics.Debug.WriteLine($"Shutdown cleanup: {ex.GetType().Name}");
        }
        finally { _shutdownReady = true; Close(); }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        // Fallback for a lifetime that closes a window without a cancellable event.
        if (_cleanupTask == null) BeginCleanup();
    }

    private void BeginCleanup()
    {
        _closing = true;
        _externalPermissionLifetime.Cancel();
        // The jieqi loop has its own cancellation; cancel it too, otherwise closing the
        // window leaves an AB-JChess process orphaned.
        StopJieqi();
        SaveSettings();
        _cleanupTask = CleanupAsync();
    }

    private async Task CleanupAsync()
    {
        try { await CleanupJieqiAsync(); } catch { }
        try
        {
            if (_externalDesktop != null) await _externalDesktop.CloseCaptureAsync();
        }
        catch { }
    }
}
