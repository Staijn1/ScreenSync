# ScreenSync

Windows lighting for a sim-racing cockpit, with two independent WLED outputs in a native WPF dashboard: **Ambient Lighting** samples a desktop rectangle; **Game Integration** displays Assetto Corsa / Assetto Corsa Competizione RPM and race flags. Either can run alone or both can run together.

## Run

Requires Windows 10/11, an SDR desktop, .NET 10 SDK, and a WLED device with DDP reception enabled.

```powershell
dotnet run --project src/ScreenSync.App
```

Or open `ScreenSync.sln` in Rider or Visual Studio and run `ScreenSync.App`.

1. Enter the WLED hostname (such as `wled.local`) or IPv4 address and click **Connect to WLED**. If hostname resolution fails, use the IP address. The LED count is read from the device; connecting does not change its state.
2. Click **Select region**, then drag a rectangle over your game's windshield/dashboard. Press Esc to cancel. The app hides during selection. Coordinates are physical desktop pixels and can cross monitor boundaries or include negative monitor coordinates; Nvidia Surround is not required.
3. Click **Start lighting**. Adjust maximum brightness, smoothing, and update target while running. The preview shows the actual sampled region at five updates per second. All LEDs receive the same color.
4. Stop lighting or close the app to restore WLED's previous state. If restoration fails, the app retains the snapshot in memory and provides **Retry restoration**. Closing waits for restoration; the app stays open if the device remains unreachable.

WLED must be reachable via HTTP port 80 and UDP port 4048. Use a **separate controller for each output**, with conventional RGB strips and default realtime LED mapping/offset. ScreenSync refuses simultaneous use of the same controller (including hostnames resolving to the same IPv4 address). In WLED's Sync Interfaces settings, enable realtime reception, use zero LED offset / default DDP addressing, disable **Use main segment only** for whole-strip output, and set a finite realtime timeout. Segment-only mapping, DMX offsets, or custom LED maps can change where received pixels appear. An already-active realtime sender is refused.

Saved settings live in `%LOCALAPPDATA%\ScreenSync\settings.json`; existing Ambient Lighting settings are preserved, and previous integration settings migrate to the `GameIntegration` key with their device address and car profiles intact. Ambient Lighting always connects/starts manually. Reselect the region after changing your display arrangement.

## Game Integration

1. Open **Game Integration**, enter the other WLED's address and connect. Game Integration needs at least two LEDs and no screen capture region.
2. Leave Game on Automatic, or select AC / ACC. Run the game on the same Windows PC. The app reads Kunos shared memory directly; no game plugin, UDP broadcast configuration or internet connection is needed. AC's simulation process (`acs` / `acs_x86`) is detected, rather than its launcher. Running AC and ACC simultaneously is refused because their shared-memory names collide.
3. Choose **Start Game Integration**. It waits without taking over WLED until fresh, live driving telemetry arrives. Each navigation entry displays OFF, WAITING, LIVE or ERROR independently. LIVE means frames are being sent, not that the UDP receiver has acknowledged them.
4. The default strip split is 50% RPM / 50% flags, each capped at 20% brightness. Adjust the split, swap sides, reverse the LED direction, or select centre-out / left-to-right RPM fill. No flag replaces the RPM area. No active flag means that area is dark.
5. RPM fills from 60% of reported maximum RPM, progressing green → yellow → red. The default shift cue is **estimated** at 95%, with an optional gentle 2 Hz pulse. These are not optimum shift points. Save fill/shift percentages, an explicit shift RPM, top gear and optional per-gear RPM overrides separately for each game/car while telemetry is available. Neither game reports top gear: its profile default is six, so adjust it for cars with other gear counts. No shift pulse appears in neutral, reverse or the configured top gear.
6. **Start Game Integration with game** is opt-in, applies only while ScreenSync is open, and can activate for a game already running when the app opens. It never starts Ambient Lighting. Stop suppresses Game Integration auto-start until the next game launch or a manual Start. This setting does not launch ScreenSync with Windows.
7. Pausing, replay, loss of fresh telemetry for one second, game exit, and ACC's setup menu restore Game Integration's previous WLED state. Zero/negative stalled-engine RPM keeps integration active with RPM dark and flags available. Brief invalid samples retain control for at most one second, with RPM dark, to avoid flashing the previous WLED effect; sustained invalid data restores normally. An enabled Game Integration resumes when live data returns. AC has no documented setup-menu field; its live/paused/off status and packet freshness determine availability. Failures stop the affected output and expose restoration retry without stopping the other strip. Closing waits for both outputs to restore and stays open if either restoration remains pending.
8. The visual preview and flag selector do not contact WLED. **Test LEDs** explicitly takes temporary Game Integration ownership for 23 seconds, cycles RPM and every supported flag, and restores afterward; **Stop test** beside it ends the test early and restores the previous WLED state. The selected visual preview flag does not change game-driven output.

AC exposes blue, yellow, black, white, chequered and penalty flags. ACC additionally exposes green, orange, global red and separate global/sector flags. Solid colours identify coloured flags; chequered alternates white/dark LEDs, black uses a small white marker, orange has a dark centre, and penalty uses purple as an app convention. Priority is global red → driver flag → other globals (yellow, chequered, white, green). Sector-only yellow lights the corresponding dim third when no higher-priority flag is present. Sector flags do not imply an incident near the player. Flags are only shown when the game reports them; not every type is produced in every session mode.

## Verify

```powershell
dotnet run --project tests/ScreenSync.Checks
dotnet run --project tools/ScreenSync.VisualCheck
dotnet run --project tools/ScreenSync.VisualCheck -- --game-integration
dotnet run --project tools/ScreenSync.VisualCheck -- --game-integration-details
dotnet run --project tools/ScreenSync.VisualCheck -- --capture-check
dotnet build ScreenSync.sln -c Release
```

The checks exercise screen colour processing, DDP, WLED restoration/ownership, documented AC/ACC binary fixtures, real isolated Windows shared-memory mappings, stale/replay data, flag priority, split rendering, profile persistence and Game Integration lifecycle/auto-start through simulated devices. The visual tool renders actual WPF content without opening a window or contacting WLED. Its capture check samples the real virtual desktop once without saving an image or contacting WLED. In-game telemetry and physical two-controller output still require acceptance on the racing rig; synthetic fixtures do not prove that every flag occurs in a particular game build.

See [technical design](docs/technical-design.md) for extension points, algorithm alternatives, performance tradeoffs and hardware validation.
