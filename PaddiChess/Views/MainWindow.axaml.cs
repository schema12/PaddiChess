using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using PaddiXiangqi.External;
using PaddiXiangqi.Services;

namespace PaddiXiangqi.Views;

public partial class MainWindow : Window
{
    private readonly AppPreferences _preferences = AppPreferences.Load();
    private IExternalDesktop? _externalDesktop;
    private ExternalPermissions _externalPermissions = new(false, false);
    private Task<bool>? _externalPermissionCheck;
    private bool _externalPermissionRequestActive;
    private readonly CancellationTokenSource _externalPermissionLifetime = new();
    private bool _ready;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        Closing += OnClosing;
        Closed += OnClosed;
        _ready = true;
        InitializeJieqiBridge();
        RefreshJieqiPermissions();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // Fit the window to the monitor actually hosting it. Screen.WorkingArea is in
        // physical pixels while Window bounds are DIPs; WindowPlacementHelper converts.
        // A restored position outside the current monitor is corrected back into view.
        var saved = _preferences.MainWindowWidth > 0 && _preferences.MainWindowHeight > 0;
        WindowPlacementHelper.Apply(this, 1360, 880, 900, 620,
            saved, _preferences.MainWindowWidth, _preferences.MainWindowHeight,
            new PixelPoint(_preferences.MainWindowX, _preferences.MainWindowY));
        if (_preferences.MainWindowMaximized) WindowState = WindowState.Maximized;
        _ = EnsureExternalPermissionsAsync();
    }

    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Source is TextBox) return;
        if (e.Key == Avalonia.Input.Key.Escape)
            _externalDesktop?.EscapePressed();
    }

    private void SaveSettings()
    {
        if (!_ready) return;
        _preferences.MainWindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _preferences.MainWindowWidth = Width;
            _preferences.MainWindowHeight = Height;
            _preferences.MainWindowX = Position.X;
            _preferences.MainWindowY = Position.Y;
        }
        _preferences.Save();
    }

    private void RefreshJieqiPermissions()
    {
        if (ExternalDesktop.Supported)
        {
            PermissionGate.IsVisible = !_externalPermissions.Ready;
            PermissionScreenText.Text = _externalPermissions.ScreenCapture ? "已授权" : "未授权";
            PermissionInputText.Text = _externalPermissions.Accessibility ? "已授权" : "未授权";
            ScreenPermissionButton.IsEnabled = !_externalPermissionRequestActive;
            AccessibilityPermissionButton.IsEnabled = !_externalPermissionRequestActive;
            PermissionRetryButton.IsEnabled = !_externalPermissionRequestActive;
        }
        else
        {
            PermissionGate.IsVisible = true;
            PermissionScreenText.Text = "不支持";
            PermissionInputText.Text = "不支持";
            PermissionMessage.Text = "此系统暂不支持外部窗口接管。";
            ScreenPermissionButton.IsEnabled = false;
            AccessibilityPermissionButton.IsEnabled = false;
            PermissionRetryButton.IsEnabled = false;
        }
    }

    private Task<bool> EnsureExternalPermissionsAsync()
    {
        if (_externalPermissionCheck is { IsCompleted: false })
            return _externalPermissionCheck;
        return _externalPermissionCheck = CheckExternalPermissionsCoreAsync();
    }

    private async Task<bool> CheckExternalPermissionsCoreAsync()
    {
        if (_closing) return false;
        if (!ExternalDesktop.Supported)
        {
            _externalPermissions = new(false, false);
            RefreshJieqiPermissions();
            return false;
        }
        try
        {
            _externalDesktop ??= ExternalDesktop.Create();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                _externalPermissionLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var wasReady = _externalPermissions.Ready;
            _externalPermissions = await _externalDesktop.GetPermissionsAsync(timeout.Token);
            if (_closing) return false;
            // A capture process that was alive before a new grant may retain stale
            // permission state.
            if (!wasReady && _externalPermissions.Ready)
                await _externalDesktop.CloseCaptureAsync();
            PermissionGate.IsVisible = !_externalPermissions.Ready;
            PermissionScreenText.Text = _externalPermissions.ScreenCapture ? "已授权" : "未授权";
            PermissionInputText.Text = _externalPermissions.Accessibility ? "已授权" : "未授权";
            PermissionMessage.Text = _externalPermissions.Ready
                ? "权限就绪，可以连接揭棋。"
                : "请完成缺少的系统权限；返回此窗口会自动重新检测。";
            return _externalPermissions.Ready;
        }
        catch (Exception ex)
        {
            if (!_closing)
            {
                _externalPermissions = new(false, false);
                PermissionMessage.Text = "权限检测未完成：" + ex.Message;
            }
            return false;
        }
        finally
        {
            if (!_closing)
            {
                ScreenPermissionButton.IsEnabled = ExternalDesktop.Supported;
                AccessibilityPermissionButton.IsEnabled = ExternalDesktop.Supported;
                PermissionRetryButton.IsEnabled = ExternalDesktop.Supported;
            }
        }
    }

    private async void CheckPermissions_Click(object? sender, RoutedEventArgs e)
        => await EnsureExternalPermissionsAsync();

    private async void GrantPermission_Click(object? sender, RoutedEventArgs e)
    {
        if (_externalPermissionRequestActive || sender is not Button button) return;
        _externalPermissionRequestActive = true;
        PermissionMessage.Text = "请在系统设置中开启 Paddi象棋 的对应权限，完成后返回。";
        try
        {
            _externalDesktop ??= ExternalDesktop.Create();
            await _externalDesktop.RequestPermissionAsync(
                button.Tag?.ToString() == "screen"
                    ? ExternalPermission.ScreenCapture
                    : ExternalPermission.Accessibility,
                _externalPermissionLifetime.Token);
        }
        catch (Exception ex)
        {
            if (!_closing) PermissionMessage.Text = ex.Message;
        }
        finally
        {
            _externalPermissionRequestActive = false;
            if (!_closing) await EnsureExternalPermissionsAsync();
        }
    }
}
