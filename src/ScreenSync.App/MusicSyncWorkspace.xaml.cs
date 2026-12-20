using System.Windows;
using System.Windows.Controls;
using ScreenSync.App.Services;

namespace ScreenSync.App;

public partial class MusicSyncWorkspace : UserControl
{
    private readonly List<Output> _outputs = [];
    private Action<MusicSyncSettings[]>? _save;
    private bool _shuttingDown;

    public MusicSyncWorkspace() => InitializeComponent();
    public event Action<string>? StateChanged;
    public string DeviceSummary => Selected?.Panel.DeviceSummary ?? "WLED · disconnected";
    private Output? Selected => _outputs.FirstOrDefault(output => ReferenceEquals(output.Tab, Outputs.SelectedItem));

    internal void Configure(MusicSyncSettings[] settings, Action<MusicSyncSettings[]> save)
    {
        _save = save;
        foreach (var output in settings) Add(output);
        if (_outputs.Count == 0) Add(new());
        Outputs.SelectedIndex = 0;
        Refresh();
    }

    internal void ShowPage() => Selected?.Panel.ShowPage();

    internal async Task<bool> ShutdownAsync()
    {
        _shuttingDown = true;
        Refresh();
        bool[] restored = await Task.WhenAll(_outputs.Select(output => output.Panel.ShutdownAsync()));
        if (Array.IndexOf(restored, false) is int index && index >= 0)
        {
            Outputs.SelectedIndex = index;
            return false;
        }
        return true;
    }

    internal void ResumeControls()
    {
        _shuttingDown = false;
        foreach (var output in _outputs) output.Panel.ResumeControls();
        Refresh();
    }

    internal void Dispose()
    {
        foreach (var output in _outputs) output.Panel.Dispose();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        Add(new());
        Outputs.SelectedIndex = _outputs.Count - 1;
        Save();
    }

    private void Add(MusicSyncSettings settings)
    {
        var panel = new MusicSyncPanel();
        var tab = new TabItem { Content = panel };
        var output = new Output(panel, tab, settings);
        panel.Configure(settings, updated =>
        {
            output.Settings = updated;
            Save();
            Refresh();
        });
        panel.StateChanged += state => { output.State = state; Refresh(); };
        _outputs.Add(output);
        Outputs.Items.Add(tab);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_shuttingDown || _outputs.Count < 2 || Selected is not { } output || !output.Panel.CanRemove) return;
        output.Panel.Dispose();
        int index = _outputs.IndexOf(output);
        _outputs.RemoveAt(index);
        Outputs.Items.Remove(output.Tab);
        Outputs.SelectedIndex = Math.Min(index, _outputs.Count - 1);
        Save();
        Refresh();
    }

    private void Output_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Outputs)) return;
        if (Visibility == Visibility.Visible && !_shuttingDown) ShowPage();
        Refresh();
    }

    private void Save() => _save?.Invoke(_outputs.Select(output => output.Settings).ToArray());

    private void Refresh()
    {
        for (int i = 0; i < _outputs.Count; i++)
        {
            var output = _outputs[i];
            string label = output.Settings.Host.Length > 0 ? output.Panel.DeviceSummary : $"Output {i + 1}";
            output.Tab.Header = output.State == "OFF" ? label : $"{label} · {output.State}";
        }
        AddButton.IsEnabled = !_shuttingDown;
        RemoveButton.IsEnabled = !_shuttingDown && _outputs.Count > 1 && Selected?.Panel.CanRemove == true;
        string state = _outputs.Any(output => output.State == "ERROR") ? "ERROR"
            : _outputs.Any(output => output.State == "LIVE") ? "LIVE"
            : _outputs.Any(output => output.State == "WAITING") ? "WAITING" : "OFF";
        StateChanged?.Invoke(state);
    }

    private sealed class Output(MusicSyncPanel panel, TabItem tab, MusicSyncSettings settings)
    {
        internal MusicSyncPanel Panel { get; } = panel;
        internal TabItem Tab { get; } = tab;
        internal MusicSyncSettings Settings { get; set; } = settings;
        internal string State { get; set; } = "OFF";
    }
}
