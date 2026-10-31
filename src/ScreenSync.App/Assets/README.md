# ScreenSync application icon

`ScreenSync.png` is the original image generated with the built-in image-generation tool. `ScreenSync.ico` contains transparent 32-bit PNG frames at 16, 20, 24, 32, 40, 48, 64, 96, 128 and 256 pixels for Windows taskbar, title bar, Explorer and different display scales.

The project embeds the ICO as its executable icon through `ApplicationIcon` and as a WPF resource for `MainWindow.Icon`. Both references are required to cover the executable shell icon and the running window icon.

Rebuild the ICO from the source image without changing the artwork:

```powershell
./tools/New-AppIcon.ps1
```

Validate and inspect the actual WPF resource:

```powershell
dotnet run --project tools/ScreenSync.VisualCheck -c Release -- --icon-check
```

## Generation prompt

Generated with the built-in image-generation tool, not the fallback CLI:

> Use case: logo-brand. Asset type: Windows application/taskbar icon for ScreenSync, a sim-racing ambient lighting and live game telemetry app. Create ONE polished square icon, not a presentation or mockup. A very dark charcoal rounded-square badge (#191D21) with transparent exterior corners. Center a bold luminous lime (#C7F67B) stylized computer screen: a thick rounded rectangular monitor outline, with a simple angular S-shaped racing/signal line inside. Integrate three chunky lime LED blocks beneath the screen. Flat, crisp, vector-like geometry, thick strokes, generous negative space, extremely legible at 16, 24, 32 and 48 pixels. Badge occupies nearly the whole square with a small transparent outer margin. No words, letters as typography, gradients, fine details, tiny elements, shadows, 3D, reflections, watermark, surrounding scenery, or multiple variants. Export on genuine transparent background outside the dark badge.
