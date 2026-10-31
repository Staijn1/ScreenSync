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
using (var firstHandler = new FakeWled())
using (var secondHandler = new FakeWled())
using (var first = new WledDevice(new HttpClient(firstHandler) { BaseAddress = new Uri("http://same-controller.invalid/") }, new UdpClient()))
using (var second = new WledDevice(new HttpClient(secondHandler) { BaseAddress = new Uri("http://same-controller.invalid/") }, new UdpClient()))
{
    await first.BeginAsync(CancellationToken.None);
    try { await second.BeginAsync(CancellationToken.None); throw new Exception("Expected duplicate controller refusal"); }
    catch (InvalidOperationException) { Check(secondHandler.Posts.Count == 0, "Two outputs cannot acquire the same physical WLED controller"); }
    await first.RestoreAsync();
    await second.BeginAsync(CancellationToken.None); await second.RestoreAsync();
    Check(secondHandler.Posts.Count == 2, "Restoration releases controller ownership for another output");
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
    using var reader = new GameTelemetry(() => detected, () => now, mapPrefix);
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
    Check(!ambiguous.GamePresent && ambiguous.Frame is null && ambiguous.Message.Contains("Both games"), "Simultaneous AC and ACC are refused instead of guessing shared-map ownership");
    now = 3600; detected = (RacingGame.Competizione, "acc2", false);
    var filtered = reader.Read(RacingGame.AssettoCorsa);
    Check(filtered.Frame is null && !filtered.GamePresent && filtered.RunKey == "acc2", "Manual selection ignores other games without treating a filter change as a new launch");
    now = 4200; detected = (RacingGame.Auto, "", false);
    Check(!reader.Read(RacingGame.Auto).GamePresent, "Game exit closes mappings even when an external handle keeps them alive");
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
    using var engineSource = new GameTelemetry(() => engineDetected, () => engineTime, enginePrefix);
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
    Check(seqHandler.CorrectAuthentication && seqHandler.CorrectEndpoint, $"Seq sink uses the configured HTTPS ingestion endpoint and API-key header (auth: {seqHandler.CorrectAuthentication}; endpoint: {seqHandler.LastEndpoint}; headers: {seqHandler.HeaderNames}; key in query: {seqHandler.KeyInQuery})");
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
    public string LastEndpoint { get; private set; } = "";
    public string HeaderNames { get; private set; } = "";
    public bool KeyInQuery { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        CorrectAuthentication &= request.Headers.TryGetValues("X-Seq-ApiKey", out var values) && values.Single() == expectedKey;
        LastEndpoint = request.RequestUri!.GetLeftPart(UriPartial.Path);
        HeaderNames = string.Join(",", request.Headers.Select(h => h.Key));
        KeyInQuery = request.RequestUri.Query.Contains(expectedKey);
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
