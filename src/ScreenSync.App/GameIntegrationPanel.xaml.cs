using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.App.Services;
using ScreenSync.Core;

namespace ScreenSync.App;

public partial class GameIntegrationPanel : UserControl
{
    private GameIntegrationSettings _settings = new();
    private GameIntegrationController? _controller;
    private Action<GameIntegrationSettings>? _save;
    private bool _ready;
    private TelemetryFrame? _frame;
    private string _profileKey = "", _state = "OFF";
    private GameIntegrationReport? _report;
    private CancellationTokenSource? _discovery;
    private bool _searched, _selectingGameDevice;
    private bool TargetLocked => _controller?.Busy == true ||
        _report is { Enabled: true } or { Testing: true } or { RestorePending: true } or { State: "LIVE" };
    public event Action<string>? StateChanged;
    public string DeviceSummary => _report?.Device ?? "WLED · disconnected";
    public GameIntegrationPanel()
    {
        InitializeComponent();
        PreviewFlagBox.ItemsSource = Enum.GetValues<RaceFlag>(); PreviewFlagBox.SelectedIndex = 0;
    }
    public void Configure(GameIntegrationSettings settings, Action<GameIntegrationSettings> save)
    {
        _settings = settings; _save = save;
        GameIntegrationHostBox.Text = settings.Host; GameBox.SelectedIndex = (int)settings.Game; AutoStartBox.IsChecked = settings.AutoStart;
        RpmBrightnessSlider.Value = settings.RpmBrightness; FlagBrightnessSlider.Value = settings.FlagBrightness;
        SplitSlider.Value = settings.RpmPercent; CenterOutBox.IsChecked = settings.CenterOut; SwapBox.IsChecked = settings.SwapSides;
        ReverseBox.IsChecked = settings.Reverse; FlashBox.IsChecked = settings.FlashShift;
        _controller = new(settings, Report); _ready = true;
        Settings_Changed(this, new RoutedEventArgs());
        ProfileControls.IsEnabled = false;
    }
    public void StartMonitoring() => _controller?.StartMonitoring();
    public async Task<bool> ShutdownAsync()
    {
        _discovery?.Cancel();
        return _controller is null || await _controller.ShutdownAsync();
    }

    public void Dispose()
    {
        _discovery?.Cancel();
        _controller?.Dispose();
    }

    internal async void ShowPage()
    {
        if (!_searched) await FindGameDevicesAsync();
    }

    private async void FindGameDevices_Click(object sender, RoutedEventArgs e) => await FindGameDevicesAsync();

    private async Task FindGameDevicesAsync()
    {
        if (!_ready || _discovery is not null) return;
        using var discovery = new CancellationTokenSource();
        _discovery = discovery;
        _searched = true;
        RefreshDevicePicker();
        GameDiscoveryText.Text = "Looking for WLED devices…";
        try
        {
            var targets = await WledDiscovery.FindAsync(discovery.Token);
            discovery.Token.ThrowIfCancellationRequested();
            _selectingGameDevice = true;
            GameDeviceBox.ItemsSource = targets;
            GameDeviceBox.SelectedItem = targets.FirstOrDefault(target => target.Matches(_settings.Host));
            GameDiscoveryText.Text = targets.Length == 0 ? "No WLED devices responded. Enter an address or search again."
                : targets.Length == 1 ? "Found 1 WLED device." : $"Found {targets.Length} WLED devices.";
        }
        catch (OperationCanceledException) when (discovery.IsCancellationRequested)
        {
            _searched = false;
            GameDiscoveryText.Text = "";
        }
        catch (Exception ex)
        {
            Serilog.Log.ForContext<GameIntegrationPanel>().Warning(ex, "WLED discovery failed");
            GameDiscoveryText.Text = "Could not discover WLED devices. Enter an address or try again.";
        }
        finally
        {
            _selectingGameDevice = false;
            _discovery = null;
            RefreshDevicePicker();
        }
    }

    private void GameDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _selectingGameDevice || TargetLocked || GameDeviceBox.SelectedItem is not WledTarget target) return;
        GameIntegrationHostBox.Text = target.Address;
    }

    private void RefreshDevicePicker()
    {
        GameDeviceBox.IsEnabled = !TargetLocked && _discovery is null && GameDeviceBox.HasItems;
        FindGameDevicesButton.IsEnabled = _discovery is null;
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings = _settings with
        {
            Game = (RacingGame)Math.Max(0, GameBox.SelectedIndex), AutoStart = AutoStartBox.IsChecked == true,
            RpmBrightness = (int)RpmBrightnessSlider.Value, FlagBrightness = (int)FlagBrightnessSlider.Value,
            RpmPercent = (int)SplitSlider.Value, CenterOut = CenterOutBox.IsChecked == true, SwapSides = SwapBox.IsChecked == true,
            Reverse = ReverseBox.IsChecked == true, FlashShift = FlashBox.IsChecked == true
        };
        RpmBrightnessText.Text = $"RPM brightness · {_settings.RpmBrightness}%";
        FlagBrightnessText.Text = $"Flag brightness · {_settings.FlagBrightness}%";
        SplitText.Text = $"RPM share · {_settings.RpmPercent}%";
        LayoutText.Text = $"{_settings.RpmPercent}% RPM / {100 - _settings.RpmPercent}% flags · {(_settings.SwapSides ? "Flags first" : "RPM first")}{(_settings.Reverse ? " · reversed" : "")}";
        _controller?.Update(_settings); _save?.Invoke(_settings); DrawPreview();
    }
    private void GameIntegrationHost_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _settings = _settings with { Host = GameIntegrationHostBox.Text.Trim() };
        _controller?.Update(_settings); _controller?.AddressChanged(); _save?.Invoke(_settings);
        _selectingGameDevice = true;
        GameDeviceBox.SelectedItem = (GameDeviceBox.ItemsSource as WledTarget[])?.FirstOrDefault(target => target.Matches(_settings.Host));
        _selectingGameDevice = false;
    }
    private async void Connect_Click(object sender, RoutedEventArgs e) { if (_controller is not null) await _controller.ConnectAsync(); }
    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null) return;
        if (_report?.RestorePending == true) await _controller.RetryRestoreAsync();
        else if (_report?.Enabled == true || _report?.Testing == true || _state == "LIVE") _controller.Stop();
        else _controller.Start();
    }
    private void Test_Click(object sender, RoutedEventArgs e) => _controller?.Test();
    private void StopTest_Click(object sender, RoutedEventArgs e)
    {
        if (_controller?.Snapshot().Testing == true) _controller.Stop();
    }
    private void Preview_Changed(object sender, RoutedEventArgs e) { if (_ready) DrawPreview(); }
    private void DrawPreview()
    {
        Rgb[] leds;
        if (_state == "LIVE" && _report is not null) leds = _report.Preview;
        else
        {
            leds = new Rgb[120];
            var frame = new TelemetryFrame(RacingGame.AssettoCorsa, "Preview", (int)(PreviewRpm.Value * 100), 10000, 3, true,
                PreviewFlagBox.SelectedItem is RaceFlag flag ? flag : RaceFlag.None);
            TelemetryRenderer.Render(frame, _settings, leds, 0);
        }
        var bytes = new byte[leds.Length * 3];
        for (int i = 0; i < leds.Length; i++) { bytes[i * 3] = leds[i].R; bytes[i * 3 + 1] = leds[i].G; bytes[i * 3 + 2] = leds[i].B; }
        var bitmap = BitmapSource.Create(leds.Length, 1, 96, 96, PixelFormats.Rgb24, null, bytes, leds.Length * 3);
        bitmap.Freeze(); StripPreview.Source = bitmap;
        PreviewCaption.Text = _state == "LIVE" ? "Live LED output · includes brightness limits" : "Visual preview only. Test LEDs takes temporary control of Game Integration.";
    }
    private void Report(GameIntegrationReport report)
    {
        _report = report; _state = report.State;
        StateChanged?.Invoke(report.State); GameIntegrationState.Text = report.Testing ? $"TEST · {report.State}" : report.State;
        GameIntegrationMessage.Text = report.Message; GameIntegrationMessage.Foreground = new SolidColorBrush(report.State == "ERROR" ? Color.FromRgb(255, 185, 150) : Color.FromRgb(182, 194, 174));
        GameIntegrationDeviceText.Text = report.Device;
        bool locked = report.Enabled || report.Testing || report.Busy || report.RestorePending || report.State == "LIVE";
        GameIntegrationHostBox.IsEnabled = GameIntegrationConnectButton.IsEnabled = !locked;
        RefreshDevicePicker();
        GameBox.IsEnabled = !report.Testing && !report.RestorePending;
        TestButton.IsEnabled = !locked && !string.IsNullOrWhiteSpace(_settings.Host);
        StopTestButton.IsEnabled = report.Testing;
        GameIntegrationStartButton.IsEnabled = !report.Busy && !string.IsNullOrWhiteSpace(_settings.Host);
        GameIntegrationStartButton.Content = report.RestorePending ? "Retry restoration" : report.Enabled || report.Testing || report.State == "LIVE" ? "Stop Game Integration" : "Start Game Integration";
        if (report.Frame is { } frame)
        {
            _frame = frame;
            string gameName = frame.Game switch
            {
                RacingGame.AssettoCorsa => "Assetto Corsa",
                RacingGame.Competizione => "Competizione",
                RacingGame.AssettoCorsaEvo => "Assetto Corsa EVO",
                _ => frame.Game.ToString()
            };
            CarText.Text = $"{gameName} · {frame.Car}";
            var flag = TelemetryRenderer.Flag(frame);
            TelemetryText.Text = $"{frame.Rpm:N0} / {frame.MaxRpm:N0} RPM · Gear {(frame.Gear == -1 ? "R" : frame.Gear == 0 ? "N" : frame.Gear)} · {flag}{(frame.YellowSectors != 0 ? $" · Sector yellow {frame.YellowSectors:B3}" : "")}";
            string key = GameIntegrationSettings.ProfileKey(frame.Game, frame.Car);
            if (key != _profileKey) { _profileKey = key; LoadProfile(frame); }
            var profile = _settings.Profile(frame);
            bool overridden = profile.ShiftRpm > 0 || profile.GearShiftRpm.ContainsKey(frame.Gear);
            ProfileText.Text = $"{frame.Car} · {(overridden ? "Override" : "Estimated")} cue: {TelemetryRenderer.ShiftRpm(frame, profile):N0} RPM · Top gear {profile.TopGear}";
            ProfileControls.IsEnabled = true;
        }
        else { CarText.Text = "Waiting for game telemetry"; TelemetryText.Text = "RPM —   ·   Gear —   ·   Flag —"; ProfileControls.IsEnabled = false; }
        DrawPreview();
    }
    private void LoadProfile(TelemetryFrame frame)
    {
        var p = _settings.Profile(frame);
        FillStartBox.Text = p.FillStartPercent.ToString(CultureInfo.InvariantCulture);
        ShiftPercentBox.Text = p.ShiftPercent.ToString(CultureInfo.InvariantCulture);
        ShiftRpmBox.Text = p.ShiftRpm.ToString(); TopGearBox.Text = p.TopGear.ToString();
        GearOverridesBox.Text = string.Join(", ", p.GearShiftRpm.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));
    }
    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_frame is null || _report?.Frame is null) return;
        try
        {
            var gearOverrides = new Dictionary<int, int>();
            foreach (string item in GearOverridesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = item.Split('=');
                if (pair.Length != 2 || !int.TryParse(pair[0], out int gear) || gear is < 1 or > 10 || !int.TryParse(pair[1], out int rpm) || rpm is < 500 or > 30000 || !gearOverrides.TryAdd(gear, rpm)) throw new FormatException();
            }
            if (!double.TryParse(FillStartBox.Text, CultureInfo.InvariantCulture, out double start) || !double.TryParse(ShiftPercentBox.Text, CultureInfo.InvariantCulture, out double shift) || !double.IsFinite(start) || !double.IsFinite(shift) || start < 0 || start >= shift || shift > 100 ||
                !int.TryParse(ShiftRpmBox.Text, out int overrideRpm) || (overrideRpm != 0 && overrideRpm is < 500 or > 30000) || !int.TryParse(TopGearBox.Text, out int top) || top is < 1 or > 10) throw new FormatException();
            var p = new RpmProfile { FillStartPercent = start, ShiftPercent = shift, ShiftRpm = overrideRpm, TopGear = top, GearShiftRpm = gearOverrides };
            var profiles = new Dictionary<string, RpmProfile>(_settings.Profiles) { [_profileKey] = p };
            _settings = _settings with { Profiles = profiles }; _controller?.Update(_settings); _save?.Invoke(_settings);
            GameIntegrationMessage.Text = "Car profile saved.";
        }
        catch (FormatException) { GameIntegrationMessage.Text = "Enter fill start < shift percentage ≤ 100; RPM 500–30000 (0 clears the car override); top gear 1–10. Gear overrides use 1=7000, 2=7200."; }
    }
}
