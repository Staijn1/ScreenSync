namespace ScreenSync.Core;

public readonly record struct Rgb(byte R, byte G, byte B);
public readonly record struct ScreenRegion(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
}

// Strategies know about sampled pixels, never about LED positions or transport.
public interface IColorStrategy
{
    string Name { get; }
    Rgb Calculate(ReadOnlySpan<Rgb> pixels);
}

public sealed class LinearAverageStrategy : IColorStrategy
{
    public string Name => "Linear-light average";
    internal static readonly double[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        double v = i / 255.0;
        return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
    }).ToArray();

    public Rgb Calculate(ReadOnlySpan<Rgb> pixels)
    {
        if (pixels.IsEmpty) return default;
        double r = 0, g = 0, b = 0;
        foreach (var p in pixels) { r += Linear[p.R]; g += Linear[p.G]; b += Linear[p.B]; }
        return new(Encode(r / pixels.Length), Encode(g / pixels.Length), Encode(b / pixels.Length));
    }

    internal static byte Encode(double v) => (byte)Math.Clamp(Math.Round(255 *
        (v <= .0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - .055)), 0, 255);
}

public readonly record struct LightingZone(ScreenRegion Region, int FirstLed, int LedCount);

// A spatial mapping owns the screen-to-LED relationship.
public interface ISpatialMapping
{
    IReadOnlyList<LightingZone> GetZones(ScreenRegion region, int ledCount);
    void WriteZone(LightingZone zone, Rgb color, Span<Rgb> leds);
}

public sealed class UniformMapping : ISpatialMapping
{
    public IReadOnlyList<LightingZone> GetZones(ScreenRegion region, int ledCount) => [new(region, 0, ledCount)];
    public void WriteZone(LightingZone zone, Rgb color, Span<Rgb> leds) => leds.Slice(zone.FirstLed, zone.LedCount).Fill(color);
}

// Regions are expressed in the shared capture's sample coordinates.
public sealed class HorizontalStripMapping : ISpatialMapping
{
    public IReadOnlyList<LightingZone> GetZones(ScreenRegion region, int ledCount)
    {
        if (!region.IsValid) throw new ArgumentException("A valid region is required.", nameof(region));
        if (ledCount <= 0) throw new ArgumentOutOfRangeException(nameof(ledCount));
        var zones = new LightingZone[ledCount];
        for (int i = 0; i < ledCount; i++)
        {
            int left = (int)((long)i * region.Width / ledCount);
            int right = Math.Max(left + 1, (int)((long)(i + 1) * region.Width / ledCount));
            zones[i] = new(new(region.X + left, region.Y, right - left, region.Height), i, 1);
        }
        return zones;
    }

    public void WriteZone(LightingZone zone, Rgb color, Span<Rgb> leds) => leds[zone.FirstLed] = color;
}

// Reuses one captured image and scratch buffer for all zones; each zone has its own history.
public sealed class SpatialFrameRenderer
{
    private IColorStrategy _strategy;
    private readonly ISpatialMapping _mapping;
    private readonly IReadOnlyList<LightingZone> _zones;
    private readonly ColorSmoother[] _smoothers;
    private readonly Rgb[] _scratch;
    private readonly int _width, _height, _ledCount;

    public void SetStrategy(IColorStrategy strategy) => _strategy = strategy;

    public SpatialFrameRenderer(int width, int height, int ledCount, IColorStrategy strategy, ISpatialMapping mapping)
    {
        if (width <= 0 || height <= 0 || ledCount <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        _width = width; _height = height; _ledCount = ledCount;
        _strategy = strategy; _mapping = mapping;
        _zones = mapping.GetZones(new(0, 0, width, height), ledCount);
        _smoothers = _zones.Select(_ => new ColorSmoother()).ToArray();
        _scratch = new Rgb[_zones.Max(z => checked(z.Region.Width * z.Region.Height))];
    }

    public void Render(ReadOnlySpan<Rgb> pixels, Span<Rgb> leds, double elapsedSeconds,
        double smoothingMilliseconds, double brightness, bool reverse = false)
    {
        if (pixels.Length != _width * _height || leds.Length != _ledCount)
            throw new ArgumentException("Frame dimensions do not match the renderer.");
        for (int i = 0; i < _zones.Count; i++)
        {
            var zone = _zones[i];
            int n = 0;
            for (int y = zone.Region.Y; y < zone.Region.Y + zone.Region.Height; y++)
            {
                pixels.Slice(y * _width + zone.Region.X, zone.Region.Width).CopyTo(_scratch.AsSpan(n));
                n += zone.Region.Width;
            }
            var color = _strategy.Calculate(_scratch.AsSpan(0, n));
            color = _smoothers[i].Apply(color, elapsedSeconds, smoothingMilliseconds, brightness);
            _mapping.WriteZone(zone, color, leds);
        }
        if (reverse) leds.Reverse();
    }
}

public sealed class ColorSmoother
{
    private double _r, _g, _b;
    private bool _initialized;
    public Rgb Apply(Rgb target, double elapsedSeconds, double smoothingMilliseconds, double brightness)
    {
        double alpha = smoothingMilliseconds <= 0 ? 1 : 1 - Math.Exp(-elapsedSeconds * 1000 / smoothingMilliseconds);
        if (!_initialized) { alpha = 1; _initialized = true; }
        _r += (target.R - _r) * alpha; _g += (target.G - _g) * alpha; _b += (target.B - _b) * alpha;
        brightness = Math.Clamp(brightness, 0, 1);
        return new((byte)Math.Clamp(Math.Round(_r * brightness), 0, 255),
            (byte)Math.Clamp(Math.Round(_g * brightness), 0, 255), (byte)Math.Clamp(Math.Round(_b * brightness), 0, 255));
    }
}
