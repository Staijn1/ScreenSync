using System.Diagnostics;
using ScreenSync.App.Capture;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed record SessionStats(Rgb Color, Rgb[] Preview, int Width, int Height,
    double FramesPerSecond, double ProcessingMs, double CpuPercent);

public sealed class LightingSession
{
    private Settings _settings;
    public void Update(Settings settings) => Volatile.Write(ref _settings, settings);
    public LightingSession(Settings settings) => _settings = settings;

    public Task RunAsync(WledDevice device, IColorStrategy strategy, ISpatialMapping mapping,
        Action<SessionStats> report, CancellationToken token) => Task.Factory.StartNew(() =>
    {
        var settings = Volatile.Read(ref _settings);
        var zones = mapping.GetZones(settings.Region, device.LedCount);
        var captures = new List<IScreenCapture>();
        try
        {
            foreach (var zone in zones) captures.Add(new DesktopCapture(zone.Region));
            var smoothers = zones.Select(_ => new ColorSmoother()).ToArray();
            var leds = new Rgb[device.LedCount];
            var clock = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            double cpuAt = 0, cpu = 0, lastReport = 0, lastFrame = 0, next = 0;
            int frames = 0;
            double totalWork = 0;
            while (!token.IsCancellationRequested)
            {
                settings = Volatile.Read(ref _settings);
                double started = clock.Elapsed.TotalSeconds;
                bool ready = true;
                foreach (var capture in captures) ready &= capture.Capture();
                if (ready)
                {
                    for (int i = 0; i < zones.Count; i++)
                    {
                        var color = strategy.Calculate(captures[i].Pixels);
                        color = smoothers[i].Apply(color, Math.Max(.001, started - lastFrame), settings.SmoothingMs, settings.Brightness / 100.0);
                        mapping.WriteZone(zones[i], color, leds);
                    }
                    device.Send(leds);
                    lastFrame = started;
                    frames++;
                    totalWork += (clock.Elapsed.TotalSeconds - started) * 1000;
                }
                else if (started > 3) throw new InvalidOperationException("No desktop frames received. Unlock Windows and try again.");

                if (started - cpuAt >= 1)
                {
                    var current = process.TotalProcessorTime;
                    cpu = (current - cpuBefore).TotalSeconds / ((started - cpuAt) * Environment.ProcessorCount) * 100;
                    cpuBefore = current; cpuAt = started;
                }
                if (ready && started - lastReport >= .2)
                {
                    var capture = captures[0];
                    report(new(leds[0], (Rgb[])capture.Pixels.Clone(), capture.SampleWidth, capture.SampleHeight,
                        frames / (started - lastReport), frames > 0 ? totalWork / frames : 0, cpu));
                    frames = 0; totalWork = 0; lastReport = started;
                }
                // Never accumulate frames or catch up after a stall: work on the latest desktop only.
                next = Math.Max(next + 1.0 / settings.UpdateHz, clock.Elapsed.TotalSeconds);
                int waitMs = (int)Math.Ceiling((next - clock.Elapsed.TotalSeconds) * 1000);
                if (waitMs > 0) token.WaitHandle.WaitOne(waitMs);
            }
        }
        finally { foreach (var capture in captures) capture.Dispose(); }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
