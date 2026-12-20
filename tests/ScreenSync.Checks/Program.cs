using System.Buffers.Binary;
using ScreenSync.Core;
using ScreenSync.App.Services;
using ScreenSync.App.Capture;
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
var spatial = new SpatialFrameRenderer(6, 2, 3, average, new HorizontalStripMapping());
Rgb red = new(255, 0, 0), green = new(0, 255, 0), blue = new(0, 0, 255);
Rgb[] screen = [red, red, green, green, blue, blue, red, red, green, green, blue, blue];
var strip = new Rgb[3];
spatial.Render(screen, strip, .016, 0, 1);
Check(strip.SequenceEqual(new[] { red, green, blue }), "Separate screen slices produce separate LED colors");
spatial.Render(screen, strip, .016, 0, .5, reverse: true);
Check(strip.SequenceEqual(new Rgb[] { new(0, 0, 128), new(0, 128, 0), new(128, 0, 0) }), "Reversal and brightness apply to every individual LED");
spatial.Render(new Rgb[12], strip, .016, 100, 1);
Check(strip[0].R > 0 && strip[0].G == 0 && strip[1].G > 0 && strip[1].B == 0 && strip[2].B > 0 && strip[2].R == 0,
    "Smoothing histories stay independent and follow screen slices after reversal");
spatial.Render(new Rgb[12], strip, .016, 0, 1);
Check(strip.All(p => p == default), "All LEDs respond immediately to black with zero smoothing");
var tall = new SpatialFrameRenderer(2, 2, 2, average, new HorizontalStripMapping());
var pair = new Rgb[2];
tall.Render(new[] { red, blue, blue, red }, pair, .016, 0, 1);
Check(pair.All(p => p == mixed), "Each LED averages its full vertical slice in linear light");
var narrow = new SpatialFrameRenderer(2, 1, 5, average, new HorizontalStripMapping());
var five = new Rgb[5];
narrow.Render(new[] { red, blue }, five, .016, 0, 1);
Check(five.SequenceEqual(new[] { red, red, red, blue, blue }), "More LEDs than screen columns reuse valid samples without black gaps");
var uneven = new SpatialFrameRenderer(5, 1, 2, average, new HorizontalStripMapping());
uneven.Render(new[] { red, red, blue, blue, blue }, pair, .016, 0, 1);
Check(pair.SequenceEqual(new[] { red, blue }), "Uneven slice widths include the final screen column without color bleed");
var single = new SpatialFrameRenderer(6, 2, 1, average, new HorizontalStripMapping());
var one = new Rgb[1];
single.Render(screen, one, .016, 0, 1);
Check(one[0] == average.Calculate(screen), "A single LED still represents the entire selected region");
Check(!SettingsStore.Parse("{}").ReverseAmbientStrip && SettingsStore.Parse("{\"ReverseAmbientStrip\":true}").ReverseAmbientStrip,
    "Strip direction defaults left-to-right and loads from saved settings");
foreach (string name in ColorStrategies.Names)
{
    var algorithm = ColorStrategies.Create(name);
    Check(algorithm.Name == name && algorithm.Calculate([]) == default && algorithm.Calculate(new Rgb[5]) == default,
        $"{name}: empty input and dark scenes stay black");
    Check(algorithm.Calculate(Enumerable.Repeat(new Rgb(31, 120, 200), 13).ToArray()) == new Rgb(31, 120, 200),
        $"{name}: uniform colors round-trip");
    Check(algorithm.Calculate([red]) == red, $"{name}: a one-sample LED slice stays valid");
}
Rgb[] highlight = [new(30, 30, 30), new(30, 30, 30), new(30, 30, 30), new(255, 255, 255)];
var highlightAverage = average.Calculate(highlight);
Check(new LuminanceWeightedStrategy(0).Calculate(highlight) == highlightAverage, "Zero highlight weighting matches the baseline");
Check(new LuminanceWeightedStrategy(1).Calculate(highlight).R > highlightAverage.R
    && new LuminanceWeightedStrategy(4).Calculate(highlight).R >= new LuminanceWeightedStrategy(1).Calculate(highlight).R,
    "Luminance weighting increasingly favors highlights");
Check(new RankedAverageStrategy(true, 25).Calculate(highlight) == new Rgb(255, 255, 255)
    && new RankedAverageStrategy(true, 100).Calculate(highlight) == highlightAverage,
    "Brightest percentile selects ranked samples and reaches the baseline at 100 percent");
Check(new RankedAverageStrategy(true, 1).Calculate([red, green, blue]) == green,
    "Brightness ranking uses luminance rather than the largest RGB channel");
Rgb[] outliers = [default, new(90, 90, 90), new(90, 90, 90), new(90, 90, 90), new(255, 255, 255)];
var unchanged = (Rgb[])outliers.Clone();
Check(new RankedAverageStrategy(false, 20).Calculate(outliers) == new Rgb(90, 90, 90)
    && outliers.SequenceEqual(unchanged), "Trimming removes both luminance extremes without mutating captured pixels");
Check(new RankedAverageStrategy(false, 0).Calculate(outliers) == average.Calculate(outliers)
    && new RankedAverageStrategy(false, 49).Calculate([red, blue]) == mixed,
    "Trim endpoints retain at least one sample even in short slices");
var dominant = new DominantColorStrategy();
Check(dominant.Calculate([red, red, blue]) == red && dominant.Calculate([blue, blue, red]) == blue,
    "Dominant color chooses the largest group and clears previous LED history");
Check(dominant.Calculate([red, blue]) == dominant.Calculate([blue, red]), "Dominant color breaks ties independently of pixel order");
Check(dominant.Calculate([new(240, 0, 0), red, blue]) == average.Calculate([new(240, 0, 0), red]),
    "Dominant color groups nearby colors and averages the winning group in linear light");
var normalizedAlgorithms = SettingsStore.Parse("{\"Strategy\":\"unknown\",\"LuminanceWeight\":9,\"BrightestPercent\":0,\"TrimPercent\":100}");
Check(normalizedAlgorithms.Strategy == ColorStrategies.Average && normalizedAlgorithms.LuminanceWeight == 4
    && normalizedAlgorithms.BrightestPercent == 1 && normalizedAlgorithms.TrimPercent == 49, "Algorithm settings fall back safely and clamp parameter ranges");
var algorithmSettings = new Settings { Strategy = ColorStrategies.Trimmed, LuminanceWeight = 2.5, BrightestPercent = 35, TrimPercent = 15 };
var restoredAlgorithms = SettingsStore.Parse(System.Text.Json.JsonSerializer.Serialize(algorithmSettings));
Check(restoredAlgorithms.Strategy == algorithmSettings.Strategy && restoredAlgorithms.LuminanceWeight == 2.5
    && restoredAlgorithms.BrightestPercent == 35 && restoredAlgorithms.TrimPercent == 15, "Algorithm selection and every parameter survive settings round-trip");
var history = new SpatialFrameRenderer(1, 2, 1, average, new HorizontalStripMapping());
history.Render(new Rgb[2], one, .016, 100, 1);
history.SetStrategy(ColorStrategies.Create(ColorStrategies.Brightest, brightestPercent: 50));
history.Render(new Rgb[] { default, new(255, 255, 255) }, one, .016, 100, 1);
Check(one[0].R is > 0 and < 255, "Live algorithm changes preserve smoothing history instead of flashing to the new target");

await Task.Run(() =>
{
    var captures = new List<SimulatedCapture>();
    var initial = new Settings { Region = new(-1920, 100, 2, 2), SmoothingMs = 0, Brightness = 100 };
    using (var source = new AmbientFrameSource(2, (r, _) =>
    {
        var capture = new SimulatedCapture(r.Width, r.Height, Enumerable.Repeat(red, r.Width * r.Height).ToArray());
        captures.Add(capture); return capture;
    }))
    {
        Check(source.Update(initial) && source.Render(pair, .016) && pair.All(p => p == red), "Ambient worker initializes and renders the selected region");
        foreach (string name in ColorStrategies.Names)
        {
            Check(!source.Update(initial with { Strategy = name }) && source.Render(pair, .016) && pair.All(p => p == red),
                $"Live switch to {name} renders without recreating capture");
        }
        Check(captures.Count == 1 && captures[0].Disposals == 0, "Algorithm switching retains the active capture resources");
        Check(source.Update(initial with { Region = new(200, -200, 4, 3) }) && source.Render(pair, .016)
            && captures.Count == 2 && captures[0].Disposals == 1 && source.Capture.SampleWidth == 4 && source.Capture.SampleHeight == 3,
            "Live region replacement rebuilds dimensions and releases the old capture once");
        Check(!source.Update(initial with { Region = new(200, -200, 4, 3), Brightness = 50 })
            && source.Render(pair, .016) && pair.All(p => p == new Rgb(128, 0, 0)), "Live brightness changes keep the replacement capture");
    }
    Check(captures.All(c => c.Disposals == 1 && c.OwnerThread == c.DisposeThread), "All capture resources are disposed once on their owning worker");
});

async Task WaitForAmbient(Func<bool> condition)
{
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (!condition())
    {
        if (DateTime.UtcNow > deadline) throw new Exception("Timed out waiting for ambient worker.");
        await Task.Delay(10);
    }
}
var liveCaptures = new System.Collections.Concurrent.ConcurrentQueue<SimulatedCapture>();
var liveSettings = new Settings { Region = new(0, 0, 2, 2), Brightness = 100, SmoothingMs = 0, UpdateHz = 120 };
var liveSession = new LightingSession(liveSettings, (r, _) =>
{
    var capture = new SimulatedCapture(r.Width, r.Height, r.Width == 2 ? new Rgb[] { default, red, new(255, 255, 255), blue } : Enumerable.Repeat(blue, r.Width * r.Height).ToArray());
    liveCaptures.Enqueue(capture); return capture;
});
using (var cancellation = new CancellationTokenSource())
using (var liveOutput = new AmbientTestOutput())
{
    await liveOutput.BeginAsync(cancellation.Token);
    var run = liveSession.RunAsync(liveOutput, _ => { }, cancellation.Token);
    try
    {
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.LastFrame)?[0] == new Rgb(188, 188, 188));
        liveSession.Update(liveSettings with { Strategy = ColorStrategies.Weighted, LuminanceWeight = 0 });
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.LastFrame)?[1] == mixed);
        liveSession.Update(liveSettings with { Strategy = ColorStrategies.Weighted, LuminanceWeight = 4 });
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.LastFrame)?[0] == new Rgb(255, 255, 255));
        Check(liveCaptures.Count == 1, "Changing a running algorithm parameter affects output without recreating capture");
        liveSession.Update(liveSettings with { Strategy = ColorStrategies.Brightest });
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.LastFrame)?[0] == new Rgb(255, 255, 255));
        Check(liveCaptures.Count == 1, "Running ambient session switches algorithm on the next frames without restarting capture");
        liveSession.SetSelectingRegion(true);
        int sent = Volatile.Read(ref liveOutput.Sends);
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.Sends) >= sent + 3);
        var firstCapture = liveCaptures.First();
        int captured = Volatile.Read(ref firstCapture.Reads);
        sent = Volatile.Read(ref liveOutput.Sends);
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.Sends) >= sent + 3);
        Check(Volatile.Read(ref firstCapture.Reads) == captured && liveOutput.LastFrame![0] == new Rgb(255, 255, 255),
            "Region selection freezes captured colors while continuing WLED keepalive frames");
        liveSession.SetSelectingRegion(false);
        await WaitForAmbient(() => Volatile.Read(ref firstCapture.Reads) > captured);
        Check(liveCaptures.Count == 1, "Cancelling selection resumes the existing region");
        liveSession.Update(liveSettings with { Region = new(-100, 200, 4, 1), Strategy = ColorStrategies.Dominant });
        await WaitForAmbient(() => Volatile.Read(ref liveOutput.LastFrame)?.All(p => p == blue) == true);
        Check(liveCaptures.Count == 2 && firstCapture.Disposals == 1 && liveOutput.Begins == 1 && liveOutput.Restores == 0,
            "Live region change replaces capture and colors without releasing or reacquiring WLED");
    }
    finally { cancellation.Cancel(); await run.WaitAsync(TimeSpan.FromSeconds(5)); await liveOutput.RestoreAsync(); }
    Check(liveCaptures.All(c => c.Disposals == 1 && c.OwnerThread == c.DisposeThread) && liveOutput.Restores == 1,
        "Stopping after live edits disposes worker captures and permits one final WLED restoration");
}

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
for (int i = 0; i < leds.Length; i++) leds[i] = new((byte)(i % 256), (byte)(i / 256), (byte)(255 - i % 256));
for (int first = 0; first < leds.Length; first += Ddp.LedsPerPacket)
{
    int n = Math.Min(Ddp.LedsPerPacket, leds.Length - first);
    Ddp.WritePacket(buffer, leds.AsSpan(first, n), first, 8, first + n == leds.Length);
    buffer.AsSpan(10, n * 3).CopyTo(reconstructed.AsSpan(first * 3));
}
Check(Enumerable.Range(0, leds.Length).All(i => reconstructed[i * 3] == leds[i].R && reconstructed[i * 3 + 1] == leds[i].G && reconstructed[i * 3 + 2] == leds[i].B),
    "DDP preserves every distinct LED color across packet boundaries");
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
// Literal fixture positions come from the Kunos pack4/wchar16 SDK layouts,
// independent of the parser's implementation. No game or WLED is contacted.
var physics = new byte[24]; var graphics = new byte[1532]; var info = new byte[416];
void Put(byte[] target, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(target.AsSpan(offset, 4), value);
Put(physics, 16, 4); Put(physics, 20, 8000); Put(graphics, 4, 2); Put(info, 412, 10000);
System.Text.Encoding.Unicode.GetBytes("test_car\0").CopyTo(info, 68);
for (int i = 0; i <= 6; i++)
{
    Put(graphics, 268, i);
    var acFrame = KunosTelemetryParser.Parse(RacingGame.AssettoCorsa, physics, graphics, info);
    Check(acFrame.DriverFlag == (RaceFlag)i && acFrame.Gear == 3 && acFrame.Rpm == 8000 && acFrame.MaxRpm == 10000 && acFrame.Car == "test_car" && acFrame.Live, $"AC fixture reads flag {i}, gear and static car identity at documented offsets");
}
for (int i = 0; i <= 8; i++)
{
    Put(graphics, 1224, i);
    Check(KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics, info).DriverFlag == (RaceFlag)i, $"ACC fixture reads flag {i} at its distinct graphics offset");
}
Put(graphics, 1224, 1); Put(graphics, 1504, 1); Put(graphics, 1512, 1); Put(graphics, 1528, 1);
var raceFrame = KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics, info);
Check(raceFrame.YellowSectors == 5 && TelemetryRenderer.Flag(raceFrame) == RaceFlag.Red, "ACC sector flags and global red are independent of the driver flag");
Put(graphics, 1528, 0); Put(graphics, 1500, 1); Put(graphics, 1524, 1);
raceFrame = KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics, info);
Check(raceFrame.GlobalFlag == RaceFlag.Yellow && TelemetryRenderer.Flag(raceFrame) == RaceFlag.Blue, "Driver flag overrides global yellow; yellow precedes global chequered");
Put(graphics, 4, 1);
Check(!KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics, info).Live, "Replay is not live driving");
Put(graphics, 4, 3);
Check(!KunosTelemetryParser.Parse(RacingGame.AssettoCorsa, physics, graphics, info).Live, "Paused AC is not live driving");
Put(graphics, 4, 2); Put(graphics, 1256, 1);
Check(!KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics, info).Live, "ACC setup menu is not live driving");
try { KunosTelemetryParser.Parse(RacingGame.Competizione, physics, graphics.AsSpan(0, 272), info); throw new Exception("Expected layout refusal"); }
catch (System.IO.InvalidDataException) { Check(true, "ACC refuses truncated/AC-sized graphics data"); }
Put(info, 412, 0);
try { KunosTelemetryParser.Parse(RacingGame.AssettoCorsa, physics, graphics, info); throw new Exception("Expected invalid RPM refusal"); }
catch (System.IO.InvalidDataException) { Check(true, "Invalid maximum RPM cannot drive lighting"); }

raceFrame = new(RacingGame.Competizione, "test_car", 9000, 10000, 3, true);
var gameIntegrationSettings = new GameIntegrationSettings();
var rendered = new Rgb[120];
foreach (var flag in Enum.GetValues<RaceFlag>())
{
    TelemetryRenderer.Render(raceFrame with { DriverFlag = flag }, gameIntegrationSettings, rendered, 0);
    Check(rendered.All(c => c.R <= 51 && c.G <= 51 && c.B <= 51) && (flag == RaceFlag.None ? rendered.Skip(60).All(c => c == default) : rendered.Skip(60).Any(c => c != default)), $"Flag {flag} respects its zone and 20% brightness cap");
}
TelemetryRenderer.Render(raceFrame, gameIntegrationSettings, rendered, 0);
var rpmOnly = rendered.ToArray();
TelemetryRenderer.Render(raceFrame with { DriverFlag = RaceFlag.Yellow }, gameIntegrationSettings, rendered, 0);
Check(rendered.Take(60).SequenceEqual(rpmOnly.Take(60)), "Flags never alter the simultaneous RPM zone");
var forward = rendered.ToArray();
TelemetryRenderer.Render(raceFrame with { DriverFlag = RaceFlag.Yellow }, gameIntegrationSettings with { Reverse = true }, rendered, 0);
Check(rendered.SequenceEqual(forward.Reverse()), "Reversing maps the entire strip including both zones");
TelemetryRenderer.Render(raceFrame with { DriverFlag = RaceFlag.Blue }, gameIntegrationSettings with { SwapSides = true, RpmPercent = 30 }, rendered, 0);
Check(rendered.Take(84).All(c => c.B == 51) && rendered.Skip(84).Any(c => c.R > 0), "Swapped 30/70 layout uses the correct nonoverlapping ranges");
TelemetryRenderer.Render(raceFrame with { YellowSectors = 2 }, gameIntegrationSettings, rendered, 0);
Check(rendered.Skip(60).Take(20).All(c => c == default) && rendered.Skip(80).Take(20).All(c => c.R == 18) && rendered.Skip(100).All(c => c == default), "Sector-only yellow lights only the corresponding dim third");
TelemetryRenderer.Render(raceFrame with { Live = false }, gameIntegrationSettings, rendered, 0);
Check(rendered.All(c => c == default), "Inactive telemetry clears the complete frame");
foreach (int n in new[] { 1, 2, 3, 7, 121 })
{
    var odd = new Rgb[n];
    TelemetryRenderer.Render(raceFrame with { DriverFlag = RaceFlag.Yellow }, gameIntegrationSettings, odd, 0);
    Check(n == 1 ? odd[0] == default : odd.Any(c => c.R > 0), $"Renderer safely handles {n} LEDs");
}
foreach (int gear in new[] { -1, 0, 3, 6 })
{
    var f = raceFrame with { Gear = gear, Rpm = 9800 };
    TelemetryRenderer.Render(f, gameIntegrationSettings, rendered, 0); var high = rendered.ToArray();
    TelemetryRenderer.Render(f, gameIntegrationSettings, rendered, .25);
    Check(gear == 3 ? !rendered.SequenceEqual(high) : rendered.SequenceEqual(high), $"Shift pulse is correctly gated in gear {gear}");
}
var profiles = new Dictionary<string, RpmProfile> { [GameIntegrationSettings.ProfileKey(raceFrame.Game, raceFrame.Car)] = new() { ShiftRpm = 8500, GearShiftRpm = new() { [3] = 8200 } } };
var configured = gameIntegrationSettings with { Profiles = profiles };
Check(TelemetryRenderer.ShiftRpm(raceFrame, configured.Profile(raceFrame)) == 8200 && TelemetryRenderer.ShiftRpm(raceFrame with { Gear = 4 }, configured.Profile(raceFrame)) == 8500, "Gear override precedes car override and estimated RPM");
Check(configured.Profile(raceFrame with { Game = RacingGame.AssettoCorsa }).ShiftRpm == 0, "Same car name in another game keeps an independent profile");
var oldSettings = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"Host\":\"ambient.local\",\"Brightness\":45}")!;
Check(oldSettings.Host == "ambient.local" && oldSettings.Brightness == 45 && !oldSettings.GameIntegration.AutoStart && oldSettings.GameIntegration.RpmBrightness == 20, "Legacy settings preserve Ambient Lighting and add safe Game Integration defaults");
var roundTrip = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(oldSettings with { GameIntegration = configured }))!;
Check(roundTrip.GameIntegration.Profile(raceFrame).GearShiftRpm[3] == 8200, "Per-game/car/gear settings survive JSON round-trip");
var previousJson = new JsonObject
{
    ["Host"] = "ambient.local",
    ["Brightness"] = 45,
    ["Desk"] = System.Text.Json.JsonSerializer.SerializeToNode(configured with { Host = "telemetry.local", AutoStart = true })
};
var migrated = SettingsStore.Parse(previousJson.ToJsonString());
Check(migrated.Host == "ambient.local" && migrated.Brightness == 45 && migrated.GameIntegration.Host == "telemetry.local" && migrated.GameIntegration.AutoStart && migrated.GameIntegration.Profile(raceFrame).GearShiftRpm[3] == 8200,
    "Migrating the previous settings key preserves both output addresses, auto-start and car profiles");
var migratedJson = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(migrated))!.AsObject();
Check(migratedJson.ContainsKey(nameof(Settings.GameIntegration)) && !migratedJson.ContainsKey("Desk"), "Saved settings emit only the functional GameIntegration key");
previousJson[nameof(Settings.GameIntegration)] = System.Text.Json.JsonSerializer.SerializeToNode(new GameIntegrationSettings { Host = "current.local" });
Check(SettingsStore.Parse(previousJson.ToJsonString()).GameIntegration.Host == "current.local", "The current settings key takes priority when both schema versions are present");
var migratedMusic = SettingsStore.Parse("""{"Host":"ambient.local","GameIntegration":{"Host":"game.local"},"MusicSync":{"UseGameStrip":true,"Preset":12}}""");
Check(migratedMusic.MusicSync is { Host: "game.local", Preset: 12 }, "The previous Music Sync strip choice migrates to a standalone WLED address");
Check(migratedMusic.MusicSyncOutputs is [{ Host: "game.local", Preset: 12 }], "Existing Music Sync settings migrate to the first output");
var twoMusicOutputs = SettingsStore.Parse("""{"MusicSyncOutputs":[{"Host":"desk.local","Preset":12},{"Host":"ceiling.local","Preset":18,"GainMode":2}]}""");
Check(twoMusicOutputs.MusicSyncOutputs is
    [{ Host: "desk.local", Preset: 12 }, { Host: "ceiling.local", Preset: 18, GainMode: MusicGainMode.Vivid }],
    "Music Sync preserves independent settings for two outputs");
var discoveredWled = new WledTarget("192.0.2.1", "Desk", "desk.local");
Check(discoveredWled.Matches("DESK.local.") && discoveredWled.Matches("192.0.2.1") && !discoveredWled.Matches("ceiling.local"),
    "Discovery matches a saved WLED hostname or IPv4 address to the same device");

var source = new SimulatedTelemetry { Value = new("run1", true, raceFrame, "Live driving") };
var output = new SimulatedOutput();
int connects = 0;
using (var integration = new GameIntegrationController(gameIntegrationSettings, _ => { }, source, (_, _) => { connects++; return Task.FromResult<IWledOutput>(output); }))
{
    await integration.StepAsync();
    Check(connects == 0 && integration.Snapshot().State == "OFF", "Manual Game Integration does not connect or start merely because a game is live");
    source.Value = source.Value with { Frame = raceFrame with { Live = false } };
    integration.Start(); await integration.StepAsync();
    Check(connects == 0 && integration.Snapshot().State == "WAITING", "Armed Game Integration waits without taking WLED ownership outside live driving");
    source.Value = source.Value with { Frame = raceFrame };
    await integration.StepAsync(); await integration.StepAsync();
    Check(output.Begins == 1 && output.Sends == 2 && integration.Snapshot().State == "LIVE", "Live frames acquire WLED once and send independently of screen capture");
    source.Value = source.Value with { Frame = raceFrame with { Live = false } };
    await integration.StepAsync();
    Check(output.Restores == 1 && !output.HasSavedState && integration.Snapshot().State == "WAITING", "Pause/stale telemetry restores WLED while Game Integration stays armed");
    source.Value = source.Value with { Frame = raceFrame };
    await integration.StepAsync();
    Check(output.Begins == 2, "Returning to live driving acquires a fresh WLED snapshot");
    integration.Stop(); await integration.StepAsync();
    Check(!output.HasSavedState && integration.Snapshot().State == "OFF", "Manual Stop restores Game Integration without stopping another output");
    integration.Update(gameIntegrationSettings with { AutoStart = true }); await integration.StepAsync();
    Check(!output.HasSavedState, "Stop suppresses automatic restart during the same game launch");
    source.Value = source.Value with { RunKey = "run2" }; await integration.StepAsync();
    Check(output.HasSavedState && integration.Snapshot().State == "LIVE", "A new game launch re-enables opt-in Game Integration auto-start");
    source.Value = new("", false, null, "Waiting for game"); await integration.StepAsync();
    Check(!output.HasSavedState, "Game exit restores the previous WLED state");
    source.Value = new("run3", true, raceFrame, "Live driving"); await integration.StepAsync();
    output.FailSend = true; output.FailRestore = true; await integration.StepAsync();
    Check(integration.Snapshot().RestorePending && integration.Snapshot().State == "ERROR", "Send/restore failure retains ownership and reports a retryable error");
    int before = output.Begins; integration.Start(); await integration.StepAsync();
    Check(output.Begins == before, "Unrestored state blocks a new session and snapshot overwrite");
    output.FailRestore = false; output.FailSend = false; await integration.RetryRestoreAsync();
    Check(!integration.Snapshot().RestorePending && !output.HasSavedState, "Explicit retry restores the retained Game Integration snapshot");
    integration.Test(); await integration.StepAsync();
    Check(output.HasSavedState && integration.Snapshot().Testing, "Explicit LED test takes temporary Game Integration ownership");
    integration.Stop(); await integration.StepAsync();
    Check(!output.HasSavedState && !integration.Snapshot().Testing, "Stopping an LED test restores Game Integration");
}
var modeStarts = new (string Name, Func<WledDevice, Task> Start)[]
{
    ("Ambient Lighting", device => device.BeginAsync(CancellationToken.None)),
    ("Game Integration", device => device.BeginAsync(CancellationToken.None)),
    ("Music Sync", device => device.BeginMusicAsync(12, CancellationToken.None))
};
foreach (var active in modeStarts)
foreach (var competing in modeStarts.Where(mode => mode.Name != active.Name))
{
    using var firstHandler = new FakeWled();
    using var secondHandler = new FakeWled();
    using var first = new WledDevice(new HttpClient(firstHandler) { BaseAddress = new Uri("http://192.0.2.1/") }, new UdpClient());
    using var second = new WledDevice(new HttpClient(secondHandler) { BaseAddress = new Uri("http://192.0.2.1/") }, new UdpClient());
    await active.Start(first);
    try { await competing.Start(second); throw new Exception("Expected duplicate controller refusal"); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("already in use"))
    {
        Check(first.HasSavedState && firstHandler.Posts.Count == 1 && !second.HasSavedState && secondHandler.Posts.Count == 0,
            $"{competing.Name} cannot change a strip owned by {active.Name}");
    }
    await first.RestoreAsync();
    await competing.Start(second);
    await second.RestoreAsync();
    Check(secondHandler.Posts.Count == 2, $"{competing.Name} can start after {active.Name} restores the strip");
}
using (var musicHandler = new FakeWled())
using (var ambientHandler = new FakeWled())
using (var musicDevice = new WledDevice(new HttpClient(musicHandler) { BaseAddress = new Uri("http://192.0.2.1/") }, new UdpClient()))
using (var ambientDevice = new WledDevice(new HttpClient(ambientHandler) { BaseAddress = new Uri("http://192.0.2.2/") }, new UdpClient()))
{
    var presets = await musicDevice.ReadPresetsAsync(CancellationToken.None);
    Check(presets.Select(preset => (preset.Id, preset.Name)).SequenceEqual([(1, "Existing"), (250, "Last preset"), (199, "Preset 199"), (12, "Spectrum")]) &&
        musicHandler.Posts.Count == 0,
        "Music Sync sorts all saved presets by display name, including sparse and unnamed slots");
    var spectrumPreset = presets.Single(preset => preset.Id == 12);
    Check(presets.Where(preset => !preset.RequiresMatrix).Select(preset => preset.Id).SequenceEqual([1, 250, 199]) &&
        !new WledPresetEffect(252, "Strip and matrix", "Speed;;;12f").RequiresMatrix,
        "Music Sync hides 2D-only presets, including mixed presets that contain a 2D-only effect, while keeping strip-compatible effects");
    Check(spectrumPreset.Effects.Select(effect => effect.Name).SequenceEqual(["GEQ", "Juggles"]) &&
        WledEffectGuide.Describe(spectrumPreset.Effects[0]) is { Layout: "Requires a 2D matrix.", Audio: var geqAudio } &&
        geqAudio.Contains("bass to treble"),
        "Effect help uses active segment effect IDs, including multi-effect presets, and WLED's layout flag");
    Check(WledEffectGuide.Describe(presets.Single(preset => preset.Id == 199).Effects.Single()).Description.Contains("travels outward"),
        "Effect help identifies DJ Light by the controller's effect name even when the preset has no name");
    var firmwareOnly = WledEffectGuide.Describe(new(251, "Example", "Travel speed,!,Fade;;!;2v"));
    Check(firmwareOnly.Audio == "Overall volume." && firmwareOnly.Layout == "Requires a 2D matrix." &&
        firmwareOnly.Controls == "Travel speed, Fade", "Unlisted effects use the controller's metadata without inventing a description");
    Check(WledEffectGuide.ParseCatalog(File.ReadLines(Path.Combine(AppContext.BaseDirectory, "wled-effect-research.md"))).Count == 37,
        "The bundled WLED effect guide covers all 37 installed reactive effects");
    await musicDevice.BeginMusicAsync(12, CancellationToken.None);
    await ambientDevice.BeginAsync(CancellationToken.None);
    var applied = musicHandler.Posts.Single();
    Check(musicDevice.HasSavedState && ambientDevice.HasSavedState && applied["ps"]!.GetValue<int>() == 12 &&
        applied["udpn"]!["nn"]!.GetValue<bool>() && applied["live"] is null, "Music Sync applies its preset locally while another strip runs Ambient Lighting");
    await musicDevice.ChangeMusicPresetAsync(13, CancellationToken.None);
    Check(musicDevice.HasSavedState && musicHandler.Posts[^1]["ps"]!.GetValue<int>() == 13,
        "Music Sync switches presets under the original controller ownership");
    await musicDevice.ChangeMusicColorAsync(0, new(18, 220, 91), CancellationToken.None);
    Check(musicDevice.HasSavedState && musicHandler.Posts[^1]["seg"]!["col"]![0]![1]!.GetValue<int>() == 220 &&
        musicHandler.Posts[^1]["udpn"]!["nn"]!.GetValue<bool>(),
        "A live color write targets the primary color without broadcasting or replacing the saved state");
    musicHandler.EffectState = """
        {"ps":13,"mainseg":1,"pl":-1,"seg":[{"id":0,"stop":0,"fx":155},{"id":1,"start":0,"stop":60,"on":true,"fx":155,"sx":42,"ix":90,"col":[[10,20,30,0]]}]}
        """;
    var activeEffect = await musicDevice.ReadMusicStateAsync(13, CancellationToken.None);
    var freqmap = activeEffect.Segments.Single();
    Check(activeEffect.PrimaryColor == new Rgb(10, 20, 30) && activeEffect.MainSegment == 1 &&
        WledEffectTuning.Controls(freqmap.Effect).Select(control => (control.Key, control.Label)).SequenceEqual([("sx", "Fade rate"), ("ix", "Starting color")]) &&
        freqmap.Values["sx"] == 42, "Freqmap's live controls use the active segment values and slot labels reported by WLED");
    var controls = WledEffectTuning.Controls(new(252, "Example", ",!,Detail,,Fine tuning,Reverse;;!;1f"));
    Check(controls.Select(control => control.Key).SequenceEqual(["ix", "c1", "c3", "o1"]) &&
        controls[0].Label == "Effect intensity" && controls[2].Maximum == 31 && controls[3].IsSwitch,
        "Effect metadata preserves positional gaps and distinguishes slider ranges from switches");
    await musicDevice.ChangeMusicEffectAsync(freqmap.Id, new Dictionary<string, int> { ["sx"] = 128, ["o1"] = 1 }, CancellationToken.None);
    var tune = musicHandler.Posts[^1];
    Check(tune["seg"]!["id"]!.GetValue<int>() == 1 && tune["seg"]!["sx"]!.GetValue<int>() == 128 &&
        tune["seg"]!["o1"]!.GetValue<bool>() && tune["seg"]!["fx"] is null && tune["ps"] is null &&
        tune["udpn"]!["nn"]!.GetValue<bool>(), "Live tuning patches only the requested segment controls");
    await musicDevice.ChangeMusicEffectAsync(freqmap.Id, freqmap.Values, CancellationToken.None);
    Check(musicHandler.Posts[^1]["seg"]!["sx"]!.GetValue<int>() == 42, "Reset can reapply the loaded preset values without reloading the effect");
    int savedCopy = await musicDevice.SaveMusicPresetCopyAsync("Freqmap tuned", CancellationToken.None);
    int copiedSlot = musicHandler.Posts[^1]["psave"]!.GetValue<int>();
    var updatedPresets = await musicDevice.ReadPresetsAsync(CancellationToken.None);
    Check(savedCopy == 2 && copiedSlot == 2 && updatedPresets.Any(preset => preset is { Id: 2, Name: "Freqmap tuned" }) &&
        updatedPresets.Any(preset => preset is { Id: 1, Name: "Existing" }) && musicDevice.HasSavedState,
        "Saving a tuned copy uses a free slot, verifies readback, and retains the original restoration snapshot");
    musicHandler.ExtraSegment = true;
    await musicDevice.RestoreAsync();
    await ambientDevice.RestoreAsync();
    var musicRestored = musicHandler.Posts[^1];
    Check(musicRestored["seg"]![0]!["fx"]!.GetValue<int>() == 9 && musicRestored["seg"]![0]!["sx"]!.GetValue<int>() == 17 && musicRestored["ps"] is null &&
        musicRestored["seg"]![1]!["id"]!.GetValue<int>() == 1 && musicRestored["seg"]![1]!["stop"]!.GetValue<int>() == 0 &&
        musicRestored["udpn"]!["nn"]!.GetValue<bool>(), "Music Sync restores captured segments and removes preset-added segments without notifying the other strip");
}
{
    long clock = 0;
    var analysis = new AudioSyncAnalysis(48000, () => clock);
    byte[] packet = new byte[AudioSyncAnalysis.PacketSize];
    analysis.WritePacket(packet);
    Check(packet.Length == 44 && packet.AsSpan(0, 6).SequenceEqual("00002\0"u8) && packet[17] == 1 &&
        packet[18..34].All(value => value == 0) && BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(36)) == 0.001f,
        "Audio Sync sends the WLED beta's correctly framed silent v2 packet");

    var samples = new float[8192];
    for (int i = 0; i < samples.Length / 2; i++)
        samples[i * 2] = samples[i * 2 + 1] = 0.3f * MathF.Sin(2 * MathF.PI * 1000 * i / 48000);
    analysis.Add(samples, 2);
    analysis.WritePacket(packet);
    Check(BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(8)) > 0 &&
        Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(40)) - 1000) < 24 &&
        packet[18 + 7] > 100 && packet[18] == 0 && packet[17] == 2,
        "A 1 kHz stereo playback signal produces volume and WLED GEQ band 7");
    clock = 150;
    analysis.WritePacket(packet);
    Check(BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(8)) == 0, "Audio Sync stops reporting new peaks when WASAPI goes idle");
    for (int i = 0; i < 50; i++)
    {
        clock += 20;
        analysis.WritePacket(packet);
    }
    Check(BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(12)) == 0 && packet[18..34].All(level => level == 0),
        "Silence clears the last spectrum when WASAPI stops delivering samples");

    analysis.UpdateTuning(new() { Gain = 0.1f, Squelch = 0 });
    analysis.Add(samples, 2);
    clock += 20;
    analysis.WritePacket(packet);
    float quiet = BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(8));
    analysis.UpdateTuning(new() { Gain = 1, Squelch = 0 });
    analysis.Add(samples, 2);
    clock += 20;
    analysis.WritePacket(packet);
    Check(quiet > 0 && BinaryPrimitives.ReadSingleLittleEndian(packet.AsSpan(8)) > quiet * 5,
        "Live gain edits affect the same audio analyzer without restarting capture");
}
Check(Math.Abs(ScreenSync.App.AudioSpectrum.Smooth(0, 1, 1000d / 60) - 0.55) < 0.001 &&
    Math.Abs(ScreenSync.App.AudioSpectrum.Smooth(1, 0, 1000d / 60) - 0.80) < 0.001,
    "Spectrum display uses WLED's asymmetric rise and fall rates");
using (var firstMusicHandler = new FakeWled())
using (var secondMusicHandler = new FakeWled())
using (var firstMusic = new WledDevice(new HttpClient(firstMusicHandler) { BaseAddress = new Uri("http://192.0.2.1/") }, new UdpClient()))
using (var secondMusic = new WledDevice(new HttpClient(secondMusicHandler) { BaseAddress = new Uri("http://192.0.2.2/") }, new UdpClient()))
{
    await firstMusic.BeginMusicAsync(12, CancellationToken.None);
    await secondMusic.BeginMusicAsync(25, CancellationToken.None);
    await firstMusic.ChangeMusicPresetAsync(13, CancellationToken.None);
    await firstMusic.RestoreAsync();
    Check(firstMusicHandler.Posts[1]["ps"]!.GetValue<int>() == 13 && !firstMusic.HasSavedState &&
        secondMusicHandler.Posts.Single()["ps"]!.GetValue<int>() == 25 && secondMusic.HasSavedState,
        "Two Music Sync outputs keep their own presets and can stop independently");
    await secondMusic.RestoreAsync();
}
// Exercise real Windows named mappings under isolated test names, never the
// game's maps, with a deterministic process probe and clock.
string mapPrefix = $"Local\\ScreenSync.Tests.{Guid.NewGuid():N}_";
using (var pm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(mapPrefix + "physics", 24))
using (var gm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(mapPrefix + "graphics", 1532))
using (var sm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(mapPrefix + "static", 416))
using (var pv = pm.CreateViewAccessor())
using (var gv = gm.CreateViewAccessor())
using (var sv = sm.CreateViewAccessor())
{
    long now = 0;
    (RacingGame Game, string Key, bool Ambiguous) detected = (RacingGame.Competizione, "acc1", false);
    Put(info, 412, 10000); Put(graphics, 1256, 0); Put(graphics, 4, 2);
    pv.WriteArray(0, physics, 0, physics.Length); gv.WriteArray(0, graphics, 0, graphics.Length); sv.WriteArray(0, info, 0, info.Length);
    using var reader = new GameTelemetry(_ => detected, () => now, _ => mapPrefix);
    Check(reader.Read(RacingGame.Auto).Frame?.Live == false, "New mappings wait for advancing packets before claiming live data");
    pv.Write(0, 1); gv.Write(0, 1); now = 50;
    Check(reader.Read(RacingGame.Auto).Frame?.Live == true, "Advancing physics and graphics packets activate real mapping reads");
    now = 1100; pv.Write(0, 2);
    Check(reader.Read(RacingGame.Auto).Frame?.Live == false, "Stale graphics invalidates live physics within one second");
    gv.Write(0, 2); now = 1150;
    Check(reader.Read(RacingGame.Auto).Frame?.Live == true, "Fresh packets resume after a telemetry stall");
    now = 2200; gv.Write(0, 3);
    Check(reader.Read(RacingGame.Auto).Frame?.Live == false, "Stale physics invalidates live graphics within one second");
    pv.Write(0, 3); gv.Write(4, 1); now = 2250;
    Check(reader.Read(RacingGame.Auto).Frame?.Live == false, "Fresh replay packets never count as live driving");
    now = 3000; detected = (RacingGame.Auto, "", true);
    var ambiguous = reader.Read(RacingGame.Auto);
    Check(!ambiguous.GamePresent && ambiguous.Frame is null && ambiguous.Message.Contains("Multiple games"), "Simultaneous AC and ACC are refused instead of guessing shared-map ownership");
    now = 3600; detected = (RacingGame.Competizione, "acc2", false);
    var filtered = reader.Read(RacingGame.AssettoCorsa);
    Check(filtered.Frame is null && !filtered.GamePresent && filtered.RunKey == "acc2", "Manual selection ignores other games without treating a filter change as a new launch");
    now = 4200; detected = (RacingGame.Auto, "", false);
    Check(!reader.Read(RacingGame.Auto).GamePresent, "Game exit closes mappings even when an external handle keeps them alive");
}
// EVO publishes the rev limit in physics and the car ID and flags in graphics.
string evoPrefix = $"Local\\ScreenSync.Evo.{Guid.NewGuid():N}_";
using (var pm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(evoPrefix + "physics", 4096))
using (var gm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(evoPrefix + "graphics", 8192))
using (var pv = pm.CreateViewAccessor())
using (var gv = gm.CreateViewAccessor())
{
    pv.Write(16, 4); pv.Write(20, 8500); pv.Write(588, 9000);
    gv.Write(4, 2); gv.Write(2404, 4); gv.Write(2408, 3);
    var carId = System.Text.Encoding.UTF8.GetBytes("evo_test_car\0");
    gv.WriteArray(3086, carId, 0, carId.Length);

    long now = 0;
    var detected = (RacingGame.AssettoCorsaEvo, "evo1", false);
    using var reader = new GameTelemetry(_ => detected, () => now,
        game => game == RacingGame.AssettoCorsaEvo ? evoPrefix : mapPrefix);
    Check(!reader.Read(RacingGame.AssettoCorsa).GamePresent, "A legacy selection ignores EVO");
    Check(reader.Read(RacingGame.Auto).Frame?.Live == false, "Automatic detection recognizes EVO and waits for fresh packets");
    pv.Write(0, 1); gv.Write(0, 1); now = 50;
    var evo = reader.Read(RacingGame.AssettoCorsaEvo).Frame;
    Check(evo is { Game: RacingGame.AssettoCorsaEvo, Live: true, Car: "evo_test_car", Rpm: 8500, MaxRpm: 9000, Gear: 3,
        DriverFlag: RaceFlag.Blue, GlobalFlag: RaceFlag.Red } && TelemetryRenderer.Flag(evo) == RaceFlag.Red,
        "EVO decodes live telemetry and flag priority without a legacy static map");
    var evoOutput = new SimulatedOutput();
    using var integration = new GameIntegrationController(new() { AutoStart = true }, _ => { }, reader,
        (_, _) => Task.FromResult<IWledOutput>(evoOutput));
    await integration.StepAsync();
    Check(evoOutput.HasSavedState && integration.Snapshot().State == "LIVE", "Fresh EVO telemetry auto-starts WLED output");

    gv.Write(4, 3); gv.Write(0, 2); pv.Write(588, -1); pv.Write(0, 2); now = 100;
    await integration.StepAsync();
    Check(!evoOutput.HasSavedState && evoOutput.Restores == 1, "EVO pause restores WLED immediately even with an invalid physics sample");
    gv.Write(4, 2); gv.Write(0, 3); pv.Write(588, 9000); pv.Write(0, 3); now = 150;
    await integration.StepAsync();
    Check(evoOutput.HasSavedState, "EVO resumes WLED output with fresh packets");
    now = 1150;
    await integration.StepAsync();
    Check(!evoOutput.HasSavedState && evoOutput.Restores == 2, "Stale EVO packets restore WLED");
    detected = (RacingGame.Auto, "", false); now = 1650;
    Check(!reader.Read(RacingGame.Auto).GamePresent, "EVO exit wins over lingering shared-memory maps");
}

// Exercise the actual named-map reader -> controller -> renderer chain during
// an engine-stop transition, without sending anything to a physical controller.
foreach (var game in new[] { RacingGame.AssettoCorsa, RacingGame.Competizione })
{
    string enginePrefix = $"Local\\ScreenSync.EngineStop.{Guid.NewGuid():N}_";
    using var pm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(enginePrefix + "physics", 24);
    using var gm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(enginePrefix + "graphics", 1532);
    using var sm = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(enginePrefix + "static", 416);
    using var pv = pm.CreateViewAccessor(); using var gv = gm.CreateViewAccessor(); using var sv = sm.CreateViewAccessor();
    pv.Write(16, 2); pv.Write(20, 8000); gv.Write(4, 2);
    gv.Write(game == RacingGame.AssettoCorsa ? 268 : 1224, (int)RaceFlag.Yellow);
    sv.Write(412, 8750); var carBytes = System.Text.Encoding.Unicode.GetBytes("engine_stop_car\0"); sv.WriteArray(68, carBytes, 0, carBytes.Length);
    long engineTime = 0; int enginePacket = 0;
    var engineDetected = (Game: game, Key: "engine-run", Ambiguous: false);
    using var engineSource = new GameTelemetry(_ => engineDetected, () => engineTime, _ => enginePrefix);
    var engineOutput = new SimulatedOutput();
    using var engineIntegration = new GameIntegrationController(new() { Host = "unused.invalid" }, _ => { }, engineSource, (_, _) => Task.FromResult<IWledOutput>(engineOutput));
    async Task EngineStep(int rpm, int maximum)
    {
        pv.Write(20, rpm); sv.Write(412, maximum); enginePacket++; pv.Write(0, enginePacket); gv.Write(0, enginePacket); engineTime += 50;
        await engineIntegration.StepAsync();
    }
    engineIntegration.Start(); await engineIntegration.StepAsync();
    await EngineStep(8000, 8750);
    Check(engineIntegration.Snapshot().State == "LIVE", $"{game}: engine-stop regression starts with active integration");
    await EngineStep(0, 8750);
    var zero = engineIntegration.Snapshot();
    Check(zero.State == "LIVE" && zero.Enabled && zero.Preview.Take(60).All(c => c == default) && zero.Preview.Skip(60).Any(c => c.R > 0), $"{game}: zero RPM keeps flags active and integration armed");
    int stallBegins = engineOutput.Begins, stallRestores = engineOutput.Restores;
    var stallStates = new List<string>();
    for (int sample = 0; sample < 20; sample++)
    {
        await EngineStep(sample % 3 == 0 ? -120 : 80, 8750);
        stallStates.Add(engineIntegration.Snapshot().State);
    }
    Check(stallStates.All(state => state == "LIVE") && engineOutput.Begins == stallBegins && engineOutput.Restores == stallRestores,
        $"{game}: stalled RPM oscillating around zero must keep one WLED session without restore flashes (states: {string.Join(",", stallStates)}; acquisitions {engineOutput.Begins - stallBegins}, restores {engineOutput.Restores - stallRestores})");
    await EngineStep(0, 0);
    var transient = engineIntegration.Snapshot();
    Check(transient.State == "LIVE" && transient.Enabled && engineOutput.HasSavedState && engineOutput.Restores == stallRestores && transient.Preview.Take(60).All(c => c == default),
        $"{game}: one invalid sample holds WLED ownership with RPM dark instead of restoring");
    engineTime += 1000; await EngineStep(0, 0);
    Check(engineIntegration.Snapshot().State == "WAITING" && engineIntegration.Snapshot().Enabled && !engineOutput.HasSavedState,
        $"{game}: sustained invalid data restores after the bounded one-second grace period");
    await EngineStep(0, 8750); await EngineStep(0, 8750);
    Check(engineIntegration.Snapshot().State == "LIVE" && engineIntegration.Snapshot().Enabled, $"{game}: valid zero-RPM telemetry resumes without manual Start");
    await EngineStep(3000, 8750);
    Check(engineIntegration.Snapshot().State == "LIVE", $"{game}: restarting the engine continues the same enabled integration");
    gv.Write(4, 3); await EngineStep(0, 0);
    Check(engineIntegration.Snapshot().State == "WAITING" && !engineOutput.HasSavedState, $"{game}: explicit pause bypasses bad-sample grace and restores immediately");
    gv.Write(4, 2); await EngineStep(3000, 8750);
    Check(engineIntegration.Snapshot().State == "LIVE", $"{game}: unpausing resumes after invalid telemetry without resetting mappings");
    engineDetected = (RacingGame.Auto, "", false); engineTime += 500; await EngineStep(0, 0);
    Check(!engineOutput.HasSavedState && engineIntegration.Snapshot().State == "WAITING", $"{game}: game exit never reuses the cached live frame");
    engineIntegration.Stop(); await engineIntegration.StepAsync();
}
// Structured logging stays sparse even when the game produces a noisy stall.
var capturedLogs = new CapturingLogSink();
using (var diagnosticLogger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(capturedLogs).CreateLogger())
{
    long diagnosticTime = 0;
    var diagnostics = new TelemetryDiagnostics(diagnosticLogger, () => diagnosticTime);
    var sample = new TelemetryRead("logging-run", true, raceFrame, "Live driving");
    for (int i = 0; i < 300; i++)
    {
        diagnosticTime = i * 33;
        diagnostics.Issue("NegativeEngineRpm", -120, 8750, 2, 2);
        diagnostics.Observe(sample, RacingGame.AssettoCorsa);
    }
    Check(capturedLogs.Events.Count(e => e.Level == Serilog.Events.LogEventLevel.Warning) == 1, "Three hundred stalled-engine anomalies produce one warning within ten seconds");
    Check(capturedLogs.Events.Count(e => e.Level == Serilog.Events.LogEventLevel.Debug) <= 10, "Opt-in debug telemetry is sampled at most once per second");
    diagnosticTime = 10000; diagnostics.Issue("NegativeEngineRpm", -80, 8750, 2, 2);
    var warning = capturedLogs.Events.Last(e => e.Level == Serilog.Events.LogEventLevel.Warning);
    Check((long)((Serilog.Events.ScalarValue)warning.Properties["IssueCount"]).Value! == 300, "The next warning aggregates suppressed anomalies instead of losing their count");
    diagnosticTime = 11000; diagnostics.Observe(sample, RacingGame.AssettoCorsa);
    Check(capturedLogs.Events.Count(e => e.MessageTemplate.Text.StartsWith("Telemetry anomaly episode ended")) == 1, "Telemetry recovery logs one summary after a stable second");
}
capturedLogs.Events.Clear();
var previousLogger = Serilog.Log.Logger;
using (var stateLogger = new Serilog.LoggerConfiguration().WriteTo.Sink(capturedLogs).CreateLogger())
{
    Serilog.Log.Logger = stateLogger;
    try
    {
        var logSource = new SimulatedTelemetry { Value = new("log-run", true, raceFrame, "Live driving") };
        var logOutput = new SimulatedOutput();
        using var loggedIntegration = new GameIntegrationController(new(), _ => { }, logSource, (_, _) => Task.FromResult<IWledOutput>(logOutput));
        loggedIntegration.Start();
        for (int i = 0; i < 200; i++) await loggedIntegration.StepAsync();
        Check(capturedLogs.Events.Count(e => e.MessageTemplate.Text.StartsWith("Output state changed")) == 2, "Two hundred lighting frames log only WAITING and LIVE transitions");
        loggedIntegration.Stop(); await loggedIntegration.StepAsync();
        Check(capturedLogs.Events.Any(e => e.Properties.TryGetValue("Output", out var outputProperty) && outputProperty.ToString() == "\"GameIntegration\""), "Structured output properties distinguish Game Integration from Ambient Lighting");
    }
    finally { Serilog.Log.Logger = previousLogger; }
}

// Test the real Seq sink via an HTTP handler: no real endpoint or user key is used.
string loggingFolder = Path.Combine(Path.GetTempPath(), $"ScreenSync.LoggingChecks.{Guid.NewGuid():N}");
Directory.CreateDirectory(loggingFolder);
try
{
    const string fakeIngestionKey = "test-ingestion-key";
    using var seqHandler = new FakeSeqHandler(fakeIngestionKey);
    var seqLogger = AppLogging.CreateLogger(loggingFolder, fakeIngestionKey, handler: seqHandler);
    try
    {
        seqLogger.Information("Logging integration check {ProbeId}", "logging-check");
        await seqHandler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Hold the server response, then fill beyond the configured queue size.
        // Logging must still return without waiting for Seq or the file sink.
        await Task.Run(() => { for (int i = 0; i < 3000; i++) seqLogger.Information("Buffered check {Index}", i); }).WaitAsync(TimeSpan.FromSeconds(2));
        Check(!seqHandler.Release.Task.IsCompleted, "Lighting-thread log calls complete while Seq is stalled and its bounded queue is full");
    }
    finally
    {
        seqHandler.Release.TrySetResult();
        await seqLogger.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
    Check(seqHandler.CorrectAuthentication && seqHandler.CorrectEndpoint && !seqHandler.KeyInQuery, "Seq sink authenticates to the configured HTTPS endpoint with a header, never the URL");
    Check(seqHandler.Payload.Contains("logging-check") && seqHandler.Payload.Contains("ScreenSync") && !seqHandler.Payload.Contains(fakeIngestionKey), "Seq events carry application context without including the ingestion key in the payload");
    string localLogs = string.Join("\n", Directory.GetFiles(loggingFolder, "*.jsonl").Select(File.ReadAllText));
    Check(localLogs.Contains("logging-check") && !localLogs.Contains(fakeIngestionKey), "The asynchronous local fallback receives events without writing the ingestion key");
}
finally
{
    // Only files in this freshly created, unique test folder; no recursive delete.
    foreach (string logFile in Directory.GetFiles(loggingFolder)) File.Delete(logFile);
    Directory.Delete(loggingFolder);
}
Console.WriteLine($"{count} checks passed.");

sealed class CapturingLogSink : Serilog.Core.ILogEventSink
{
    public List<Serilog.Events.LogEvent> Events { get; } = [];
    public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
}
sealed class FakeSeqHandler(string expectedKey) : HttpMessageHandler
{
    public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool CorrectAuthentication { get; private set; } = true;
    public bool CorrectEndpoint { get; private set; } = true;
    public string Payload { get; private set; } = "";
    public bool KeyInQuery { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        // Seq attaches this HTTP header to StringContent.Headers internally;
        // it is still transmitted as a header on the resulting HTTP request.
        bool hasKey = request.Headers.TryGetValues("X-Seq-ApiKey", out var values) || request.Content!.Headers.TryGetValues("X-Seq-ApiKey", out values);
        CorrectAuthentication &= hasKey && values!.Single() == expectedKey;
        KeyInQuery |= request.RequestUri!.Query.Contains(expectedKey);
        CorrectEndpoint &= request.RequestUri!.Scheme == "https" && request.RequestUri.Host == "logging.steinjonker.nl" && request.RequestUri.AbsolutePath == "/api/events/raw";
        var data = await request.Content!.ReadAsByteArrayAsync(token);
        if (request.Content.Headers.ContentEncoding.Contains("gzip"))
        {
            using var compressed = new System.IO.Compression.GZipStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(compressed); Payload += await reader.ReadToEndAsync(token);
        }
        else Payload += System.Text.Encoding.UTF8.GetString(data);
        RequestStarted.TrySetResult();
        await Release.Task.WaitAsync(token);
        return new(HttpStatusCode.Created) { Content = new StringContent("{}") };
    }
}

sealed class SimulatedTelemetry : ITelemetrySource
{
    public TelemetryRead Value { get; set; } = new("", false, null, "Waiting");
    public TelemetryRead Read(RacingGame game) => Value;
    public void Dispose() { }
}
sealed class SimulatedOutput : IWledOutput
{
    public int LedCount => 120;
    public string Name => "Test WLED";
    public bool HasSavedState { get; private set; }
    public int Begins, Sends, Restores;
    public bool FailSend, FailRestore;
    public Task BeginAsync(CancellationToken token) { Begins++; HasSavedState = true; return Task.CompletedTask; }
    public void Send(ReadOnlySpan<Rgb> leds) { if (FailSend) throw new System.IO.IOException("Disconnected"); Sends++; }
    public Task RestoreAsync() { if (FailRestore) throw new HttpRequestException("Unreachable"); if (HasSavedState) Restores++; HasSavedState = false; return Task.CompletedTask; }
    public Task CheckConnectionAsync(CancellationToken token) => Task.CompletedTask;
    public void Dispose() { }
}

sealed class AmbientTestOutput : IWledOutput
{
    public int LedCount => 2;
    public string Name => "Ambient test";
    public bool HasSavedState { get; private set; }
    public int Sends, Begins, Restores;
    public Rgb[]? LastFrame;
    public Task BeginAsync(CancellationToken token) { Begins++; HasSavedState = true; return Task.CompletedTask; }
    public void Send(ReadOnlySpan<Rgb> leds) { Volatile.Write(ref LastFrame, leds.ToArray()); Interlocked.Increment(ref Sends); }
    public Task RestoreAsync() { Restores++; HasSavedState = false; return Task.CompletedTask; }
    public Task CheckConnectionAsync(CancellationToken token) => Task.CompletedTask;
    public void Dispose() { }
}

sealed class SimulatedCapture(int width, int height, Rgb[] pixels) : IScreenCapture
{
    public Rgb[] Pixels => pixels;
    public int SampleWidth => width;
    public int SampleHeight => height;
    public int OwnerThread { get; } = Environment.CurrentManagedThreadId;
    public int Disposals, DisposeThread, Reads;
    public bool Capture() { Interlocked.Increment(ref Reads); return true; }
    public void Dispose() { Disposals++; DisposeThread = Environment.CurrentManagedThreadId; }
}

sealed class FakeWled : HttpMessageHandler
{
    public List<JsonObject> Posts { get; } = [];
    public bool FailNextRestore { get; set; }
    public bool Live { get; set; }
    public bool ExtraSegment { get; set; }
    public string? EffectState { get; set; }
    private readonly JsonObject _presets = JsonNode.Parse(
        """{"0":{},"1":{"n":"Existing"},"250":{"n":"Last preset","seg":{"fx":130}},"12":{"n":"Spectrum","seg":[{"fx":139},{"fx":130},{"fx":159,"on":false},{"fx":160,"stop":0}]},"195":{},"199":{"seg":{"fx":159}}}"""
    )!.AsObject();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Get)
        {
            string json = request.RequestUri!.AbsolutePath switch
            {
                "/json/info" => $"{{\"live\":{Live.ToString().ToLowerInvariant()}}}",
                "/presets.json" => _presets.ToJsonString(),
                "/json/eff" => EffectList("Juggles", "GEQ", "DJ Light", "Freqmap"),
                "/json/fxdata" => EffectList("!,# of balls;!,!;!;01v", "Fade speed,Ripple decay;!;!;2f", "Speed;;;01f", "Fade rate,Starting color;;;1f"),
                "/json/state" when ExtraSegment => """{"on":true,"seg":[{"id":0,"fx":139},{"id":1,"fx":140}]}""",
                "/json/state" when EffectState is { } effect => effect,
                _ => """{"on":false,"bri":77,"transition":7,"lor":2,"ps":3,"seg":[{"id":0,"fx":9,"sx":17}]}"""
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
        // The controller rejects chunked JSON POSTs. Check framing before reading:
        // reading/buffering JsonContent here would hide the production failure.
        if (request.Content?.Headers.ContentLength is null)
            return new(HttpStatusCode.BadRequest);
        var posted = JsonNode.Parse(await request.Content.ReadAsStringAsync(token))!.AsObject();
        Posts.Add(posted);
        if (posted["psave"]?.GetValue<int>() is int slot)
            _presets[slot.ToString()] = new JsonObject { ["n"] = posted["n"]?.GetValue<string>(), ["seg"] = new JsonObject { ["fx"] = 155 } };
        if (FailNextRestore) { FailNextRestore = false; return new(HttpStatusCode.ServiceUnavailable); }
        return new(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}") };
    }

    private static string EffectList(string juggles, string geq, string djLight, string freqmap)
    {
        var effects = new string?[160];
        effects[130] = juggles;
        effects[139] = geq;
        effects[155] = freqmap;
        effects[159] = djLight;
        return System.Text.Json.JsonSerializer.Serialize(effects);
    }
}
