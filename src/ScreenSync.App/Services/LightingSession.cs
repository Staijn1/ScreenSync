using System.Diagnostics;
using ScreenSync.App.Capture;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed record SessionStats(ScreenRegion Region, Rgb[] Leds, Rgb[] Preview, int Width, int Height,
    double FramesPerSecond, double ProcessingMs, double CpuPercent);

public sealed class LightingSession
{
    private Settings _settings;
    private readonly Func<ScreenRegion, int, IScreenCapture> _createCapture;
    private bool _selectingRegion;
    public void SetSelectingRegion(bool selecting) => Volatile.Write(ref _selectingRegion, selecting);
    public void Update(Settings settings) => Volatile.Write(ref _settings, settings);
    public LightingSession(Settings settings) : this(settings, (region, count) => new DesktopCapture(region, count)) { }
    internal LightingSession(Settings settings, Func<ScreenRegion, int, IScreenCapture> createCapture)
    { _settings = settings; _createCapture = createCapture; }

    public Task RunAsync(IWledOutput device,
        Action<SessionStats> report, CancellationToken token) => Task.Factory.StartNew(() =>
    {
        using var source = new AmbientFrameSource(device.LedCount, _createCapture);
        var leds = new Rgb[device.LedCount];
        var clock = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        double cpuAt = 0, cpu = 0, lastReport = 0, lastFrame = 0, next = 0;
        int frames = 0;
        double totalWork = 0;
        double captureAt = 0;
        while (!token.IsCancellationRequested)
        {
            var settings = Volatile.Read(ref _settings);
            double started = clock.Elapsed.TotalSeconds;
            bool selecting = Volatile.Read(ref _selectingRegion);
            if (selecting) captureAt = started;
            else if (source.Update(settings)) captureAt = clock.Elapsed.TotalSeconds;
            bool ready = !selecting && source.Render(leds, Math.Max(.001, started - lastFrame));
            if (ready)
            {
                device.Send(leds);
                lastFrame = started;
                frames++;
                totalWork += (clock.Elapsed.TotalSeconds - started) * 1000;
            }
            else
            {
                // Keep WLED realtime alive with the last frame while selecting or awaiting a new region.
                device.Send(leds);
                lastFrame = started;
                if (!selecting && clock.Elapsed.TotalSeconds - captureAt > 3)
                    throw new InvalidOperationException("No desktop frames received. Unlock Windows and try again.");
            }

            if (started - cpuAt >= 1)
            {
                var current = process.TotalProcessorTime;
                cpu = (current - cpuBefore).TotalSeconds / ((started - cpuAt) * Environment.ProcessorCount) * 100;
                cpuBefore = current; cpuAt = started;
            }
            if (ready && started - lastReport >= .2)
            {
                var capture = source.Capture;
                report(new(source.Region, (Rgb[])leds.Clone(), (Rgb[])capture.Pixels.Clone(), capture.SampleWidth, capture.SampleHeight,
                    frames / (started - lastReport), frames > 0 ? totalWork / frames : 0, cpu));
                frames = 0; totalWork = 0; lastReport = started;
            }
            // Never accumulate frames or catch up after a stall: work on the latest desktop only.
            next = Math.Max(next + 1.0 / settings.UpdateHz, clock.Elapsed.TotalSeconds);
            int waitMs = (int)Math.Ceiling((next - clock.Elapsed.TotalSeconds) * 1000);
            if (waitMs > 0) token.WaitHandle.WaitOne(waitMs);
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
