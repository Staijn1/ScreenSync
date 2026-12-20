using System.Net;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using ScreenSync.Core;
using Serilog;

namespace ScreenSync.App.Services;

internal sealed record WledPreset(int Id, string Name)
{
    internal WledPresetEffect[] Effects { get; init; } = [];
    internal bool RequiresMatrix => Effects.Any(effect => effect.RequiresMatrix);
    public override string ToString() => Name;
}

public interface IWledOutput : IDisposable
{
    int LedCount { get; }
    string Name { get; }
    bool HasSavedState { get; }
    Task BeginAsync(CancellationToken token);
    void Send(ReadOnlySpan<Rgb> leds);
    Task RestoreAsync();
    Task CheckConnectionAsync(CancellationToken token);
}

public sealed class WledDevice : IWledOutput
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WledDevice> Owners = new();
    private string DeviceKey => _http.BaseAddress!.Host;
    public bool HasSavedState => _saved is not null;
    private readonly HttpClient _http;
    private readonly UdpClient _udp;
    private JsonObject? _saved;
    private bool _suppressRestoreNotification;
    private WledEffectCatalog? _effects;
    private readonly byte[] _packet = new byte[10 + Ddp.LedsPerPacket * 3];
    private byte _sequence;
    private readonly ILogger _log;
    public int LedCount { get; private set; }
    public string Name { get; private set; } = "WLED";
    internal IPAddress Address => IPAddress.Parse(DeviceKey);

    private WledDevice(IPAddress address, string output)
    {
        _log = Log.ForContext<WledDevice>().ForContext("Output", output);
        _http = new() { BaseAddress = new UriBuilder("http", address.ToString()).Uri, Timeout = TimeSpan.FromSeconds(5) };
        _udp = new(address.AddressFamily);
        _udp.Connect(address, Ddp.Port);
    }

    internal WledDevice(HttpClient http, UdpClient udp) { _http = http; _udp = udp; _log = Log.ForContext<WledDevice>(); }

    public static async Task<WledDevice> ConnectAsync(string host, CancellationToken token, string output = "Unspecified")
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains('/') || host.Contains(':'))
            throw new ArgumentException("Enter a hostname or IPv4 address, without http:// or a port.");
        var addresses = await Dns.GetHostAddressesAsync(host.Trim(), token);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException("No IPv4 address found. Try the WLED IP address instead.");
        var device = new WledDevice(address, output);
        try
        {
            var info = await device._http.GetFromJsonAsync<JsonObject>("json/info", token)
                ?? throw new InvalidOperationException("WLED returned no device information.");
            device.LedCount = info["leds"]?["count"]?.GetValue<int>() ?? 0;
            device.Name = info["name"]?.GetValue<string>() ?? "WLED";
            if (device.LedCount is < 1 or > 32768) throw new InvalidOperationException("WLED reported an unsupported LED count.");
            device._log.Information("WLED connected: {DeviceName}; {LedCount} LEDs", device.Name, device.LedCount);
            return device;
        }
        catch { device.Dispose(); throw; }
    }

    public Task BeginAsync(CancellationToken token) =>
        AcquireAsync(new { on = true, bri = 255, tt = 0, lor = 0 }, token);

    internal Task BeginMusicAsync(int preset, CancellationToken token) =>
        AcquireAsync(MusicPresetState(preset), token, suppressRestoreNotification: true);

    internal Task ChangeMusicPresetAsync(int preset, CancellationToken token)
    {
        if (_saved is null || !_suppressRestoreNotification)
            throw new InvalidOperationException("Music Sync does not own this WLED controller.");
        return PostStateAsync(_http, MusicPresetState(preset), token);
    }

    internal async Task<WledMusicState> ReadMusicStateAsync(int expectedPreset, CancellationToken token)
    {
        var effects = await ReadEffectCatalogAsync(token);
        var state = await ReadMusicStateJsonAsync(token);
        // WLED acknowledges a preset request before it applies the stored state.
        for (int attempt = 0; attempt < 3 && state["ps"]?.GetValue<int>() != expectedPreset && state["pl"]?.GetValue<int>() is not >= 0; attempt++)
        {
            await Task.Delay(60, token);
            state = await ReadMusicStateJsonAsync(token);
        }
        return WledEffectTuning.ReadState(state, effects);
    }

    private async Task<JsonObject> ReadMusicStateJsonAsync(CancellationToken token) =>
        await _http.GetFromJsonAsync<JsonObject>("json/state", token)
        ?? throw new InvalidDataException("WLED returned no live effect settings.");

    internal Task ChangeMusicColorAsync(int segment, Rgb color, CancellationToken token)
    {
        if (_saved is null || !_suppressRestoreNotification)
            throw new InvalidOperationException("Music Sync does not own this WLED controller.");
        // Use integer arrays because JSON serializes byte arrays as base64.
        return PostStateAsync(_http, new { seg = new { id = segment, col = new[] { new int[] { color.R, color.G, color.B } } },
            tt = 0, udpn = new { nn = true } }, token);
    }

    private static object MusicPresetState(int preset) => new { ps = preset, on = true, tt = 0, udpn = new { nn = true } };

    internal Task ChangeMusicEffectAsync(int segment, IReadOnlyDictionary<string, int> values, CancellationToken token)
    {
        if (_saved is null || !_suppressRestoreNotification)
            throw new InvalidOperationException("Music Sync does not own this WLED controller.");
        return PostStateAsync(_http, new { seg = WledEffectTuning.CreatePatch(segment, values), tt = 0, udpn = new { nn = true } }, token);
    }

    internal async Task<int> SaveMusicPresetCopyAsync(string name, CancellationToken token)
    {
        if (_saved is null || !_suppressRestoreNotification)
            throw new InvalidOperationException("Music Sync does not own this WLED controller.");
        name = name.Trim();
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > 32)
            throw new ArgumentException("Enter a preset name of up to 32 UTF-8 bytes.", nameof(name));
        var presets = await ReadPresetFileAsync(token);
        int slot = Enumerable.Range(1, 250).FirstOrDefault(id =>
            !presets.ContainsKey(id.ToString()) || presets[id.ToString()] is JsonObject { Count: 0 });
        if (slot == 0) throw new InvalidOperationException("No free WLED preset slots are available.");

        await PostStateAsync(_http, new { psave = slot, n = name, ib = true, sb = true, udpn = new { nn = true } }, token);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(120, token);
            presets = await ReadPresetFileAsync(token);
            if (presets[slot.ToString()] is JsonObject entry && entry["n"]?.GetValue<string>() == name) return slot;
        }
        throw new IOException("WLED acknowledged the request, but the new preset could not be verified. Refresh presets before retrying.");
    }

    private async Task<JsonObject> ReadPresetFileAsync(CancellationToken token) =>
        await _http.GetFromJsonAsync<JsonObject>("presets.json", token)
        ?? throw new InvalidDataException("WLED returned no presets.");

    internal async Task<WledPreset[]> ReadPresetsAsync(CancellationToken token)
    {
        var presets = await ReadPresetFileAsync(token);
        var result = new List<(int Id, string Name, int[] Effects)>();
        foreach (var (key, value) in presets)
        {
            if (!int.TryParse(key, out int id) || id is < 1 or > 250 || value is not JsonObject { Count: > 0 } entry)
                continue;
            string? label = entry["n"] is JsonValue name && name.TryGetValue<string>(out var savedName) ? savedName : null;
            result.Add((id, string.IsNullOrWhiteSpace(label) ? $"Preset {id}" : label, WledEffectGuide.PresetEffectIds(entry)));
        }

        var effects = result.Any(preset => preset.Effects.Length > 0) ? await ReadEffectCatalogAsync(token) : new([], []);
        return result.OrderBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(preset => preset.Id).Select(preset => new WledPreset(preset.Id, preset.Name)
        {
            Effects = preset.Effects.Select(effects.Find).ToArray()
        }).ToArray();
    }

    private async Task<WledEffectCatalog> ReadEffectCatalogAsync(CancellationToken token)
    {
        if (_effects is { } cached) return cached;
        var names = await ReadOptionalEffectDataAsync("json/eff", token);
        var metadata = await ReadOptionalEffectDataAsync("json/fxdata", token);
        var effects = new WledEffectCatalog(names, metadata);
        if (names.Length > 0 && metadata.Length > 0) _effects = effects;
        return effects;
    }

    private async Task<string[]> ReadOptionalEffectDataAsync(string route, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { return await _http.GetFromJsonAsync<string[]>(route, timeout.Token) ?? []; }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or IOException or OperationCanceledException or NotSupportedException)
        {
            _log.Debug(ex, "WLED effect metadata unavailable at {Route}", route);
            return [];
        }
    }

    private async Task AcquireAsync(object state, CancellationToken token, bool suppressRestoreNotification = false)
    {
        if (!Owners.TryAdd(DeviceKey, this))
            throw new InvalidOperationException("This WLED controller is already in use. Stop the active mode on this strip first.");
        try
        {
            var snapshot = await _http.GetFromJsonAsync<JsonObject>("json/state", token)
                ?? throw new InvalidOperationException("Could not save the current WLED state.");
            // Refuse to displace another realtime sender: its stream cannot be restored from JSON.
            var info = await _http.GetFromJsonAsync<JsonObject>("json/info", token);
            if (info?["live"]?.GetValue<bool>() == true) throw new InvalidOperationException("WLED is already receiving realtime data. Stop the other sender first.");
            _saved = snapshot;
            _suppressRestoreNotification = suppressRestoreNotification;
            await PostStateAsync(_http, state, token);
            _log.Information("WLED control acquired: {DeviceName}; {LedCount} LEDs", Name, LedCount);
        }
        catch
        {
            if (_saved is null) Owners.TryRemove(new KeyValuePair<string, WledDevice>(DeviceKey, this));
            throw;
        }
    }

    public void Send(ReadOnlySpan<Rgb> leds)
    {
        _sequence = (byte)(_sequence % 15 + 1);
        for (int i = 0; i < leds.Length; i += Ddp.LedsPerPacket)
        {
            int count = Math.Min(Ddp.LedsPerPacket, leds.Length - i);
            int size = Ddp.WritePacket(_packet, leds.Slice(i, count), i, _sequence, i + count == leds.Length);
            _udp.Send(_packet.AsSpan(0, size));
        }
    }

    public async Task RestoreAsync()
    {
        if (_saved is null) return;
        var restore = (JsonObject)_saved.DeepClone();
        restore.Remove("ps"); // Restore actual segment values, not a potentially changed preset.
        restore["live"] = false;
        restore["tt"] = 0; // Immediate restore without changing the saved transition setting.
        if (_suppressRestoreNotification)
        {
            if (restore["udpn"] is not JsonObject notification) restore["udpn"] = notification = new();
            notification["nn"] = true;
            // WLED only updates segment IDs named in a state request. Remove any the preset added.
            if (restore["seg"] is JsonArray savedSegments)
            {
                var current = await _http.GetFromJsonAsync<JsonObject>("json/state");
                if (current?["seg"] is not JsonArray currentSegments)
                    throw new InvalidDataException("WLED returned no segment state for restoration.");
                var savedIds = savedSegments.OfType<JsonObject>().Select(segment => segment["id"]?.GetValue<int>()).ToHashSet();
                foreach (var segment in currentSegments.OfType<JsonObject>())
                {
                    if (segment["id"]?.GetValue<int>() is int id && !savedIds.Contains(id))
                        savedSegments.Add(new JsonObject { ["id"] = id, ["stop"] = 0 });
                }
            }
        }
        await PostStateAsync(_http, restore);
        _saved = null;
        Owners.TryRemove(new KeyValuePair<string, WledDevice>(DeviceKey, this));
        _log.Information("WLED previous state restored: {DeviceName}", Name);
    }

    public async Task CheckConnectionAsync(CancellationToken token)
    {
        using var response = await _http.GetAsync("json/info", token);
        response.EnsureSuccessStatusCode();
    }

    private static async Task PostStateAsync(HttpClient http, object state, CancellationToken token = default)
    {
        // PostAsJsonAsync streams JsonContent without a known length. Some WLED
        // HTTP servers reject the resulting chunked transfer with HTTP 400.
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(state));
        content.Headers.ContentType = new("application/json");
        using var response = await http.PostAsync("json/state", content, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"WLED POST /json/state failed: {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
    }

    public void Dispose() { _udp.Dispose(); _http.Dispose(); }
}
