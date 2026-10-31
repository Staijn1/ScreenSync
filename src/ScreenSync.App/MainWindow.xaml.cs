using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.App.Capture;
using ScreenSync.App.Services;
using ScreenSync.Core;

namespace ScreenSync.App;

public partial class MainWindow : Window
{
    private Settings _settings = SettingsStore.Load();
    private WledDevice? _device;
    private LightingSession? _session;
    private CancellationTokenSource? _sessionCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _runTask;
    private bool _initialized, _connecting, _running, _allowClose, _closing, _restoreFailed;
    private int _pendingReport;

    public MainWindow()
    {
        InitializeComponent();
        HostBox.Text = _settings.Host;
        BrightnessSlider.Value = _settings.Brightness;
        SmoothingSlider.Value = _settings.SmoothingMs;
        RateSlider.Value = _settings.UpdateHz;
        DisplayText.Text = GetDisplaySummary();
        _initialized = true;
        Settings_Changed(this, new RoutedEventArgs());
        RefreshRegion(); RefreshControls();
        Closing += Window_Closing;
        SourceInitialized += (_, _) =>
        {
            int dark = 1;
            DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); _device?.Dispose(); };
    }

    private void RefreshControls()
    {
        HostBox.IsEnabled = !_running && !_connecting && !_restoreFailed;
        ConnectButton.IsEnabled = !_running && !_connecting && !_restoreFailed;
        SelectButton.IsEnabled = !_running && !_connecting && !_restoreFailed;
        StartButton.IsEnabled = !_connecting && (_restoreFailed || _running || (_device is not null && _settings.Region.IsValid));
        StartButton.Content = _restoreFailed ? "Retry restoration" : _running ? "■  Stop lighting" : "▶  Start lighting";
        StatusText.Text = _restoreFailed ? "● Restoration pending" : _running ? "● Lighting active" : _device is not null ? "● Ready to drive" : "● Ready to configure";
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        _connecting = true; RefreshControls();
        _device?.Dispose(); _device = null;
        DeviceText.Text = "Connecting…";
        try
        {
            _device = await WledDevice.ConnectAsync(HostBox.Text, _lifetime.Token);
            DeviceText.Text = $"{_device.Name} · {_device.LedCount:N0} LEDs";
            SidebarDevice.Text = DeviceText.Text;
            Message("Connected. WLED is unchanged until you start lighting.");
            SaveSettings();
        }
        catch (Exception ex) { DeviceText.Text = "Not connected"; SidebarDevice.Text = "WLED · disconnected"; Message($"Connection failed: {ex.Message}", true); }
        finally { _connecting = false; RefreshControls(); }
    }

    private void HostBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_initialized || _running) return;
        _device?.Dispose(); _device = null;
        _settings = _settings with { Host = HostBox.Text.Trim() };
        DeviceText.Text = "Address changed. Connect to verify the device.";
        SidebarDevice.Text = "WLED · disconnected";
        RefreshControls();
    }

    private void SelectRegion_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        try
        {
            var selector = new RegionSelector();
            if (selector.ShowDialog() == true)
            {
                _settings = _settings with { Region = selector.SelectedRegion };
                CapturePreview.Source = null; EmptyPreview.Visibility = Visibility.Visible;
                RefreshRegion(); SaveSettings();
                Message("Capture region saved. Start lighting to see its live preview.");
            }
        }
        finally { Show(); Activate(); RefreshControls(); }
    }

    private void RefreshRegion()
    {
        var r = _settings.Region;
        RegionText.Text = r.IsValid ? $"{r.Width:N0} × {r.Height:N0} pixels · desktop ({r.X}, {r.Y})" : "No capture region selected";
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings = _settings with { Brightness = (int)BrightnessSlider.Value, SmoothingMs = (int)SmoothingSlider.Value, UpdateHz = (int)RateSlider.Value };
        BrightnessValue.Text = $"{_settings.Brightness}%";
        SmoothingValue.Text = $"{_settings.SmoothingMs} ms";
        RateValue.Text = $"{_settings.UpdateHz} Hz";
        _session?.Update(_settings);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_restoreFailed) { await RetryRestoreAsync(); return; }
        if (_running) { _sessionCancellation?.Cancel(); StartButton.IsEnabled = false; return; }
        if (_device is null || !_settings.Region.IsValid) return;
        SaveSettings();
        _running = true; RefreshControls();
        _sessionCancellation = new();
        _runTask = RunSessionAsync(_device, _sessionCancellation.Token);
        await _runTask;
        _runTask = null;
        _sessionCancellation.Dispose(); _sessionCancellation = null;
        RefreshControls();
    }

    private async Task RunSessionAsync(WledDevice device, CancellationToken token)
    {
        string? failure = null;
        try
        {
            Message("Starting desktop capture and saving WLED state…");
            await device.BeginAsync(token);
            _session = new(_settings);
            Message("Lighting active. Your selected screen region controls the ceiling strip.");
            await _session.RunAsync(device, new LinearAverageStrategy(), new UniformMapping(), Report, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex.Message; }
        finally
        {
            _session = null;
            try { await device.RestoreAsync(); }
            catch (Exception ex) { _restoreFailed = true; failure = $"WLED restoration failed: {ex.Message}. Restore the connection and click Retry restoration."; }
            _running = false;
            Message(failure ?? "Lighting stopped. The previous WLED state has been restored.", failure is not null);
        }
    }

    private async Task RetryRestoreAsync()
    {
        if (_device is null) return;
        StartButton.IsEnabled = false;
        try { await _device.RestoreAsync(); _restoreFailed = false; Message("Previous WLED state restored."); }
        catch (Exception ex) { Message($"Restoration still pending: {ex.Message}", true); }
        RefreshControls();
    }

    private void Report(SessionStats stats)
    {
        // At most one pending dispatcher update; capture must never wait for the GUI.
        if (Interlocked.Exchange(ref _pendingReport, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var c = stats.Color;
                ColorSwatch.Background = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
                ColorText.Text = $"RGB {c.R} / {c.G} / {c.B}";
                FpsText.Text = $"{stats.FramesPerSecond:F0} Hz";
                TimingText.Text = $"Processing: {stats.ProcessingMs:F1} ms";
                CpuText.Text = $"App CPU: {stats.CpuPercent:F1}%";
                var bytes = new byte[stats.Preview.Length * 3];
                for (int i = 0; i < stats.Preview.Length; i++) { bytes[i * 3] = stats.Preview[i].B; bytes[i * 3 + 1] = stats.Preview[i].G; bytes[i * 3 + 2] = stats.Preview[i].R; }
                var image = BitmapSource.Create(stats.Width, stats.Height, 96, 96, PixelFormats.Bgr24, null, bytes, stats.Width * 3);
                image.Freeze(); CapturePreview.Source = image; EmptyPreview.Visibility = Visibility.Collapsed;
            }
            finally { Volatile.Write(ref _pendingReport, 0); }
        });
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        SaveSettings();
        if (_runTask is null && !_restoreFailed) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _sessionCancellation?.Cancel();
        if (_runTask is { } task) await task;
        if (_restoreFailed) { await RetryRestoreAsync(); }
        if (!_restoreFailed) { _allowClose = true; Close(); }
        else { _closing = false; Message("The app remains open so you can retry restoring WLED after reconnecting the device.", true); }
    }

    private void SaveSettings()
    {
        try { SettingsStore.Save(_settings); }
        catch (Exception ex) { Message($"Could not save settings: {ex.Message}", true); }
    }
    private void Message(string text, bool error = false)
    {
        MessageText.Text = text;
        MessageText.Foreground = new SolidColorBrush(error ? Color.FromRgb(255, 185, 150) : Color.FromRgb(182, 194, 174));
    }

    private static string GetDisplaySummary()
    {
        int count = 0;
        MonitorEnum callback = (_, _, _, _) => { count++; return true; };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        return $"{count} active display{(count == 1 ? "" : "s")} · rectangles may cross display boundaries";
    }
    private delegate bool MonitorEnum(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnum callback, IntPtr data);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
