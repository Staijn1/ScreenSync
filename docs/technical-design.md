# ScreenSync technical design

## Validated scope and visual direction

The user selected **prototype A: Cockpit dashboard** on 2026-10-31. Preserve its navigation rail, dark surfaces, lime accent, prominent capture panel, right-hand lighting controls, and small output/performance panels. Implement as native WPF, with styled controls and a dark Windows title bar. The prototype's demo scene and simulated metrics do not belong in the application. No prototype files were present in the workspace when finishing implementation; the approved decision is captured here rather than recreating the discarded variations.

Target: an SDR borderless racing game spanning three 1920 × 1200 displays without Nvidia Surround; arbitrary physical desktop rectangles, including across display boundaries. First output: one color across one WLED ceiling strip. HDR, rotated screens, profiles, game detection, automatic startup, and multicolor mapping are outside this increment.

## Pipeline and module boundaries

`DesktopCapture → IColorStrategy → ColorSmoother → ISpatialMapping → WledDevice/DDP`

- `ScreenSync.Core` has no GUI or Windows dependencies. It owns RGB values, physical regions, color strategies, spatial zones, smoothing, and DDP packet construction.
- `ScreenSync.App/Capture` owns DXGI Desktop Duplication and the physical-coordinate selection overlay. Only outputs intersecting the rectangle are duplicated; each uses a device on its own adapter. This supports displays on different GPUs without requiring shared textures.
- `LightingSession` creates one capture source and smoother per spatial zone, then fills that zone's LED range. The uniform mapping currently returns one zone covering every LED. This is deliberately more than a `color → whole strip` interface: future mappings can return different screen regions and LED ranges while retaining the same color strategies and transport.
- `WledDevice` resolves the hostname once per connection and uses the resulting IPv4 address for both HTTP configuration and DDP. The sender consumes a complete RGB LED frame; it is already independent of whether that frame contains one or many colors.
- The WPF window owns session lifetime and state. UI changes publish immutable settings to the worker. No capture resource is touched from the UI thread.

The strategy interface consumes sampled pixels and returns one color. It does not assign LED positions. Add strategies by implementing `IColorStrategy`, then supply the selected implementation when starting a session. The current strategy field shows the implemented linear-light average; it deliberately offers no unimplemented algorithms. To add multicolor output, implement an `ISpatialMapping` returning several `LightingZone` values. Start with a small zone count; overlapping DXGI duplications should then be consolidated by output in a shared capture pass to avoid duplicated GPU work. Multicolor support is an extension seam, not a completed feature.

## First algorithm and alternatives

**Linear-light average** is the baseline. Decode 8-bit SDR RGB through a 256-entry sRGB lookup table, average each channel in linear light, then encode the result back into RGB. Uniform-color scenes round-trip, black remains black, and bright light contributes more than an average of encoded RGB values. The rectangle should exclude HUDs and unrelated scenery; a generic pixel algorithm cannot identify a streetlight semantically. The SDR desktop is treated as sRGB, without per-display ICC transforms or LED color calibration.

Potential strategies, all using the same interface:

| Strategy | Purpose | Tradeoff |
| --- | --- | --- |
| Luminance-weighted mean | Give bright pixels extra influence | Can overreact to HUDs, signs and headlights; may over-brighten a small highlight |
| Brightest percentile | Isolate bright lights against a dark scene | Sudden membership changes can flicker; sparse highlights can dominate |
| Dominant color / histogram | Produce a stable scene hue | May discard the small bright streetlight that matters most |
| Temporal light-increase emphasis | Emphasize passing light pulses | Needs history, noise rejection and explicit reset rules; can exaggerate camera/exposure changes |
| Percentile-clipped average | Suppress isolated outliers | May suppress the desired streetlight pulse |

Smooth encoded output with a time-based exponential filter (`alpha = 1 - exp(-dt/tau)`), default tau 15 ms, adjustable 0–200 ms. Zero means immediate response. Smoothing is per zone and reset per session. Brightness scales the filtered output at the end and responds immediately to a brightness-control change. There is no minimum-brightness floor. LED gamma, WLED brightness limiting, white balance and physical placement affect perceived output; calibrate against the real strip before considering a separate LED transfer curve.

## Latency and resource budget

One dedicated background worker performs capture, calculations and UDP sending sequentially. The WPF dispatcher remains responsive; there are no parallel pixel loops or per-frame tasks. HTTP/DNS setup and restoration use asynchronous I/O. After an overrun the worker samples the latest available desktop rather than queuing stale frames. Target 60 Hz by default, configurable 15–120 Hz. Actual timing depends on Windows scheduling, GPU contention, network and strip length; no end-to-end latency guarantee is made.

The GPU copies only the ROI intersection into a reusable CPU-readable staging texture per output. CPU reads at most 8,192 evenly spaced points in a global grid, preserving proportional area contributions across monitors. Gaps between displays count as black. Static outputs retain their last samples; asynchronous outputs are not frame-locked. A missing first frame times out. DXGI device/access loss (lock screen, display reconfiguration, driver reset) ends the session and triggers restoration; unlock/reselect as needed and start again.

**Tradeoff:** cropping reduces readback compared with full-display capture, but staging copy bandwidth still grows with ROI area. Sparse CPU sampling does not reduce that GPU readback. GPU downsampling/compute reduction is a future optimization if profiling large regions shows material impact; avoid adding shaders and synchronization complexity without evidence. For the initial version, choose a small cockpit rectangle rather than the whole 5760 × 1200 desktop.

Only five UI updates per second are dispatched, with at most one pending callback. The preview reuses the sampled image rather than doing separate screen capture. Captured textures, sample arrays, LED frames, and UDP packet buffers are reused throughout the session. Preview snapshots allocate at 5 Hz, never 60 Hz. Preview is low-resolution by design. No disk or HTTP traffic occurs in the frame loop.

The dashboard reports achieved send rate, average capture/calculate/send processing time, and process CPU normalized across logical processors. It does **not** claim those measurements represent game-render-to-photon latency or GPU cost. UI metrics remain from the last session after stopping.

## WLED transport and lifecycle

Read `/json/info` to obtain LED count/name. Immediately before starting, snapshot `/json/state`, check for an active realtime sender, and set on / global brightness 255 with a temporary zero transition and realtime override disabled. The brightness slider is applied in the RGB payload rather than making frame-rate HTTP calls. WLED may further apply its configured brightness/gamma/current limits.

DDP version 1 uses UDP port 4048, ten-byte headers, RGB payloads, big-endian offsets/lengths, sequence 1–15, and PUSH on the final packet of each LED frame. Split at 480 LEDs / 1,440 payload bytes to stay below a typical Ethernet MTU. All LED colors are sent on every update, including static frames, keeping WLED's realtime timeout alive. UDP sends are not acknowledgements; device reachability and actual displayed light cannot be inferred from a successful send.

On stop, close, setup failure or capture failure, stop the worker first, then exit realtime and post the saved state. Preserve original power, brightness, transition, realtime override and segments. Use temporary transition zero on restoration. Omit the saved preset ID to restore the actual captured values instead of reloading a possibly edited preset. Effect phase, playlist playback position, and elapsed nightlight time cannot be restored exactly from JSON. Whole-strip output assumes conventional default realtime mapping.

The snapshot is retained in memory until restoration succeeds. Failures expose a retry action and prevent a new session from overwriting it. A crash, forced termination or power loss cannot execute restoration; configure a finite WLED realtime timeout. A future recovery journal could preserve snapshots across process crashes. There is no device authentication or HTTPS in this LAN-only increment.

### HTTP request framing compatibility

WLED JSON POSTs are serialized into a byte buffer before sending so HTTP includes a known `Content-Length`. On the user's WLED 16.0.1 ESP32 controller, .NET `PostAsJsonAsync` produced chunked requests rejected with HTTP 400, even for `{}`. The identical empty JSON using the buffered production sender returned HTTP 200. This was verified directly on 2026-10-31 without changing the device state. Both startup and restoration use this sender. The HTTP stub in the regression checks rejects POSTs without a known content length before reading the body, reproducing the controller's behavior without masking the failure by buffering in the stub.

## Validation and real hardware acceptance

Automated checks cover color behavior, update-rate independent smoothing, brightness, zone isolation, DDP chunk reconstruction and restoration (including an HTTP failure and retry). WPF content is rendered for layout inspection. A DXGI smoke check can acquire the actual virtual desktop without saving it.

Before calling performance validated on the racing setup:

1. Connect the actual WLED device, note its initial on/off, brightness and effect. Start, stop, close while running, and verify restoration each time.
2. Select across each display boundary and test negative desktop coordinates. Repeat with the actual Windows DPI settings. Confirm the sampled preview matches the selected physical rectangle.
3. Test black, white, and a bright rectangle moving through the ROI. Verify black output, brightness limits, pulse response, and 0/15/50 ms smoothing.
4. Compare the game's frame times with ScreenSync off/on over the same replay, at 30/60/120 Hz. Record process CPU, GPU copy activity and processing time for a small and a large ROI.
5. Measure true response with high-frame-rate video of both screen and ceiling strip; processing time alone is insufficient. LED count and WS2812B serial refresh, Wi-Fi buffering and WLED firmware add latency.
6. Exercise lock/unlock, a disconnected strip, invalid hostname, and network loss during restoration. Verify a clear error and usable retry behavior.

Sources: [Microsoft Desktop Duplication](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api), [Vortice Direct3D bindings](https://github.com/amerkoleci/Vortice.Windows), [WLED DDP](https://kno.wled.ge/interfaces/ddp/), [WLED JSON API](https://kno.wled.ge/interfaces/json-api/), [WLED DDP receiver](https://github.com/Aircoookie/WLED/blob/main/wled00/e131.cpp).
