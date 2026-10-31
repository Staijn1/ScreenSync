# Generated visual check

`gui-check.png` is a generated rendering of the actual WPF main window, not a design mockup. Regenerate it with:

```powershell
dotnet run --project tools/ScreenSync.VisualCheck
```

Implementation verification on 2026-10-31:

- Release solution build: zero warnings, zero errors.
- Focused checks: 122 passed, including binary telemetry fixtures, isolated Windows shared-memory mappings, stalled signed-RPM stability without repeated WLED restores, bounded invalid-data recovery, split rendering, settings migration, Game Integration lifecycle/auto-start and WLED restoration failure/retry using stubs.
- WPF XAML and templates loaded; rendered layout inspected.
- DXGI smoke check: successfully captured the three-display virtual desktop, 198 × 41 samples. The initial readback took 17.1 ms; this is not a steady-state or end-to-end latency measurement. Required running outside the restricted sandbox because Windows denied desktop duplication inside it. No desktop image saved.
- Physical WLED output, region-selection interaction at the user's DPI settings, and in-game resource/latency measurements remain to be validated on the racing rig.

Game Integration page layout checks use the same actual WPF content:

```powershell
dotnet run --project tools/ScreenSync.VisualCheck -- --game-integration
dotnet run --project tools/ScreenSync.VisualCheck -- --game-integration-details
```

These produce `game-integration-check.png` and a scrolled `game-integration-details-check.png` without starting telemetry monitoring, contacting WLED, or changing persisted settings. The preview shows hypothetical rendering, not a live game session.
