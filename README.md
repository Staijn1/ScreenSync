# ScreenSync

Windows ambient lighting for a sim-racing cockpit. Select a desktop rectangle and stream its representative color to a WLED strip over your LAN. The first increment implements the approved **design A / Cockpit** interface in WPF. There is no demo mode.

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

WLED must be reachable via HTTP port 80 and UDP port 4048. This version supports one WLED controller, with a conventional RGB strip and default realtime LED mapping/offset. In WLED's Sync Interfaces settings, enable realtime reception, use zero LED offset / default DDP addressing, disable **Use main segment only** for whole-strip output, and set a finite realtime timeout. Segment-only mapping, DMX offsets, or custom LED maps can change where received pixels appear. An already-active realtime sender is refused.

Saved settings live in `%LOCALAPPDATA%\ScreenSync\settings.json`. The app does not automatically start lighting or connect at launch. Reselect the region after changing your display arrangement. Settings are saved on connect, region selection, session start, and app close.

## Verify

```powershell
dotnet run --project tests/ScreenSync.Checks
dotnet run --project tools/ScreenSync.VisualCheck
dotnet run --project tools/ScreenSync.VisualCheck -- --capture-check
dotnet build ScreenSync.sln -c Release
```

The checks exercise linear-light averaging, time-based smoothing, brightness scaling, zone isolation, multi-packet DDP frames, and WLED state restoration through an in-memory HTTP stub. The visual tool renders actual WPF content to `artifacts/gui-check.png` without opening a window. Its capture check samples the real virtual desktop once without saving an image or contacting WLED.

See [technical design](docs/technical-design.md) for extension points, algorithm alternatives, performance tradeoffs and hardware validation.
