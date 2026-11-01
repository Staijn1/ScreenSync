namespace ScreenSync.Core;

public static class ColorStrategies
{
    public const string Average = "Linear-light average";
    public const string Weighted = "Luminance-weighted average";
    public const string Brightest = "Brightest-percentile average";
    public const string Dominant = "Dominant color";
    public const string Trimmed = "Trimmed average";
    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(new[] { Average, Weighted, Brightest, Dominant, Trimmed });
    public static string Normalize(string? name) => Names.Contains(name) ? name! : Average;

    public static IColorStrategy Create(string name, double weight = 1, int brightestPercent = 20, int trimPercent = 10) => name switch
    {
        Weighted => new LuminanceWeightedStrategy(weight),
        Brightest => new RankedAverageStrategy(true, brightestPercent),
        Dominant => new DominantColorStrategy(),
        Trimmed => new RankedAverageStrategy(false, trimPercent),
        _ => new LinearAverageStrategy()
    };

    internal static double Luminance(Rgb p) => .2126 * LinearAverageStrategy.Linear[p.R]
        + .7152 * LinearAverageStrategy.Linear[p.G] + .0722 * LinearAverageStrategy.Linear[p.B];
}

public sealed class LuminanceWeightedStrategy(double strength = 1) : IColorStrategy
{
    public string Name => ColorStrategies.Weighted;
    private readonly double _strength = double.IsFinite(strength) ? Math.Clamp(strength, 0, 4) : 1;

    public Rgb Calculate(ReadOnlySpan<Rgb> pixels)
    {
        double r = 0, g = 0, b = 0, total = 0;
        foreach (var p in pixels)
        {
            double weight = _strength == 0 ? 1 : Math.Pow(ColorStrategies.Luminance(p), _strength);
            r += LinearAverageStrategy.Linear[p.R] * weight;
            g += LinearAverageStrategy.Linear[p.G] * weight;
            b += LinearAverageStrategy.Linear[p.B] * weight;
            total += weight;
        }
        return total == 0 ? default : new(LinearAverageStrategy.Encode(r / total),
            LinearAverageStrategy.Encode(g / total), LinearAverageStrategy.Encode(b / total));
    }
}

// Sorts complete RGB samples by linear luminance, preserving their original hues.
// Buffers grow only when needed and are reused across all LEDs and frames.
public sealed class RankedAverageStrategy(bool brightest, int percent) : IColorStrategy
{
    public string Name => brightest ? ColorStrategies.Brightest : ColorStrategies.Trimmed;
    private readonly int _percent = Math.Clamp(percent, brightest ? 1 : 0, brightest ? 100 : 49);
    private Rgb[] _sorted = [];
    private readonly LinearAverageStrategy _average = new();
    private static readonly IComparer<Rgb> ByLuminance = Comparer<Rgb>.Create((a, b) =>
    {
        int comparison = ColorStrategies.Luminance(a).CompareTo(ColorStrategies.Luminance(b));
        if (comparison != 0) return comparison;
        comparison = a.R.CompareTo(b.R);
        if (comparison != 0) return comparison;
        comparison = a.G.CompareTo(b.G);
        return comparison != 0 ? comparison : a.B.CompareTo(b.B);
    });

    public Rgb Calculate(ReadOnlySpan<Rgb> pixels)
    {
        if (pixels.IsEmpty) return default;
        if (_sorted.Length < pixels.Length) _sorted = new Rgb[pixels.Length];
        pixels.CopyTo(_sorted);
        Array.Sort(_sorted, 0, pixels.Length, ByLuminance);
        if (brightest)
        {
            int count = Math.Max(1, (int)Math.Ceiling(pixels.Length * _percent / 100.0));
            return _average.Calculate(_sorted.AsSpan(pixels.Length - count, count));
        }
        int trim = (int)((long)pixels.Length * _percent / 100);
        return _average.Calculate(_sorted.AsSpan(trim, pixels.Length - trim * 2));
    }
}

// A 3-bit/channel histogram groups nearby colors. Average the winning bucket in
// linear light; stable bucket-order tie breaking avoids dependence on scan order.
public sealed class DominantColorStrategy : IColorStrategy
{
    public string Name => ColorStrategies.Dominant;
    private readonly int[] _counts = new int[512];
    private readonly double[] _r = new double[512], _g = new double[512], _b = new double[512];

    public Rgb Calculate(ReadOnlySpan<Rgb> pixels)
    {
        if (pixels.IsEmpty) return default;
        Array.Clear(_counts); Array.Clear(_r); Array.Clear(_g); Array.Clear(_b);
        foreach (var p in pixels)
        {
            int bin = (p.R >> 5) * 64 + (p.G >> 5) * 8 + (p.B >> 5);
            _counts[bin]++;
            _r[bin] += LinearAverageStrategy.Linear[p.R];
            _g[bin] += LinearAverageStrategy.Linear[p.G];
            _b[bin] += LinearAverageStrategy.Linear[p.B];
        }
        int best = 0;
        for (int i = 1; i < _counts.Length; i++) if (_counts[i] > _counts[best]) best = i;
        return new(LinearAverageStrategy.Encode(_r[best] / _counts[best]),
            LinearAverageStrategy.Encode(_g[best] / _counts[best]), LinearAverageStrategy.Encode(_b[best] / _counts[best]));
    }
}
