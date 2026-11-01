using ScreenSync.App.Capture;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

// Owned exclusively by the capture worker, including resource replacement and disposal.
internal sealed class AmbientFrameSource(int ledCount, Func<ScreenRegion, int, IScreenCapture> createCapture) : IDisposable
{
    private IScreenCapture? _capture;
    private SpatialFrameRenderer? _renderer;
    private Settings? _applied;
    public IScreenCapture Capture => _capture ?? throw new InvalidOperationException("No capture region applied.");
    public ScreenRegion Region => _applied!.Region;

    public bool Update(Settings settings)
    {
        bool regionChanged = _capture is null || _applied!.Region != settings.Region;
        bool strategyChanged = _applied is null || _applied.Strategy != settings.Strategy
            || _applied.LuminanceWeight != settings.LuminanceWeight || _applied.BrightestPercent != settings.BrightestPercent
            || _applied.TrimPercent != settings.TrimPercent;
        if (regionChanged)
        {
            _capture?.Dispose();
            _capture = null;
            _capture = createCapture(settings.Region, ledCount);
            _renderer = new(Capture.SampleWidth, Capture.SampleHeight, ledCount, CreateStrategy(settings), new HorizontalStripMapping());
        }
        else if (strategyChanged) _renderer!.SetStrategy(CreateStrategy(settings));
        _applied = settings;
        return regionChanged;
    }

    private static IColorStrategy CreateStrategy(Settings s) => ColorStrategies.Create(s.Strategy, s.LuminanceWeight, s.BrightestPercent, s.TrimPercent);

    public bool Render(Span<Rgb> leds, double elapsedSeconds)
    {
        if (!Capture.Capture()) return false;
        var s = _applied!;
        _renderer!.Render(Capture.Pixels, leds, elapsedSeconds, s.SmoothingMs, s.Brightness / 100.0, s.ReverseAmbientStrip);
        return true;
    }

    public void Dispose() { _capture?.Dispose(); _capture = null; }
}
