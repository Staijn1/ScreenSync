using System.Buffers.Binary;
using ScreenSync.Core;
using ScreenSync.App.Services;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;

int count = 0;
void Check(bool value, string description)
{
    if (!value) throw new Exception(description);
    count++; Console.WriteLine($"PASS {description}");
}
var average = new LinearAverageStrategy();
Check(average.Calculate([]) == default, "Empty input is black");
Check(average.Calculate([new(0, 0, 0), new(0, 0, 0)]) == default, "Dark scenes stay black");
Check(average.Calculate([new(255, 255, 255)]) == new Rgb(255, 255, 255), "White round-trips through linear conversion");
var mixed = average.Calculate([new(255, 0, 0), new(0, 0, 255)]);
Check(mixed.R is >= 187 and <= 188 && mixed.G == 0 && mixed.B == mixed.R, "Red and blue average in linear light, not encoded RGB");
Check(average.Calculate([new(31, 120, 200)]) == new Rgb(31, 120, 200), "Arbitrary RGB round-trips");
var smoother = new ColorSmoother();
Check(smoother.Apply(new(255, 100, 40), .016, 0, .5) == new Rgb(128, 50, 20), "Brightness cap scales every channel");
Check(smoother.Apply(default, .016, 0, 1) == default, "Zero smoothing responds immediately to darkness");
var smoothA = new ColorSmoother(); var smoothB = new ColorSmoother();
smoothA.Apply(default, .01, 100, 1); smoothB.Apply(default, .01, 100, 1);
var singleStep = smoothA.Apply(new(255, 255, 255), .1, 100, 1);
Rgb splitStep = default;
for (int i = 0; i < 10; i++) splitStep = smoothB.Apply(new(255, 255, 255), .01, 100, 1);
Check(singleStep == splitStep, "Time-based smoothing is independent of update rate");
var mapping = new UniformMapping(); var region = new ScreenRegion(-1920, 80, 3000, 500);
var zones = mapping.GetZones(region, 1000);
Check(zones.Count == 1 && zones[0].Region == region && zones[0].LedCount == 1000, "Uniform mapping preserves a region spanning negative desktop coordinates");
var leds = new Rgb[1000]; mapping.WriteZone(zones[0], new(20, 30, 40), leds);
Check(leds.All(p => p == new Rgb(20, 30, 40)), "Uniform mapping fills the entire strip");
mapping.WriteZone(new(region, 2, 3), new(1, 2, 3), leds);
Check(leds[1].R == 20 && leds[2].R == 1 && leds[4].R == 1 && leds[5].R == 20, "Zone writes leave other LED ranges untouched");
var buffer = new byte[1450]; var reconstructed = new byte[3000];
int packets = 0;
for (int first = 0; first < leds.Length; first += Ddp.LedsPerPacket)
{
    int n = Math.Min(Ddp.LedsPerPacket, leds.Length - first);
    bool final = first + n == leds.Length;
    int length = Ddp.WritePacket(buffer, leds.AsSpan(first, n), first, 7, final);
    Check(buffer[0] == (final ? 0x41 : 0x40) && buffer[1] == 7 && buffer[2] == 1 && buffer[3] == 1, $"DDP header packet {packets}");
    int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4, 4));
    int bytes = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(8, 2));
    Check(offset == first * 3 && bytes == n * 3 && length == bytes + 10 && length <= 1450, $"DDP network byte order, offsets and MTU packet {packets}");
    buffer.AsSpan(10, bytes).CopyTo(reconstructed.AsSpan(offset)); packets++;
}
Check(packets == 3 && reconstructed[6] == 1 && reconstructed[7] == 2 && reconstructed[8] == 3 && reconstructed[^1] == 40, "Multi-packet LED frame reassembles in RGB order");
using (var handler = new FakeWled())
using (var device = new WledDevice(new HttpClient(handler) { BaseAddress = new Uri("http://wled.invalid/") }, new UdpClient()))
{
    await device.BeginAsync(CancellationToken.None);
    Check(handler.Posts.Count == 1 && handler.Posts[0]["bri"]!.GetValue<int>() == 255 && handler.Posts[0]["tt"]!.GetValue<int>() == 0, "WLED starts with an immediate temporary brightness setting");
    handler.FailNextRestore = true;
    try { await device.RestoreAsync(); throw new Exception("Expected HTTP failure"); } catch (HttpRequestException) { }
    await device.RestoreAsync();
    var restored = handler.Posts[^1];
    Check(restored["on"]!.GetValue<bool>() == false && restored["bri"]!.GetValue<int>() == 77 && restored["transition"]!.GetValue<int>() == 7,
        "Restoration retains original off state, brightness and transition after a failed attempt");
    Check(restored["live"]!.GetValue<bool>() == false && restored["lor"]!.GetValue<int>() == 2 && restored["seg"]![0]!["fx"]!.GetValue<int>() == 9,
        "Restoration exits realtime and retains original override and segment effects");
    int before = handler.Posts.Count;
    await device.RestoreAsync();
    Check(handler.Posts.Count == before, "Successful restoration is idempotent");
    handler.Live = true;
    try { await device.BeginAsync(CancellationToken.None); throw new Exception("Expected active sender refusal"); }
    catch (InvalidOperationException) { }
    Check(handler.Posts.Count == before, "Existing realtime sender is not displaced");
}
Console.WriteLine($"{count} checks passed.");

sealed class FakeWled : HttpMessageHandler
{
    public List<JsonObject> Posts { get; } = [];
    public bool FailNextRestore { get; set; }
    public bool Live { get; set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Get)
            return new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("info")
                ? $"{{\"live\":{Live.ToString().ToLowerInvariant()}}}" : "{\"on\":false,\"bri\":77,\"transition\":7,\"lor\":2,\"ps\":3,\"seg\":[{\"id\":0,\"fx\":9}]}") };
        // The controller rejects chunked JSON POSTs. Check framing before reading:
        // reading/buffering JsonContent here would hide the production failure.
        if (request.Content?.Headers.ContentLength is null)
            return new(HttpStatusCode.BadRequest);
        Posts.Add(JsonNode.Parse(await request.Content.ReadAsStringAsync(token))!.AsObject());
        if (FailNextRestore) { FailNextRestore = false; return new(HttpStatusCode.ServiceUnavailable); }
        return new(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}") };
    }
}
