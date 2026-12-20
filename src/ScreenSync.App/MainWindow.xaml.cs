using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.App.Capture;
using ScreenSync.App.Services;
using ScreenSync.Core;
using Serilog;

namespace ScreenSync.App;

public partial class MainWindow : Window
{
    private enum Page { AmbientLighting, GameIntegration, MusicSync }
    private Page _page;
    private Settings _settings = SettingsStore.Load();
    private WledDevice? _device;
    private LightingSession? _session;
    private CancellationTokenSource? _sessionCancellation;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _runTask;
    private bool _initialized, _connecting, _running, _allowClose, _closing, _restoreFailed;
    private int _pendingReport;
    private bool _ambientLive, _ambientError;
    private bool _selectingRegion;
    private readonly ILogger _log = Log.ForContext<MainWindow>().ForContext("Output", "AmbientLighting");
    private string? _loggedState;
    private long _nextDebugAt;

    public MainWindow()
    {
        InitializeComponent();
        HostBox.Text = _settings.Host;
        BrightnessSlider.Value = _settings.Brightness;
        SmoothingSlider.Value = _settings.SmoothingMs;
        RateSlider.Value = _settings.UpdateHz;
        ReverseStripBox.IsChecked = _settings.ReverseAmbientStrip;
        StrategyBox.ItemsSource = ColorStrategies.Names;
        StrategyBox.SelectedItem = _settings.Strategy;
        WeightSlider.Value = _settings.LuminanceWeight;
        BrightestSlider.Value = _settings.BrightestPercent;
        TrimSlider.Value = _settings.TrimPercent;
        DisplayText.Text = GetDisplaySummary();
        GameIntegrationPage.Configure(_settings.GameIntegration, integration =>
        {
            _settings = _settings with { GameIntegration = integration };
            if (_initialized) SaveSettings();
        });
        GameIntegrationPage.StateChanged += state => { SetIndicator(GameIntegrationLive, state); RefreshSidebar(); };
        MusicSyncPage.Configure(_settings.MusicSyncOutputs, music => { _settings = _settings with { MusicSyncOutputs = music, MusicSync = music[0] }; SaveSettings(); });
        MusicSyncPage.StateChanged += state => { SetIndicator(MusicSyncLive, state); RefreshSidebar(); };
        Loaded += (_, _) => GameIntegrationPage.StartMonitoring();
        _initialized = true;
        Settings_Changed(this, new RoutedEventArgs());
        RefreshRegion(); RefreshControls(); SetPage(Page.AmbientLighting);
        Closing += Window_Closing;
        SourceInitialized += (_, _) =>
        {
            int dark = 1;
            DwmSetWindowAttribute(new System.Windows.Interop.WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        Closed += (_, _) => { GameIntegrationPage.Dispose(); MusicSyncPage.Dispose(); _lifetime.Cancel(); _lifetime.Dispose(); _device?.Dispose(); };
    }

    private void RefreshControls()
    {
        HostBox.IsEnabled = !_closing && !_running && !_connecting && !_restoreFailed;
        ConnectButton.IsEnabled = !_running && !_connecting && !_restoreFailed;
        SelectButton.IsEnabled = !_connecting && !_restoreFailed && !_selectingRegion;
        StartButton.IsEnabled = !_connecting && (_restoreFailed || _running || (_device is not null && _settings.Region.IsValid));
        StartButton.Content = _restoreFailed ? "Retry restoration" : _running ? "■  Stop lighting" : "▶  Start lighting";
        StatusText.Text = _restoreFailed ? "● Restoration pending" : _running ? "● Lighting active" : _device is not null ? "● Ready to drive" : "● Ready to configure";
        string state = _restoreFailed || _ambientError ? "ERROR" : _ambientLive ? "LIVE" : _running ? "WAITING" : "OFF";
        SetIndicator(AmbientLive, state);
        if (_loggedState != state) { _log.Information("Output state changed from {PreviousState} to {State}", _loggedState, state); _loggedState = state; }
        if (_closing) ConnectButton.IsEnabled = SelectButton.IsEnabled = StartButton.IsEnabled = false;
        RefreshSidebar();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        _connecting = true; RefreshControls();
        _device?.Dispose(); _device = null;
        DeviceText.Text = "Connecting…";
        try
        {
            _device = await WledDevice.ConnectAsync(HostBox.Text, _lifetime.Token, "AmbientLighting");
            _ambientError = false;
            DeviceText.Text = $"{_device.Name} · {_device.LedCount:N0} LEDs";
            SidebarDevice.Text = DeviceText.Text;
            Message("Connected. WLED is unchanged until you start lighting.");
            SaveSettings();
        }
        catch (Exception ex) { _log.Error(ex, "WLED connection failed"); _ambientError = true; DeviceText.Text = "Not connected"; SidebarDevice.Text = "WLED · disconnected"; Message($"Connection failed: {ex.Message}", true); }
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
        _selectingRegion = true;
        _session?.SetSelectingRegion(true);
        Hide();
        try
        {
            var selector = new RegionSelector();
            if (selector.ShowDialog() == true)
            {
                _settings = _settings with { Region = selector.SelectedRegion };
                _session?.Update(_settings);
                CapturePreview.Source = null; EmptyPreview.Visibility = Visibility.Visible;
                RefreshRegion(); SaveSettings();
                Message(_running ? "Capture region updated. Lighting continues with the new selection." : "Capture region saved. Start lighting to see its live preview.");
            }
        }
        finally { _selectingRegion = false; _session?.SetSelectingRegion(false); Show(); Activate(); RefreshControls(); }
    }

    private void RefreshRegion()
    {
        var r = _settings.Region;
        RegionText.Text = r.IsValid ? $"{r.Width:N0} × {r.Height:N0} pixels · desktop ({r.X}, {r.Y})" : "No capture region selected";
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _settings = _settings with { Brightness = (int)BrightnessSlider.Value, SmoothingMs = (int)SmoothingSlider.Value, UpdateHz = (int)RateSlider.Value, ReverseAmbientStrip = ReverseStripBox.IsChecked == true,
            Strategy = StrategyBox.SelectedItem as string ?? ColorStrategies.Average, LuminanceWeight = WeightSlider.Value,
            BrightestPercent = (int)BrightestSlider.Value, TrimPercent = (int)TrimSlider.Value };
        BrightnessValue.Text = $"{_settings.Brightness}%";
        SmoothingValue.Text = $"{_settings.SmoothingMs} ms";
        RateValue.Text = $"{_settings.UpdateHz} Hz";
        WeightValue.Text = $"Highlight weighting: {_settings.LuminanceWeight:F1}";
        BrightestValue.Text = $"Average brightest {_settings.BrightestPercent}%";
        TrimValue.Text = $"Trim {_settings.TrimPercent}% from each end";
        WeightOptions.Visibility = _settings.Strategy == ColorStrategies.Weighted ? Visibility.Visible : Visibility.Collapsed;
        BrightestOptions.Visibility = _settings.Strategy == ColorStrategies.Brightest ? Visibility.Visible : Visibility.Collapsed;
        TrimOptions.Visibility = _settings.Strategy == ColorStrategies.Trimmed ? Visibility.Visible : Visibility.Collapsed;
        StrategyDescription.Text = _settings.Strategy switch
        {
            ColorStrategies.Weighted => "Favors brighter pixels. Higher weighting emphasizes highlights; HUDs may dominate.",
            ColorStrategies.Brightest => "Uses only the brightest samples. Strong passing lights, with more potential flicker.",
            ColorStrategies.Dominant => "Uses the most common color group. Preserves scene hues but may miss small lights.",
            ColorStrategies.Trimmed => "Removes the darkest and brightest samples. Calmer output, with weaker highlights.",
            _ => "Averages each screen slice in linear RGB. Balanced response to the whole scene."
        };
        _session?.Update(_settings);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (_restoreFailed) { await RetryRestoreAsync(); return; }
        if (_running) { _log.Information("Output stop requested"); _sessionCancellation?.Cancel(); StartButton.IsEnabled = false; return; }
        if (_device is null || !_settings.Region.IsValid) return;
        SaveSettings();
        _log.Information("Output start requested; update target {UpdateHz}; brightness {Brightness}; smoothing {SmoothingMs}", _settings.UpdateHz, _settings.Brightness, _settings.SmoothingMs);
        _running = true; _ambientError = false; RefreshControls();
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
            _session.SetSelectingRegion(_selectingRegion);
            Message("Lighting active. Your selected screen region controls the ambient strip.");
            await _session.RunAsync(device, Report, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _log.Error(ex, "Ambient lighting session failed"); failure = ex.Message; }
        finally
        {
            _session = null;
            try { await device.RestoreAsync(); }
            catch (Exception ex) { _log.Error(ex, "WLED restoration failed"); _restoreFailed = true; failure = $"WLED restoration failed: {ex.Message}. Restore the connection and click Retry restoration."; }
            _running = false;
            _ambientLive = false; _ambientError = failure is not null;
            Message(failure ?? "Lighting stopped. The previous WLED state has been restored.", failure is not null);
        }
    }

    private async Task RetryRestoreAsync()
    {
        if (_device is null) return;
        StartButton.IsEnabled = false;
        try { await _device.RestoreAsync(); _restoreFailed = false; _ambientError = false; Message("Previous WLED state restored."); }
        catch (Exception ex) { _log.Error(ex, "WLED restoration retry failed"); Message($"Restoration still pending: {ex.Message}", true); }
        RefreshControls();
    }

    private void Report(SessionStats stats)
    {
        if (_log.IsEnabled(Serilog.Events.LogEventLevel.Debug) && Environment.TickCount64 >= _nextDebugAt)
        {
            _nextDebugAt = Environment.TickCount64 + 1000;
            _log.Debug("Capture performance: {FramesPerSecond} Hz; processing {ProcessingMs} ms; CPU {CpuPercent}%", stats.FramesPerSecond, stats.ProcessingMs, stats.CpuPercent);
        }
        // At most one pending dispatcher update; capture must never wait for the GUI.
        if (Interlocked.Exchange(ref _pendingReport, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (_selectingRegion || stats.Region != _settings.Region || !_running) return;
                if (_running) { _ambientLive = true; RefreshControls(); }
                var stripBytes = new byte[stats.Leds.Length * 3];
                for (int i = 0; i < stats.Leds.Length; i++)
                {
                    stripBytes[i * 3] = stats.Leds[i].B;
                    stripBytes[i * 3 + 1] = stats.Leds[i].G;
                    stripBytes[i * 3 + 2] = stats.Leds[i].R;
                }
                var strip = BitmapSource.Create(stats.Leds.Length, 1, 96, 96, PixelFormats.Bgr24, null, stripBytes, stripBytes.Length);
                strip.Freeze(); StripPreview.Source = strip;
                ColorText.Text = $"{stats.Leds.Length:N0} LEDs · individual colors";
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
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        RefreshControls();
        _sessionCancellation?.Cancel();
        var gameIntegrationShutdown = GameIntegrationPage.ShutdownAsync();
        var musicSyncShutdown = MusicSyncPage.ShutdownAsync();
        while (_connecting) await Task.Delay(25);
        if (_runTask is { } task) await task;
        if (_restoreFailed) { await RetryRestoreAsync(); }
        bool gameIntegrationRestored = await gameIntegrationShutdown;
        bool musicSyncRestored = await musicSyncShutdown;
        if (!_restoreFailed && gameIntegrationRestored && musicSyncRestored) { _allowClose = true; Close(); }
        else
        {
            _closing = false;
            GameIntegrationPage.StartMonitoring();
            MusicSyncPage.ResumeControls();
            if (!musicSyncRestored) SetPage(Page.MusicSync);
            RefreshControls();
            Message("The app remains open so you can retry restoring WLED after reconnecting the device.", true);
        }
    }

    private void AmbientNav_Click(object sender, RoutedEventArgs e) => SetPage(Page.AmbientLighting);
    private void GameIntegrationNav_Click(object sender, RoutedEventArgs e) => SetPage(Page.GameIntegration);
    private void MusicSyncNav_Click(object sender, RoutedEventArgs e) => SetPage(Page.MusicSync);
    private void SetPage(Page page)
    {
        _page = page;
        AmbientPage.Visibility = page == Page.AmbientLighting ? Visibility.Visible : Visibility.Collapsed;
        GameIntegrationPage.Visibility = page == Page.GameIntegration ? Visibility.Visible : Visibility.Collapsed;
        MusicSyncPage.Visibility = page == Page.MusicSync ? Visibility.Visible : Visibility.Collapsed;
        AmbientNav.BorderBrush = (Brush)FindResource(page == Page.AmbientLighting ? "Accent" : "Line");
        GameIntegrationNav.BorderBrush = (Brush)FindResource(page == Page.GameIntegration ? "Accent" : "Line");
        MusicSyncNav.BorderBrush = (Brush)FindResource(page == Page.MusicSync ? "Accent" : "Line");
        if (page == Page.MusicSync) MusicSyncPage.ShowPage();
        if (page == Page.GameIntegration) GameIntegrationPage.ShowPage();
        RefreshSidebar();
    }
    private void RefreshSidebar()
    {
        (SidebarTitle.Text, SidebarDevice.Text, SidebarDescription.Text) = _page switch
        {
            Page.GameIntegration => ("Game Integration", GameIntegrationPage.DeviceSummary, "RPM + race flags"),
            Page.MusicSync => ("Music Sync", MusicSyncPage.DeviceSummary, "Windows playback audio"),
            _ => ("Ambient Lighting", _device is null ? "WLED · disconnected" : DeviceText.Text, "Individual LED colors")
        };
    }
    private static void SetIndicator(System.Windows.Controls.TextBlock indicator, string state)
    {
        indicator.Text = state;
        indicator.Foreground = new SolidColorBrush(state == "LIVE" ? Color.FromRgb(199, 246, 123) : state == "ERROR" ? Color.FromRgb(255, 185, 150) : Color.FromRgb(146, 156, 167));
    }

    private void SaveSettings()
    {
        try { SettingsStore.Save(_settings); }
        catch (Exception ex) { _log.Error(ex, "Could not save settings"); Message($"Could not save settings: {ex.Message}", true); }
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
