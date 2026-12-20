# ScreenSync technical design

## Validated scope and visual direction

The user selected **prototype A: Cockpit dashboard** on 2026-10-31. Preserve its navigation rail, dark surfaces, lime accent, prominent capture panel, right-hand lighting controls, and small output/performance panels. Implement as native WPF, with styled controls and a dark Windows title bar. The prototype's demo scene and simulated metrics do not belong in the application. No prototype files were present in the workspace when finishing implementation; the approved decision is captured here rather than recreating the discarded variations.

Target: an SDR borderless racing game spanning three 1920 × 1200 displays without Nvidia Surround; arbitrary physical desktop rectangles, including across display boundaries. Ambient Lighting outputs a separate sampled colour per LED, mapping vertical slices of the selected rectangle from left to right across the strip, with an optional direction reversal. Game Integration independently renders same-PC AC/ACC RPM and flags on another WLED controller. HDR, rotated screens, perimeter strip layouts and Windows startup are outside this increment. Game Integration supports per-car profiles and optional game-triggered activation; Ambient Lighting remains manual.

## Pipeline and module boundaries

`DesktopCapture → IColorStrategy → ColorSmoother → ISpatialMapping → WledDevice/DDP`

- `ScreenSync.Core` has no GUI or Windows dependencies. It owns RGB values, physical regions, color strategies, spatial zones, smoothing, and DDP packet construction.
- `ScreenSync.App/Capture` owns DXGI Desktop Duplication and the physical-coordinate selection overlay. Only outputs intersecting the rectangle are duplicated; each uses a device on its own adapter. This supports displays on different GPUs without requiring shared textures.
- `LightingSession` captures the selected rectangle once per frame. `SpatialFrameRenderer` partitions this shared sample grid through `HorizontalStripMapping`, averages each vertical slice independently and maintains one smoother per LED. Scratch storage, zone definitions and LED frames are reused; reversal is applied after smoothing.
- `WledDevice` resolves the hostname once per connection and uses the resulting IPv4 address for both HTTP configuration and DDP. The sender consumes a complete RGB LED frame; it is already independent of whether that frame contains one or many colors.
- The WPF window owns session lifetime and state. UI changes publish immutable settings to the worker. No capture resource is touched from the UI thread.

The strategy interface consumes sampled pixels and returns one color, independently of LED positions. `ISpatialMapping` defines zones in sample coordinates. `HorizontalStripMapping` assigns one vertical slice per LED; `UniformMapping` remains available for whole-region averaging. When there are more LEDs than screen columns, adjacent LEDs reuse a column. Linear-light averaging runs independently for each slice, so different parts of the screen retain their colors.

## Color algorithms and live updates

**Linear-light average** is the baseline. Decode 8-bit SDR RGB through a 256-entry sRGB lookup table, average each channel in linear light, then encode the result back into RGB. Uniform-color scenes round-trip, black remains black, and bright light contributes more than an average of encoded RGB values. The rectangle should exclude HUDs and unrelated scenery; a generic pixel algorithm cannot identify a streetlight semantically. The SDR desktop is treated as sRGB, without per-display ICC transforms or LED color calibration.

Implemented strategies, all using the same interface (in addition to the baseline):

| Strategy | Purpose | Tradeoff |
| --- | --- | --- |
| Luminance-weighted average | Give bright pixels extra influence | Can overreact to HUDs, signs and headlights; may over-brighten a small highlight |
| Brightest percentile | Isolate bright lights against a dark scene | Sudden membership changes can flicker; sparse highlights can dominate |
| Dominant color | Produce a stable scene hue | May discard the small bright streetlight that matters most |
| Trimmed average | Suppress isolated outliers | May suppress the desired streetlight pulse |

`ColorStrategies` supplies a shared name catalog, unknown-name fallback and strategy factory. Luminance uses linear RGB with coefficients 0.2126/0.7152/0.0722. Weighted averaging uses luminance^strength (0–4); zero strength gives equal weights and all-black input stays black. Ranked strategies sort complete RGB samples by luminance using reusable storage: brightest-percentile keeps ceil(N*p/100), while trimming discards floor(N*p/100) from each end, capped at 49%. Dominant color uses 512 RGB buckets (3 bits/channel) and averages the winning bucket in linear light; ties choose the lowest bucket index. The histogram is cleared between LED slices. These strategies operate on the existing sparse sample grid, so short slices limit percentile granularity.

`AmbientFrameSource` owns capture and rendering resources on the worker. Immutable settings are read each iteration. A strategy/parameter change replaces only the strategy and keeps smoothing history. A region change disposes the old capture, creates new capture/mapping/smoothing resources and restarts the three-second first-frame timeout, without reacquiring WLED or overwriting its saved state. Errors use the existing session restoration path. While the region selector is open, the worker sends its last LED frame to keep realtime output alive; selection cancellation resumes the previous capture. UI reports include the region to reject stale previews. Game Integration continues independently throughout.

Smooth encoded output with a time-based exponential filter (`alpha = 1 - exp(-dt/tau)`), default tau 15 ms, adjustable 0–200 ms. Zero means immediate response. Smoothing is per zone and resets on session start or region change, while algorithm changes preserve it. Brightness scales the filtered output at the end and responds immediately to a brightness-control change. There is no minimum-brightness floor. LED gamma, WLED brightness limiting, white balance and physical placement affect perceived output; calibrate against the real strip before considering a separate LED transfer curve.

## Latency and resource budget

One dedicated background worker performs capture, calculations and UDP sending sequentially. The WPF dispatcher remains responsive; there are no parallel pixel loops or per-frame tasks. HTTP/DNS setup and restoration use asynchronous I/O. After an overrun the worker samples the latest available desktop rather than queuing stale frames. Target 60 Hz by default, configurable 15–120 Hz. Actual timing depends on Windows scheduling, GPU contention, network and strip length; no end-to-end latency guarantee is made.

The GPU copies only the ROI intersection into a reusable CPU-readable staging texture per output. A regular grid preserves horizontal detail up to the LED count, bounded by physical region width; its height is reduced to keep roughly 8,192 samples (at least one row for wider regions). Gaps between displays count as black. Static outputs retain their last samples; asynchronous outputs are not frame-locked. A missing first frame times out. DXGI device/access loss ends the session and triggers restoration; unlock/reselect as needed and start again.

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
5. Measure true response with high-frame-rate video of both screen and ambient strip; processing time alone is insufficient. LED count and WS2812B serial refresh, Wi-Fi buffering and WLED firmware add latency.
6. Exercise lock/unlock, a disconnected strip, invalid hostname, and network loss during restoration. Verify a clear error and usable retry behavior.

Sources: [Microsoft Desktop Duplication](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api), [Vortice Direct3D bindings](https://github.com/amerkoleci/Vortice.Windows), [WLED DDP](https://kno.wled.ge/interfaces/ddp/), [WLED JSON API](https://kno.wled.ge/interfaces/json-api/), [WLED DDP receiver](https://github.com/Aircoookie/WLED/blob/main/wled00/e131.cpp).

## Independent telemetry output

The approved second increment adds `GameIntegrationPanel` / `GameIntegrationController` independently of the ambient capture worker. Navigation changes visibility only; both outputs continue while their page is hidden. `MainWindow` coordinates close/restoration, while each output retains its own controller and failure state. `WledDevice` guards ownership by resolved IPv4 endpoint within this process, preserving the guard until restoration succeeds. An external realtime sender is also refused using WLED's live status. This is not an atomic lock against other applications starting later.

`GameTelemetry → TelemetryFrame → TelemetryRenderer → IWledOutput/DDP` is separate from pixel strategies. Core owns normalized signals, profiles, priorities and pure rendering; it has no dependency on shared memory, WPF or transport. Additional signals can extend the normalized frame/renderer without modifying screen capture. `ITelemetrySource` and `IWledOutput` allow lifecycle checks without live games/devices.

Game Integration's async loop runs on the WPF dispatcher at approximately 30 Hz. DNS/HTTP are asynchronous and render/send work is bounded by one strip frame; no overlapping integration operations are launched. A read-only HTTP health check occurs every five seconds during active integration output. Reports/preview copies are limited to five Hz. This does not promise LED delivery or latency: UDP has no acknowledgement. Ambient Lighting retains its existing background capture worker and 15–120 Hz target.

The game probe refreshes every 500 ms and when game selection changes. The run key includes the title, process ID, and start time. AC (`acs` / `acs_x86`) and ACC (`AC2-Win64-Shipping`) share the `Local\acpmf_*` names, so ScreenSync waits for one of them to close before using those maps. EVO (`AssettoCorsaEVO`) uses `Local\acevo_pmf_*`, which an explicit EVO selection can use while a legacy title is open. Automatic selection waits when multiple games are running. Lighting starts after both packet IDs advance, status is live (2), and both packets are under one second old. Replay (1), pause (3), off (0), and ACC's setup-menu field disable live output. Each map is copied between matching packet-ID reads as a best-effort consistency check.

The layouts are little-endian with 4-byte packing. Common offsets are gear 16 (raw 0 reverse / 1 neutral), RPM 20, and graphics status 4. AC and ACC read 24 physics bytes and 416 static bytes. Static carModel starts at 68 (UTF-16, 33 code units) and maxRpm at 412. AC reads 272 graphics bytes with the flag at 268. ACC reads 1532 graphics bytes with the flag at 1224, setup menu at 1256, global yellow at 1500, sector yellows at 1504/1508/1512, and global white/green/chequered/red at 1516/1520/1524/1528.

EVO reads 592 physics bytes through the current rev limit at offset 588 and 3119 graphics bytes through the 33-byte car model at offset 3086. It decodes EVO-specific driver and global flags at 2404 and 2408. Its static map is session metadata and is unnecessary for lighting. An EVO rev limit of zero leaves the RPM zone dark while flags can still render. Unknown flag values map to None. [EVO shared-memory layout](https://raw.githubusercontent.com/dSyncro/acevo-shared-memory/master/src/bindings/source/wrapper.hpp)

Zero and negative stalled-engine RPM are rendered as zero while flags continue. Signed RPM outside ±30,000 is still rejected. A rejected sample no longer closes and reopens otherwise usable maps: repeated mapping resets discarded packet freshness and repeatedly restored/reacquired WLED, flashing its previous effect. The reader catches `InvalidDataException` explicitly (it inherits `SystemException`, not `IOException`) and retains packet history. After a valid live frame, a transient invalid/inconsistent sample may reuse its flags for at most one second, with RPM set to zero. Invalid samples do not extend that deadline. Sustained invalid data restores WLED and leaves integration armed in WAITING; valid data resumes automatically. An explicit paused/off/replay status or ACC setup menu clears the cached frame immediately, as do game exit, process changes, ambiguous game ownership, game filtering and mapping failures. Normal stale-packet handling retains its one-second timeout.

The AC and ACC named-map checks cover stalled engines, brief and sustained invalid samples, recovery, pause, and exit. The EVO check covers its distinct layout, auto-start, pause, recovery, stale packets, and exit. These checks use isolated Windows mappings and simulated WLED devices.

Primary layouts: Kunos-authored [AC shared-memory PDF](https://github.com/dasGringuen/assetto_corsa_gym/blob/main/assetto_corsa_gym/AssettoCorsaPlugin/documentation/assetto-corsa-api-doc/ACSharedMemoryDocumentation.pdf) and [ACC v1.8.12 PDF](https://github.com/SolusDev-sys/CppAccSharedMemory/blob/main/ACCSharedMemoryDocumentationV1.8.12.pdf), with the [official ACC forum thread](https://www.assettocorsa.net/forum/index.php?threads/acc-shared-memory-documentation.59965/) linked from [Kunos release notes](https://assettocorsa.gg/1-0-8-is-out-now-on-steam/). ACC's PDF marks supported/unused fields by colour; plain-text extraction loses this information. Exact runtime `smVersion` strings are not established by these sources, so the app does not equate a PDF filename to a runtime version.

RPM/flag zones default to 50/50 and can be adjusted to 10–90%, swapped and reversed. RPM fills centre-out or left-to-right within its own zone, with green/yellow/red stages. The shift pulse modulates between 30% and 100% of the configured RPM cap at 2 Hz; flags remain steady. Car profile defaults are fill start 60%, estimated shift 95%, top gear 6. Gear-specific RPM overrides precede car overrides, which precede the estimate. Maximum RPM and authored dashboard cues are not proven optimum shift points. Profiles are keyed by game and car, and neither automatic calibration nor an unverified external car database is included.

Flag order and static patterns are documented in README and the page legend. Global red wins over the driver's flag; otherwise the driver's flag wins over globals. Sector-only yellow uses dim thirds only in the absence of another flag. A missing flag does not imply green. Static black/chequered/orange patterns may blur with indirect lighting; use the explicit preview/hardware test to check them physically.

Game Integration auto-start is opt-in and requires ScreenSync to remain open. Stop suppresses it for the current process launch. A pause/session change restores the saved WLED state, and a later live frame snapshots the then-current state before resuming. Settings retain legacy top-level Ambient Lighting fields, adding nested Game Integration settings and per-game/car profiles. No region is needed for Game Integration. The explicit 23-second test is separate from game signals and restores on completion/cancellation.

Live acceptance covers game-generated flag coverage, pause/replay/car changes, two simultaneous controllers, controller loss and restoration, and the physical appearance of indirect lighting. SDK-layout fixtures and isolated named-map tests verify parsing and stale-data handling.

## Structured diagnostics

`AppLogging` configures Serilog before the main window starts and flushes after normal WPF shutdown, after lighting restoration has completed. Seq targets `https://logging.steinjonker.nl` using the non-durable, native asynchronous sink: 100-event batches, two-second buffering period, 1,024-event queue and 64 KiB per-event limit. A separate asynchronous rolling JSON file sink uses a 1,024-event nonblocking queue, daily/10 MiB rolls and seven retained files. Queues drop excess events rather than delaying either lighting loop. Shutdown flush is bounded to three seconds. No audit/synchronous network sink is used. An unavailable sink does not throw into lighting; configuration failures fall back to a trace diagnostic and allow the application to start.

The Seq ingestion key comes from `SCREENSYNC_SEQ_API_KEY` (process, then user environment) or a DPAPI CurrentUser-protected file outside the repository. It is passed only to the sink's API-key parameter, which sends an HTTP header; it is not a URL parameter, an event property or part of the settings record. The setup and endpoint-check scripts keep key input hidden and print only configuration status/probe identifiers. No TLS validation bypass is configured.

`Application`, assembly `Version`, `SessionId`, `SourceContext` and functional `Output` identify events. State changes are logged on transition, never on each UI refresh. Exceptions retain their stack traces at connection/session/restoration/global failure boundaries. `TelemetryDiagnostics` aggregates anomalies into at most one warning per ten seconds plus a recovery summary after one second without anomalies; these include counts, raw RPM range, maximum RPM, gear/status and a reason code. Negative stalled-engine RPM and stale active-game packets are diagnostic inputs, while normal paused/replay packets do not produce stale-data warnings. Debug telemetry and capture performance are gated and sampled at most once per second. Captured pixels, LED frames and entire settings objects are never serialized into logs.

Checks exercise the actual Seq sink using an HTTP handler (no real key/server), including a held response and a full queue to ensure writes remain nonblocking, authentication header/endpoint verification, application context and key absence from payload/local logs. Additional checks cover warning aggregation and state-transition frequency. The independent endpoint-check script verifies real ingestion when run explicitly with the configured key; HTTP success confirms acceptance, not a query against the Seq UI. Resource/frame-time impact on the racing rig has not been benchmarked.
