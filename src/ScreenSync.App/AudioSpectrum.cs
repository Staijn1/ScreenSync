using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenSync.App.Services;

namespace ScreenSync.App;

public sealed class AudioSpectrum : FrameworkElement
{
    private static readonly Brush Track = MakeBrush(Color.FromRgb(38, 48, 47));
    private static readonly Brush Fill = MakeBrush(Color.FromRgb(199, 246, 123));
    private readonly double[] _display = new double[AudioSyncAnalysis.BandCount];
    private readonly DispatcherTimer _animation;
    private byte[]? _target;
    private long _lastFrame;

    public AudioSpectrum()
    {
        _animation = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1000d / 60) };
        _animation.Tick += (_, _) => AdvanceFrame();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _target is not null) BeginAnimation();
            else _animation.Stop();
        };
    }

    internal void Update(byte[]? bands)
    {
        _target = bands;
        if (bands is null)
        {
            _animation.Stop();
            Array.Clear(_display);
            InvalidateVisual();
        }
        else if (IsVisible && !_animation.IsEnabled) BeginAnimation();
    }

    private void BeginAnimation()
    {
        _lastFrame = Environment.TickCount64;
        _animation.Start();
    }

    private void AdvanceFrame()
    {
        if (_target is not { } target) return;
        long now = Environment.TickCount64;
        double milliseconds = now - _lastFrame;
        _lastFrame = now;
        bool moving = false;
        for (int i = 0; i < _display.Length; i++)
        {
            double next = Smooth(_display[i], target[i] / 255d, milliseconds);
            moving |= Math.Abs(next - target[i] / 255d) > 0.001;
            _display[i] = next;
        }
        if (!moving) _animation.Stop();
        InvalidateVisual();
    }

    // WLED App v8.1.0-beta.1 display smoothing, normalized to the elapsed frame time.
    internal static double Smooth(double current, double target, double milliseconds) =>
        target + (current - target) * Math.Pow(target >= current ? 0.45 : 0.80, Math.Clamp(milliseconds / (1000d / 60), 0, 4));

    protected override void OnRender(DrawingContext drawingContext)
    {
        double slot = ActualWidth / AudioSyncAnalysis.BandCount;
        double gap = Math.Min(8, slot / 4);
        double barWidth = slot - gap;
        for (int i = 0; i < AudioSyncAnalysis.BandCount; i++)
        {
            double x = slot * i + gap / 2;
            drawingContext.DrawRoundedRectangle(Track, null, new Rect(x, 0, barWidth, ActualHeight), 3, 3);
            double height = ActualHeight * _display[i];
            if (height > 0)
                drawingContext.DrawRoundedRectangle(Fill, null, new Rect(x, ActualHeight - height, barWidth, height), 3, 3);
        }
    }

    private static Brush MakeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
