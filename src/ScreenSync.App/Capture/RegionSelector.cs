using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenSync.Core;

namespace ScreenSync.App.Capture;

public sealed class RegionSelector : Window
{
    private readonly Canvas _canvas = new();
    private readonly Rectangle _selection = new() { Stroke = new SolidColorBrush(Color.FromRgb(199, 246, 123)), StrokeThickness = 2,
        Fill = new SolidColorBrush(Color.FromArgb(40, 199, 246, 123)) };
    private NativePoint? _start;
    public ScreenRegion SelectedRegion { get; private set; }

    public RegionSelector()
    {
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(95, 8, 12, 16)); Topmost = true; ShowInTaskbar = false;
        Cursor = Cursors.Cross; Content = _canvas;
        _canvas.Children.Add(_selection);
        var instruction = new Border { Background = new SolidColorBrush(Color.FromRgb(25, 29, 33)), CornerRadius = new(10), Padding = new(20),
            Child = new TextBlock { Text = "Drag around your windshield or dashboard • Esc to cancel", Foreground = Brushes.White, FontSize = 17 } };
        _canvas.Children.Add(instruction); Canvas.SetLeft(instruction, 35); Canvas.SetTop(instruction, 35);
        SourceInitialized += (_, _) => SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1),
            GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79), 0x0040);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { DialogResult = false; e.Handled = true; } };
        MouseLeftButtonDown += (_, _) => { GetCursorPos(out var p); _start = p; CaptureMouse(); Draw(p); };
        MouseMove += (_, _) => { if (_start is not null) { GetCursorPos(out var p); Draw(p); } };
        MouseLeftButtonUp += (_, _) =>
        {
            if (_start is not { } start) return;
            GetCursorPos(out var end); ReleaseMouseCapture();
            SelectedRegion = new(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y), Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
            if (SelectedRegion.Width >= 4 && SelectedRegion.Height >= 4) DialogResult = true;
            else _start = null;
        };
    }
    private void Draw(NativePoint p)
    {
        if (_start is not { } start) return;
        var a = PointFromScreen(new(start.X, start.Y)); var b = PointFromScreen(new(p.X, p.Y));
        Canvas.SetLeft(_selection, Math.Min(a.X, b.X)); Canvas.SetTop(_selection, Math.Min(a.Y, b.Y));
        _selection.Width = Math.Abs(a.X - b.X); _selection.Height = Math.Abs(a.Y - b.Y);
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
