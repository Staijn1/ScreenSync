using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.Core;

namespace ScreenSync.App;

public sealed class MusicColorWheel : FrameworkElement
{
    private const int ImageSize = 192;
    private static readonly Lazy<BitmapSource> Wheel = new(CreateWheel);
    private Rgb _color = new(255, 255, 255);
    private double _hue, _saturation;

    public MusicColorWheel()
    {
        Focusable = true;
        IsEnabledChanged += (_, _) => InvalidateVisual();
    }
    internal event Action<Rgb>? ColorChanged;

    internal void SetColor(Rgb color)
    {
        _color = color;
        var hsv = System.Drawing.Color.FromArgb(color.R, color.G, color.B);
        _hue = hsv.GetHue() * Math.PI / 180;
        int max = Math.Max(color.R, Math.Max(color.G, color.B));
        int min = Math.Min(color.R, Math.Min(color.G, color.B));
        _saturation = max == 0 ? 0 : (double)(max - min) / max;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        double radius = Math.Min(ActualWidth, ActualHeight) / 2 - 7;
        if (radius <= 0) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var bounds = new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
        context.PushOpacity(IsEnabled ? 1 : 0.45);
        context.DrawImage(Wheel.Value, bounds);
        var marker = new Point(center.X + Math.Cos(_hue) * _saturation * radius,
            center.Y + Math.Sin(_hue) * _saturation * radius);
        var brush = new SolidColorBrush(Color.FromRgb(_color.R, _color.G, _color.B));
        context.DrawEllipse(brush, new Pen(Brushes.Black, 3), marker, 6, 6);
        context.DrawEllipse(null, new Pen(Brushes.White, 1.5), marker, 6, 6);
        context.Pop();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        Point point = e.GetPosition(this);
        Select(point);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Select(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        Select(e.GetPosition(this));
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left: _hue -= Math.PI / 36; break;
            case Key.Right: _hue += Math.PI / 36; break;
            case Key.Up: _saturation = Math.Min(1, _saturation + 0.05); break;
            case Key.Down: _saturation = Math.Max(0, _saturation - 0.05); break;
            default: base.OnKeyDown(e); return;
        }
        ApplySelection();
        e.Handled = true;
    }

    private void Select(Point point)
    {
        double radius = Math.Min(ActualWidth, ActualHeight) / 2 - 7;
        if (radius <= 0) return;
        double x = (point.X - ActualWidth / 2) / radius;
        double y = (point.Y - ActualHeight / 2) / radius;
        _hue = Math.Atan2(y, x);
        _saturation = Math.Min(1, Math.Sqrt(x * x + y * y));
        ApplySelection();
    }

    private void ApplySelection()
    {
        var next = FromPolar(_hue, _saturation);
        if (_color == next) return;
        _color = next;
        InvalidateVisual();
        ColorChanged?.Invoke(_color);
    }

    private static BitmapSource CreateWheel()
    {
        var pixels = new byte[ImageSize * ImageSize * 4];
        for (int row = 0; row < ImageSize; row++)
        for (int column = 0; column < ImageSize; column++)
        {
            double x = (column + 0.5) * 2 / ImageSize - 1;
            double y = (row + 0.5) * 2 / ImageSize - 1;
            double radius = Math.Sqrt(x * x + y * y);
            if (radius > 1) continue;
            var color = FromPolar(Math.Atan2(y, x), radius);
            int offset = (row * ImageSize + column) * 4;
            pixels[offset] = color.B;
            pixels[offset + 1] = color.G;
            pixels[offset + 2] = color.R;
            pixels[offset + 3] = 255;
        }
        var bitmap = BitmapSource.Create(ImageSize, ImageSize, 96, 96, PixelFormats.Bgra32, null, pixels, ImageSize * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Rgb FromPolar(double angle, double saturation)
    {
        double hue = (angle * 3 / Math.PI % 6 + 6) % 6;
        double middle = saturation * (1 - Math.Abs(hue % 2 - 1));
        (double r, double g, double b) = (int)hue switch
        {
            0 => (saturation, middle, 0d), 1 => (middle, saturation, 0d),
            2 => (0d, saturation, middle), 3 => (0d, middle, saturation),
            4 => (middle, 0d, saturation), _ => (saturation, 0d, middle)
        };
        double baseLevel = 1 - saturation;
        return new((byte)Math.Round((baseLevel + r) * 255), (byte)Math.Round((baseLevel + g) * 255),
            (byte)Math.Round((baseLevel + b) * 255));
    }
}
