using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Threading;
using ScreenSync.App.Services;
using ScreenSync.Core;
using Serilog;

namespace ScreenSync.App;

public partial class MusicSyncPanel : UserControl
{
    private readonly ILogger _log = Log.ForContext<MusicSyncPanel>().ForContext("Output", "MusicSync");
    private MusicSyncSettings _settings = new();
    private Action<MusicSyncSettings>? _save;
    private WledDevice? _device;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _presetLoad;
    private readonly DispatcherTimer _saveTimer;
    private Task? _operation;
    private Task? _outputChanges;
    private int? _pendingPreset;
    private Rgb? _pendingColor;
    private int _colorSegment;
    private string _deviceName = "", _state = "OFF";
    private bool _ready, _closing, _startingOrPlaying, _refreshingOutputs, _searched;
    private int _spectrumPending;
    private int _appliedPreset;
    private bool _restoringPresetSelection;

    public MusicSyncPanel()
    {
        InitializeComponent();
        ColorWheel.ColorChanged += color =>
        {
            if (!IsPlaying || _changingEffectPreset || _savingEffectCopy) return;
            _pendingColor = color;
            StartOutputChanges();
        };
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _saveTimer.Tick += (_, _) => SaveEdits();
    }
    public event Action<string>? StateChanged;
    public string DeviceSummary => _deviceName.Length > 0 ? _deviceName : _settings.Host.Length > 0 ? _settings.Host : "WLED · disconnected";
    private bool Busy => _operation is { IsCompleted: false };
    internal bool CanRemove => !Busy && !_startingOrPlaying && _device?.HasSavedState != true;
    private bool IsPlaying => _startingOrPlaying && _state == "LIVE" && _cancellation?.IsCancellationRequested == false;
    private string SelectedAddress => (DeviceBox.SelectedItem as WledTarget)?.Address ?? _settings.Host;

    internal void Configure(MusicSyncSettings settings, Action<MusicSyncSettings> save)
    {
        _settings = settings;
        _save = save;
        AddressBox.Text = settings.Host;
        if (settings.Host.Length > 0)
        {
            var saved = new WledTarget(settings.Host, settings.Host);
            DeviceBox.ItemsSource = new[] { saved };
            DeviceBox.SelectedItem = saved;
        }
        PortBox.Text = settings.Port.ToString();
        GainModeBox.ItemsSource = Enum.GetValues<MusicGainMode>();
        GainModeBox.SelectedItem = settings.GainMode;
        GainBox.Text = settings.Gain.ToString(CultureInfo.CurrentCulture);
        SquelchBox.Text = settings.Squelch.ToString();
        _ready = true;
        RefreshControls();
    }

    internal async void ShowPage()
    {
        if (PlaybackBox.ItemsSource is null) RefreshPlaybackOutputs();
        if (!_searched) await FindDevicesAsync();
    }

    private async void FindDevices_Click(object sender, RoutedEventArgs e) => await FindDevicesAsync();

    private async Task FindDevicesAsync()
    {
        if (!_ready || _closing || Busy || _device?.HasSavedState == true) return;
        _searched = true;
        await RunAsync(async token =>
        {
            DiscoveryText.Text = "Looking for WLED devices on the local network…";
            WledTarget[] devices;
            try { devices = await WledDiscovery.FindAsync(token); }
            catch
            {
                DiscoveryText.Text = "Discovery did not finish. You can enter a WLED address.";
                throw;
            }
            token.ThrowIfCancellationRequested();
            var selected = devices.FirstOrDefault(device => device.Matches(_settings.Host));
            if (selected is null && _settings.Host.Length > 0)
            {
                selected = new(_settings.Host, _settings.Host);
                DeviceBox.ItemsSource = devices.Append(selected).ToArray();
            }
            else DeviceBox.ItemsSource = devices;
            DeviceBox.SelectedItem = selected;
            DiscoveryText.Text = devices.Length == 0 ? "No WLED devices responded. Enter an address or search again."
                : devices.Length == 1 ? "Found 1 WLED device." : $"Found {devices.Length} WLED devices.";
        });
    }

    private async void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || DeviceBox.SelectedItem is not WledTarget target) return;
        AddressBox.Text = target.Address;
        _deviceName = target.Name;
        string host = target.MdnsName ?? target.Address;
        if (!target.Matches(_settings.Host))
        {
            Save(_settings with { Host = host, Preset = 0 });
            PresetBox.ItemsSource = null;
            Report("OFF", "");
        }
        else
        {
            if (_settings.Host != host) Save(_settings with { Host = host });
            StateChanged?.Invoke(_state);
        }
        RefreshControls();
        await LoadPresetsAsync();
    }

    private void UseAddress_Click(object sender, RoutedEventArgs e)
    {
        string host = AddressBox.Text.Trim();
        if (host.Length == 0 || host.Contains('/') || host.Contains(':') || host.Any(char.IsWhiteSpace))
        {
            DiscoveryText.Text = "Enter a hostname or IPv4 address.";
            return;
        }
        var choices = DeviceBox.ItemsSource as WledTarget[] ?? [];
        var selected = choices.FirstOrDefault(device => device.Matches(host));
        if (selected is null)
        {
            selected = new(host, host);
            DeviceBox.ItemsSource = choices.Append(selected).ToArray();
        }
        DeviceBox.SelectedItem = selected;
    }

    private void RefreshOutputs_Click(object sender, RoutedEventArgs e) => RefreshPlaybackOutputs();
    private void RefreshPlaybackOutputs()
    {
        _refreshingOutputs = true;
        try
        {
            PlaybackBox.ItemsSource = MusicSync.PlaybackOutputs();
            PlaybackBox.SelectedValue = _settings.AudioOutputId;
            if (PlaybackBox.SelectedIndex < 0)
                Report(IsPlaying ? "LIVE" : "ERROR", "The saved playback output is unavailable. Select an active Windows playback output.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Could not enumerate Windows playback outputs");
            Report(IsPlaying ? "LIVE" : "ERROR", ex.Message);
        }
        finally { _refreshingOutputs = false; RefreshControls(); }
    }

    private void Playback_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _refreshingOutputs || PlaybackBox.SelectedValue is not string id) return;
        Save(_settings with { AudioOutputId = id });
        RefreshControls();
    }

    private void Tuning_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || !TryReadTuning(out var settings)) return;
        if (_settings == settings) return;
        Volatile.Write(ref _settings, settings);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private bool TryReadTuning(out MusicSyncSettings settings)
    {
        settings = _settings;
        if (GainModeBox.SelectedItem is not MusicGainMode mode ||
            !float.TryParse(GainBox.Text, out float gain) || !float.IsFinite(gain) || gain is < 0 or > 30 ||
            !int.TryParse(SquelchBox.Text, out int squelch) || squelch is < 0 or > 100)
            return false;
        settings = _settings with { Gain = gain, Squelch = squelch, GainMode = mode };
        return true;
    }

    private void Port_LostFocus(object sender, RoutedEventArgs e) => CommitPort();
    private void Port_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitPort();
        e.Handled = true;
    }

    private void CommitPort()
    {
        if (!_ready || _closing) return;
        if (int.TryParse(PortBox.Text, out int port) && port is >= 1 and <= 65535)
        {
            if (port != _settings.Port) Save(_settings with { Port = port });
        }
        else Report(_state, "Enter a UDP port from 1 to 65535.");
    }

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        PresetInfoPopup.IsOpen = false;
        PresetInfoButton.IsEnabled = PresetBox.SelectedItem is WledPreset;
        if (_restoringPresetSelection || PresetBox.SelectedValue is not int preset) return;
        if (_startingOrPlaying)
        {
            if (!IsPlaying || _savingEffectCopy) return;
            _pendingPreset = preset;
            _pendingColor = null;
            _pendingEffects.Clear();
            _changingEffectPreset = true;
            EffectCopyNamePanel.Visibility = Visibility.Collapsed;
            RefreshControls();
            StartOutputChanges();
            return;
        }
        Save(_settings with { Preset = preset });
        RefreshControls();
    }

    private void PresetInfo_Click(object sender, RoutedEventArgs e)
    {
        if (PresetBox.SelectedItem is not WledPreset preset) return;
        PresetInfoTitle.Text = preset.Name;
        PresetInfoEffects.ItemsSource = preset.Effects.Length == 0
            ? new[] { new WledEffectHint("Saved preset", "", "This preset does not name a fixed effect in its saved segments. It may keep the current effect, run a command, or play a sequence.",
                "", "", WledEffectGuide.EffectsReference) }
            : preset.Effects.Select(effect =>
            {
                var hint = WledEffectGuide.Describe(effect);
                return preset.Effects.Length == 1 && effect.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase)
                    ? hint with { Name = "" }
                    : hint;
            }).ToArray();
        PresetInfoPopup.IsOpen = true;
        ClosePresetInfo.Focus();
    }

    private void ClosePresetInfo_Click(object sender, RoutedEventArgs e) => ClosePresetHelp();

    private void PresetInfo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        ClosePresetHelp();
        e.Handled = true;
    }

    private void ClosePresetHelp()
    {
        PresetInfoPopup.IsOpen = false;
        PresetInfoButton.Focus();
    }

    private void PresetSource_Click(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.Warning(ex, "Could not open WLED effect documentation");
        }
        e.Handled = true;
    }

    private void StartOutputChanges()
    {
        if (_outputChanges is { IsCompleted: false } || _device is not { } device) return;
        _outputChanges = ApplyOutputChangesAsync(device, _cancellation!.Token);
    }

    private async Task ApplyOutputChangesAsync(WledDevice device, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (_pendingPreset is int preset)
            {
                _pendingPreset = null;
                await ChangePresetAsync(device, preset, token);
                _changingEffectPreset = _pendingPreset is not null;
                RefreshControls();
            }
            else if (_pendingColor is { } color)
            {
                _pendingColor = null;
                try { await device.ChangeMusicColorAsync(_colorSegment, color, CancellationToken.None); }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not update the WLED color");
                    AbortUnsentEffectCopy();
                    if (!token.IsCancellationRequested) Report("LIVE", $"Could not update the color. {ex.Message}");
                }
                // A drag produces more events than a WLED controller needs.
                await Task.Delay(60);
            }
            else if (_pendingEffects.Count > 0)
            {
                var (segment, values) = _pendingEffects.First();
                _pendingEffects.Remove(segment);
                try { await device.ChangeMusicEffectAsync(segment, values, CancellationToken.None); }
                catch (Exception ex)
                {
                    _log.Warning(ex, "Could not update WLED effect settings");
                    AbortUnsentEffectCopy();
                    if (!token.IsCancellationRequested) Report("LIVE", $"Could not apply the effect settings. {ex.Message}");
                }
                await Task.Delay(60);
            }
            else if (_pendingEffectCopy is { } name)
            {
                _pendingEffectCopy = null;
                await SaveEffectCopyAsync(device, name, token);
            }
            else return;
        }
    }

    private async Task ChangePresetAsync(WledDevice device, int preset, CancellationToken token)
    {
        // Let the request finish even if Stop is clicked. Restore waits for this write.
        try
        {
            await device.ChangeMusicPresetAsync(preset, CancellationToken.None);
            _appliedPreset = preset;
            Save(_settings with { Preset = preset });
            if (!token.IsCancellationRequested)
            {
                Report("LIVE", "Preset changed. Music Sync is still running.");
                await RefreshMusicStateAsync(device, preset, token);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not switch the WLED preset");
            if (_pendingPreset is null)
            {
                _restoringPresetSelection = true;
                PresetBox.SelectedValue = _appliedPreset;
                _restoringPresetSelection = false;
            }
            if (!token.IsCancellationRequested)
                Report("LIVE", $"Could not confirm the preset change. {ex.Message}");
        }
    }

    private async Task RefreshMusicStateAsync(WledDevice device, int preset, CancellationToken token)
    {
        try
        {
            var state = await device.ReadMusicStateAsync(preset, token);
            _colorSegment = state.MainSegment;
            if (_pendingColor is null && state.PrimaryColor is { } current) ColorWheel.SetColor(current);
            ShowEffectState(state);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not read the active WLED effect");
            _liveEffectState = null;
            EffectSegmentBox.ItemsSource = null;
            BuildEffectControls();
        }
    }
    private async void LoadPresets_Click(object sender, RoutedEventArgs e) => await LoadPresetsAsync();

    private async Task LoadPresetsAsync()
    {
        string address = SelectedAddress;
        if (_startingOrPlaying || _closing || address.Length == 0 || _device?.HasSavedState == true) return;
        _presetLoad?.Cancel();
        using var request = new CancellationTokenSource();
        _presetLoad = request;
        PresetBox.ItemsSource = null;
        PresetCount.Text = "";
        Report("WAITING", "Loading WLED presets…");
        RefreshControls();
        try
        {
            using var device = await WledDevice.ConnectAsync(address, request.Token, "MusicSync");
            var savedPresets = await device.ReadPresetsAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(device.Name) && !device.Name.Equals("WLED", StringComparison.OrdinalIgnoreCase))
                _deviceName = device.Name;
            int count = ShowPresets(savedPresets, _settings.Preset);
            Report("OFF", count > 0 ? "Choose a preset that uses an Audio Reactive effect or palette."
                : savedPresets.Length > 0 ? "The saved presets require a 2D matrix. Save an effect for a strip, then refresh presets."
                : "Save an Audio Reactive preset on this WLED, then reload presets.");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ReferenceEquals(_presetLoad, request) && !_closing)
        {
            _log.Warning(ex, "Could not load WLED presets");
            Report("ERROR", $"Could not load presets. {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Superseded WLED preset request failed");
        }
        finally
        {
            if (ReferenceEquals(_presetLoad, request))
            {
                _presetLoad = null;
                RefreshControls();
            }
        }
    }

    private int ShowPresets(WledPreset[] savedPresets, int selected)
    {
        var presets = savedPresets.Where(preset => !preset.RequiresMatrix).ToArray();
        PresetBox.ItemsSource = presets;
        PresetBox.SelectedValue = selected;
        PresetCount.Text = presets.Length == 1 ? "1 preset loaded" : $"{presets.Length} presets loaded";
        return presets.Length;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _presetLoad is not null) return;
        if (Busy)
        {
            _cancellation?.Cancel();
            RefreshControls();
            return;
        }
        if (_device?.HasSavedState == true)
        {
            await RunAsync(_ => RestoreAsync());
            return;
        }
        string address = SelectedAddress;
        if (PresetBox.SelectedValue is not int preset || PlaybackBox.SelectedValue is not string output || address.Length == 0) return;
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1 or > 65535)
        {
            Report("ERROR", "Enter a UDP port from 1 to 65535.");
            return;
        }
        if (!TryReadTuning(out var tuning))
        {
            Report("ERROR", "Enter a manual gain from 0 to 30 and a squelch from 0 to 100.");
            return;
        }
        var settings = tuning with { Preset = preset, AudioOutputId = output, Port = port };
        Save(settings);
        _startingOrPlaying = true;
        await RunAsync(token => PlayAsync(address, settings, token));
    }

    private async Task PlayAsync(string address, MusicSyncSettings settings, CancellationToken token)
    {
        try
        {
            Report("WAITING", "Starting playback capture and loading the WLED preset…");
            var device = await WledDevice.ConnectAsync(address, token, "MusicSync");
            _device = device;
            await device.BeginMusicAsync(settings.Preset, token);
            _appliedPreset = settings.Preset;
            _deviceName = device.Name;
            await RefreshMusicStateAsync(device, settings.Preset, token);
            await Task.Run(() => MusicSync.StreamAsync(device, settings, () =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_startingOrPlaying && !token.IsCancellationRequested)
                    {
                        Report("LIVE", "Sending Windows playback audio levels to WLED.");
                        RefreshControls();
                    }
                });
            }, bands => QueueSpectrum(bands, token), token, () => Volatile.Read(ref _settings),
                (rejected, active, error) => Dispatcher.BeginInvoke(() =>
                {
                    if (token.IsCancellationRequested || _settings.AudioOutputId != rejected) return;
                    _refreshingOutputs = true;
                    PlaybackBox.SelectedValue = active;
                    _refreshingOutputs = false;
                    Save(_settings with { AudioOutputId = active });
                    Report("LIVE", $"Could not switch playback output. {error.Message}");
                })), token);
        }
        finally
        {
            _startingOrPlaying = false;
            Spectrum.Update(null);
            RefreshControls();
            _pendingPreset = null;
            _pendingColor = null;
            _pendingEffects.Clear();
            _pendingEffectCopy = null;
            if (_outputChanges is { } change) await change;
            _liveEffectState = null;
            _changingEffectPreset = _savingEffectCopy = false;
            EffectCopyNamePanel.Visibility = Visibility.Collapsed;
            EffectSegmentBox.ItemsSource = null;
            await RestoreAsync();
        }
    }

    private void QueueSpectrum(byte[] bands, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _spectrumPending, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _spectrumPending, 0);
            if (_startingOrPlaying && !token.IsCancellationRequested)
                Spectrum.Update(bands);
        });
    }

    private async Task RestoreAsync()
    {
        if (_device is { } device)
        {
            if (device.HasSavedState)
            {
                Report("WAITING", "Restoring WLED…");
                await device.RestoreAsync();
            }
            device.Dispose();
            _device = null;
        }
        Report("OFF", "Music Sync stopped.");
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _cancellation?.Dispose();
        _cancellation = new();
        _operation = ObserveAsync(work, _cancellation.Token);
        RefreshControls();
        await _operation;
        RefreshControls();
    }

    private async Task ObserveAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Report("OFF", "Music Sync stopped.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Music Sync operation failed");
            Report("ERROR", _device?.HasSavedState == true ? $"WLED restoration pending. {ex.Message}" : ex.Message);
        }
    }

    internal async Task<bool> ShutdownAsync()
    {
        _closing = true;
        if (_saveTimer.IsEnabled) SaveEdits();
        _presetLoad?.Cancel();
        _cancellation?.Cancel();
        RefreshControls();
        if (_operation is { } operation) await operation;
        if (_device?.HasSavedState == true) await RunAsync(_ => RestoreAsync());
        return _device?.HasSavedState != true;
    }

    internal void ResumeControls()
    {
        _closing = false;
        RefreshControls();
    }

    internal void Dispose()
    {
        _closing = true;
        _saveTimer.Stop();
        _presetLoad?.Cancel();
        _cancellation?.Dispose();
    }

    private void Save(MusicSyncSettings settings)
    {
        Volatile.Write(ref _settings, settings);
        SaveEdits();
    }

    private void SaveEdits()
    {
        _saveTimer.Stop();
        _save?.Invoke(_settings);
    }
    private void Report(string state, string message)
    {
        StatusText.Text = message;
        if (_state != state) _log.Information("Output state changed from {PreviousState} to {State}", _state, state);
        _state = state;
        StateChanged?.Invoke(state);
    }

    private void RefreshControls()
    {
        bool restore = _device?.HasSavedState == true;
        bool playing = IsPlaying;
        bool editable = !_closing && !Busy && !restore;
        Options.IsEnabled = !_closing && (editable || playing);
        InputOptions.IsEnabled = editable;
        AudioOptions.IsEnabled = PlaybackOptions.IsEnabled = editable || playing;
        LoadButton.IsEnabled = editable && _presetLoad is null && _settings.Host.Length > 0;
        PresetBox.IsEnabled = _presetLoad is null && (editable || (playing && !_savingEffectCopy));
        PresetInfoButton.IsEnabled = _presetLoad is null && PresetBox.SelectedItem is WledPreset;
        ColorWheel.IsEnabled = playing && !_changingEffectPreset && !_savingEffectCopy;
        RefreshEffectControls();
        StartButton.Content = _startingOrPlaying ? "Stop Music Sync" : restore ? "Retry restoration" : "Start Music Sync";
        StartButton.IsEnabled = !_closing && (Busy ? _startingOrPlaying && _cancellation?.IsCancellationRequested == false
            : restore || (_presetLoad is null && _settings.Host.Length > 0 && PresetBox.SelectedValue is int && PlaybackBox.SelectedValue is string));
        StateChanged?.Invoke(_state);
    }
}
