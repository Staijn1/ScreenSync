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
    private static readonly double[] Linear = Enumerable.Range(0, 256).Select(i =>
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

    private static byte Encode(double v) => (byte)Math.Clamp(Math.Round(255 *
        (v <= .0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - .055)), 0, 255);
}

public readonly record struct LightingZone(ScreenRegion Region, int FirstLed, int LedCount);

// A spatial mapping owns the screen-to-LED relationship. Future mappings can return
// multiple zones and run the same color strategy independently for each zone.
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
