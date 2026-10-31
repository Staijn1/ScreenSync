using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.App;
using ScreenSync.App.Capture;
using ScreenSync.Core;
using System.Runtime.InteropServices;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--capture-check"))
        {
            using var capture = new DesktopCapture(new ScreenRegion(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79)));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!capture.Capture())
            {
                if (clock.Elapsed.TotalSeconds > 3) throw new Exception("No desktop frame received.");
                Thread.Sleep(10);
            }
            Console.WriteLine($"DXGI capture succeeded across the virtual desktop: {capture.SampleWidth} × {capture.SampleHeight} samples, {clock.Elapsed.TotalMilliseconds:F1} ms including initial readback. No image saved.");
            return;
        }
        var app = new App(); app.InitializeComponent();
        var window = new MainWindow { Width = 1320, Height = 900 };
        var content = (FrameworkElement)window.Content;
        window.Content = null; // Render a standalone visual; a hidden Window suppresses descendant rendering.
        content.Measure(new Size(1320, 900)); content.Arrange(new Rect(0, 0, 1320, 900)); content.UpdateLayout();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        content.UpdateLayout();
        var target = new RenderTargetBitmap(1320, 900, 96, 96, PixelFormats.Pbgra32);
        target.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(target));
        string path = args.Length > 0 ? args[0] : "artifacts/gui-check.png";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path); encoder.Save(file);
        Console.WriteLine($"WPF XAML loaded and rendered: {Path.GetFullPath(path)}");
    }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
