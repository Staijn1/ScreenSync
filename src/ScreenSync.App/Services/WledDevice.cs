using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed class WledDevice : IDisposable
{
    private readonly HttpClient _http;
    private readonly UdpClient _udp;
    private JsonObject? _saved;
    private readonly byte[] _packet = new byte[10 + Ddp.LedsPerPacket * 3];
    private byte _sequence;
    public int LedCount { get; private set; }
    public string Name { get; private set; } = "WLED";

    private WledDevice(IPAddress address)
    {
        _http = new() { BaseAddress = new UriBuilder("http", address.ToString()).Uri, Timeout = TimeSpan.FromSeconds(5) };
        _udp = new(address.AddressFamily);
        _udp.Connect(address, Ddp.Port);
    }

    internal WledDevice(HttpClient http, UdpClient udp) { _http = http; _udp = udp; }

    public static async Task<WledDevice> ConnectAsync(string host, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains('/') || host.Contains(':'))
            throw new ArgumentException("Enter a hostname or IPv4 address, without http:// or a port.");
        var addresses = await Dns.GetHostAddressesAsync(host.Trim(), token);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException("No IPv4 address found. Try the WLED IP address instead.");
        var device = new WledDevice(address);
        try
        {
            var info = await device._http.GetFromJsonAsync<JsonObject>("json/info", token)
                ?? throw new InvalidOperationException("WLED returned no device information.");
            device.LedCount = info["leds"]?["count"]?.GetValue<int>() ?? 0;
            device.Name = info["name"]?.GetValue<string>() ?? "WLED";
            if (device.LedCount is < 1 or > 32768) throw new InvalidOperationException("WLED reported an unsupported LED count.");
            return device;
        }
        catch { device.Dispose(); throw; }
    }

    public async Task BeginAsync(CancellationToken token)
    {
        var snapshot = await _http.GetFromJsonAsync<JsonObject>("json/state", token)
            ?? throw new InvalidOperationException("Could not save the current WLED state.");
        // Refuse to displace another realtime sender: its stream cannot be restored from JSON.
        var info = await _http.GetFromJsonAsync<JsonObject>("json/info", token);
        if (info?["live"]?.GetValue<bool>() == true) throw new InvalidOperationException("WLED is already receiving realtime data. Stop the other sender first.");
        _saved = snapshot;
        await PostStateAsync(_http, new { on = true, bri = 255, tt = 0, lor = 0 }, token);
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
        await PostStateAsync(_http, restore);
        _saved = null;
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
