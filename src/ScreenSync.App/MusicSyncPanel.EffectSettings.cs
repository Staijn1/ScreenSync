using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ScreenSync.App.Services;

namespace ScreenSync.App;

public partial class MusicSyncPanel
{
    private WledMusicState? _liveEffectState;
    private readonly Dictionary<int, Dictionary<string, int>> _effectValues = [];
    private readonly Dictionary<int, Dictionary<string, int>> _pendingEffects = [];
    private bool _changingEffectPreset, _savingEffectCopy;
    private string? _pendingEffectCopy;

    private WledEffectSegment? SelectedEffectSegment => EffectSegmentBox.SelectedItem as WledEffectSegment;
    private bool CanEditEffect => IsPlaying && !_changingEffectPreset && !_savingEffectCopy &&
        _liveEffectState is { Playlist: false };

    private void ShowEffectState(WledMusicState state)
    {
        int selected = SelectedEffectSegment?.Id ?? state.MainSegment;
        _liveEffectState = state;
        _effectValues.Clear();
        foreach (var segment in state.Segments)
            _effectValues[segment.Id] = new(segment.Values);
        EffectSegmentBox.ItemsSource = state.Segments;
        EffectSegmentBox.SelectedItem = state.Segments.FirstOrDefault(segment => segment.Id == selected) ??
            state.Segments.FirstOrDefault();
        EffectSegmentBox.Visibility = state.Segments.Length > 1 && !state.Playlist ? Visibility.Visible : Visibility.Collapsed;
        BuildEffectControls();
    }

    private void EffectSegment_Changed(object sender, SelectionChangedEventArgs e) => BuildEffectControls();

    private void BuildEffectControls()
    {
        EffectControls.Children.Clear();
        LiveEffectMessage.Text = "";
        if (_liveEffectState?.Playlist == true)
            LiveEffectMessage.Text = "Choose a single effect preset to edit its live settings.";
        else if (SelectedEffectSegment is { } segment && _effectValues.TryGetValue(segment.Id, out var values))
        {
            foreach (var control in WledEffectTuning.Controls(segment.Effect))
            {
                if (!values.TryGetValue(control.Key, out int value)) continue;
                if (control.IsSwitch)
                {
                    var toggle = new CheckBox { Content = control.Label, IsChecked = value != 0, Margin = new(0, 6, 0, 0) };
                    toggle.Checked += (_, _) => QueueEffectValue(segment.Id, control.Key, 1);
                    toggle.Unchecked += (_, _) => QueueEffectValue(segment.Id, control.Key, 0);
                    EffectControls.Children.Add(toggle);
                    continue;
                }

                var heading = new DockPanel { Margin = new(0, 6, 0, 0) };
                var number = new TextBlock { Text = value.ToString(), Style = (Style)FindResource("MutedText") };
                DockPanel.SetDock(number, Dock.Right);
                heading.Children.Add(number);
                heading.Children.Add(new TextBlock { Text = control.Label });
                EffectControls.Children.Add(heading);
                var slider = new Slider { Minimum = 0, Maximum = control.Maximum, Value = value, TickFrequency = 1,
                    SmallChange = 1, LargeChange = 10, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true };
                AutomationProperties.SetName(slider, control.Label);
                slider.ValueChanged += (_, args) =>
                {
                    int next = (int)args.NewValue;
                    number.Text = next.ToString();
                    QueueEffectValue(segment.Id, control.Key, next);
                };
                EffectControls.Children.Add(slider);
            }
        }
        if (LiveEffectMessage.Text.Length == 0 && EffectControls.Children.Count == 0)
            LiveEffectMessage.Text = "WLED provides no editable controls for this effect.";
        LiveEffectMessage.Visibility = LiveEffectMessage.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshEffectControls();
    }

    private void QueueEffectValue(int segment, string key, int value)
    {
        if (!CanEditEffect || !_effectValues.TryGetValue(segment, out var values) || values.GetValueOrDefault(key) == value) return;
        values[key] = value;
        if (!_pendingEffects.TryGetValue(segment, out var pending)) _pendingEffects[segment] = pending = [];
        pending[key] = value;
        StartOutputChanges();
    }

    private void ResetEffect_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditEffect || SelectedEffectSegment is not { } segment) return;
        _effectValues[segment.Id] = new(segment.Values);
        _pendingEffects[segment.Id] = new(segment.Values);
        BuildEffectControls();
        StartOutputChanges();
    }

    private void ShowEffectCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPlaying || _changingEffectPreset || _savingEffectCopy || _liveEffectState is null) return;
        string suggested = PresetBox.SelectedItem is WledPreset current ? $"{current.Name} tuned" : "Music Sync tuning";
        EffectCopyName.Text = Encoding.UTF8.GetByteCount(suggested) <= 32 ? suggested : "Music Sync tuning";
        EffectCopyNamePanel.Visibility = Visibility.Visible;
        EffectCopyName.Focus();
        EffectCopyName.SelectAll();
    }

    private void SaveEffectCopy_Click(object sender, RoutedEventArgs e) => QueueEffectCopy();
    private void CancelEffectCopy_Click(object sender, RoutedEventArgs e) => EffectCopyNamePanel.Visibility = Visibility.Collapsed;

    private void EffectCopyName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) QueueEffectCopy();
        else if (e.Key == Key.Escape) EffectCopyNamePanel.Visibility = Visibility.Collapsed;
        else return;
        e.Handled = true;
    }

    private void QueueEffectCopy()
    {
        if (!IsPlaying || _changingEffectPreset || _savingEffectCopy || _liveEffectState is null) return;
        string name = EffectCopyName.Text.Trim();
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > 32)
        {
            Report("LIVE", "Enter a preset name that fits within WLED’s 32-byte limit.");
            return;
        }
        _pendingEffectCopy = name;
        _savingEffectCopy = true;
        EffectCopyNamePanel.Visibility = Visibility.Collapsed;
        RefreshControls();
        StartOutputChanges();
    }

    private async Task SaveEffectCopyAsync(WledDevice device, string name, CancellationToken token)
    {
        try
        {
            int slot = await device.SaveMusicPresetCopyAsync(name, CancellationToken.None);
            if (token.IsCancellationRequested) return;
            var presets = await device.ReadPresetsAsync(token);
            _restoringPresetSelection = true;
            try { ShowPresets(presets, _appliedPreset); }
            finally { _restoringPresetSelection = false; }
            Report("LIVE", $"Saved {name} as WLED preset {slot}.");
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _log.Warning(ex, "Could not save the tuned WLED preset");
            Report("LIVE", $"Could not confirm the new preset. {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "WLED preset save ended during shutdown");
        }
        finally
        {
            _savingEffectCopy = false;
            RefreshControls();
        }
    }

    private void AbortUnsentEffectCopy()
    {
        if (_pendingEffectCopy is null) return;
        _pendingEffectCopy = null;
        _savingEffectCopy = false;
        RefreshControls();
    }

    private void RefreshEffectControls()
    {
        LiveEffectSettings.Visibility = IsPlaying ? Visibility.Visible : Visibility.Collapsed;
        EffectSegmentBox.IsEnabled = CanEditEffect;
        EffectControls.IsEnabled = CanEditEffect;
        ResetEffectButton.IsEnabled = CanEditEffect && EffectControls.Children.Count > 0;
        SaveEffectCopyButton.IsEnabled = IsPlaying && !_changingEffectPreset && !_savingEffectCopy && _liveEffectState is not null;
    }
}
