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
3. Click **Start lighting**. Adjust maximum brightness, smoothing, and update target while running. The preview shows the actual sampled region at five updates per second. Each LED receives its own color from a vertical slice of the selected region, ordered left to right across the strip. Enable **Reverse strip direction** if the first LED is on the right. The ambient output preview shows the transmitted colors in LED order (first LED on the left).
4. You can change **Color strategy** and its parameters while lighting is active. **Select region** also stays available: the strip holds its last colors while you draw, then follows the new region. Press Esc to keep the previous selection.
5. Stop lighting or close the app to restore WLED's previous state. If restoration fails, the app retains the snapshot in memory and provides **Retry restoration**. Closing waits for restoration; the app stays open if the device remains unreachable.

Ambient Lighting offers five algorithms, independently applied to each LED slice:

| Algorithm | Adjustable setting | Behavior |
| --- | --- | --- |
| Linear-light average | None | Balanced average of all sampled light |
| Luminance-weighted average | Highlight weighting 0–4; default 1 | Weights linear RGB by luminance raised to this power; 0 matches the baseline |
| Brightest-percentile average | Brightest 1–100%; default 20% | Averages the brightest samples by linear luminance; 100% matches the baseline |
| Dominant color | None | Averages the largest group in a 3-bit-per-channel color histogram; small lights may disappear |
| Trimmed average | Trim 0–49% per end; default 10% | Discards dark and bright extremes before averaging; 0% matches the baseline |

Switching algorithms preserves smoothing history. Changing the region resets that history for the new geometry. With very short sample slices, percentile and trim settings are rounded to whole samples; at least one sample is always retained. Choices and parameters are saved with the other lighting settings. If a new capture cannot start, the normal session error/restoration behavior applies.

For a practical comparison, replay the same day, night and tunnel footage with a fixed region, brightness, update rate and smoothing. Switch algorithms during repeats, then compare the actual illuminated surface for color match, passing-light response, flicker and comfort. Tune parameters first, then smoothing; watch processing time and achieved update rate for performance differences. Physical latency still requires observing both screen and strip together.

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

## Logging

Serilog sends structured logs to **https://logging.steinjonker.nl** when an ingestion API key is configured. Application/session identifiers, output state transitions, game/car selection, WLED connection/acquisition/restoration and exceptions are included. Repeated telemetry anomalies are aggregated: warnings are limited to one per ten seconds with counts/raw RPM ranges, followed by a recovery summary. Routine frames, screen pixels and LED arrays are not logged.

Configure the ingestion key once using a hidden prompt:

```powershell
./tools/Set-SeqApiKey.ps1
```

The key is encrypted for your Windows account using DPAPI and saved outside the repository at `%LOCALAPPDATA%\ScreenSync\seq-api-key.bin`. It is never stored in `settings.json` or written into log events. Alternatively, set `SCREENSYNC_SEQ_API_KEY` in the process or user environment; the environment value takes precedence over the protected file. Restart ScreenSync after changing it.

Verify the key and HTTPS ingestion endpoint without starting lighting:

```powershell
./tools/Test-SeqConnection.ps1
```

To also exercise the application's protected-key loading, Serilog configuration and shutdown flush without opening the UI or starting lighting:

```powershell
dotnet run --project tools/ScreenSync.VisualCheck -c Release -- --logging-check
```

This sends one benign configuration-check event and prints its `ProbeId`. In Seq, filter with `Application = 'ScreenSync'`; use `Output = 'AmbientLighting'` or `Output = 'GameIntegration'` to select an output. `SessionId` groups events from one run.

Local JSON logs are also written asynchronously to `%LOCALAPPDATA%\ScreenSync\logs\screensync-*.jsonl`, rolling daily or at 10 MiB with seven files retained. Local logs are independent of Seq and remain available when the key is missing or Seq is unreachable. They are not automatically replayed to Seq after an outage.

Both sink queues are bounded to 1,024 events and drop excess events rather than blocking lighting. Seq uses its native asynchronous batching; only the file sink uses the Async wrapper. Normal logging defaults to Information. Set `SCREENSYNC_LOG_LEVEL=Debug` before starting the app to include telemetry/capture performance samples at most once per second. A slow log server gets at most three seconds to flush during application exit; unflushed events can be lost. Logging initialization failures do not stop lighting.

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
