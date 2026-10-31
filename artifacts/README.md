# Generated visual check

`gui-check.png` is a generated rendering of the actual WPF main window, not a design mockup. Regenerate it with:

```powershell
dotnet run --project tools/ScreenSync.VisualCheck
```

Implementation verification on 2026-10-31:

- Release solution build: zero warnings, zero errors.
- Focused checks: 23 passed, including WLED restoration failure/retry using an HTTP stub.
- WPF XAML and templates loaded; rendered layout inspected.
- DXGI smoke check: successfully captured the three-display virtual desktop, 198 × 41 samples. The initial readback took 17.1 ms; this is not a steady-state or end-to-end latency measurement. Required running outside the restricted sandbox because Windows denied desktop duplication inside it. No desktop image saved.
- Physical WLED output, region-selection interaction at the user's DPI settings, and in-game resource/latency measurements remain to be validated on the racing rig.
