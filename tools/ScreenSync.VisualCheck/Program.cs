using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ScreenSync.App;
using ScreenSync.App.Capture;
using ScreenSync.Core;
using System.Runtime.InteropServices;
using System.Windows.Controls;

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
        if (args.Contains("--styles"))
        {
            var board = new StackPanel { Background = new SolidColorBrush(Color.FromRgb(16, 18, 20)), Margin = new Thickness(0) };
            System.Windows.Documents.TextElement.SetForeground(board, new SolidColorBrush(Color.FromRgb(237, 240, 243)));
            board.Children.Add(new TextBlock { Text = "ScreenSync · control styles", FontSize = 24, Margin = new Thickness(24) });
            foreach (var item in new[] { ("Start lighting", true), ("Stop lighting", true), ("Retry restoration", true), ("Start lighting (disabled)", false) })
                board.Children.Add(new Button { Content = item.Item1, IsEnabled = item.Item2, Style = (Style)app.FindResource("Primary"), Margin = new Thickness(24, 0, 24, 12) });
            foreach (var text in new[] { "Hostname or IPv4 address, without http://", "Time constant; 0 ms gives the fastest response. Adjust smoothing to balance responsiveness against flicker." })
            {
                var tip = new ToolTip { Content = text };
                tip.Measure(new Size(512, 100)); tip.Arrange(new Rect(new Point(), tip.DesiredSize)); tip.UpdateLayout();
                var tipBitmap = new RenderTargetBitmap(512, 100, 96, 96, PixelFormats.Pbgra32); tipBitmap.Render(tip);
                board.Children.Add(new Image { Source = tipBitmap, Height = 100, Margin = new Thickness(24, 0, 24, 0), Stretch = Stretch.None });
            }
            board.Measure(new Size(560, 540)); board.Arrange(new Rect(0, 0, 560, 540)); board.UpdateLayout();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            board.UpdateLayout();
            var bitmap = new RenderTargetBitmap(560, 540, 96, 96, PixelFormats.Pbgra32); bitmap.Render(board);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory("artifacts");
            using var stream = File.Create("artifacts/control-styles.png"); png.Save(stream);
            Console.WriteLine("Rendered enabled/disabled primary buttons and tooltip styles: artifacts/control-styles.png");
            return;
        }
        var window = new MainWindow { Width = 1320, Height = 900 };
        if (args.Contains("--game-integration") || args.Contains("--game-integration-details"))
        {
            ((Button)window.FindName("GameIntegrationNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        var content = (FrameworkElement)window.Content;
        System.Windows.Documents.TextElement.SetForeground(content, window.Foreground);
        window.Content = null; // Render a standalone visual; a hidden Window suppresses descendant rendering.
        content.Measure(new Size(1320, 900)); content.Arrange(new Rect(0, 0, 1320, 900)); content.UpdateLayout();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        content.UpdateLayout();
        if (args.Contains("--game-integration-details"))
        {
            var integration = (ScreenSync.App.GameIntegrationPanel)window.FindName("GameIntegrationPage");
            ((ScrollViewer)integration.Content).ScrollToVerticalOffset(480);
            content.UpdateLayout();
        }
        var target = new RenderTargetBitmap(1320, 900, 96, 96, PixelFormats.Pbgra32);
        target.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(target));
        string path = args.FirstOrDefault(a => !a.StartsWith("--")) ?? (args.Contains("--game-integration-details") ? "artifacts/game-integration-details-check.png" : args.Contains("--game-integration") ? "artifacts/game-integration-check.png" : "artifacts/gui-check.png");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path); encoder.Save(file);
        Console.WriteLine($"WPF XAML loaded and rendered: {Path.GetFullPath(path)}");
    }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
