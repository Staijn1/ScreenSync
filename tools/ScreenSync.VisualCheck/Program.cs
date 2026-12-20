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
        if (args.Contains("--logging-check"))
        {
            int failures = 0;
            Serilog.Debugging.SelfLog.Enable(_ => Interlocked.Increment(ref failures));
            try
            {
                if (!ScreenSync.App.Services.AppLogging.Initialize()) throw new Exception("Seq logging is not configured. Run tools/Set-SeqApiKey.ps1 first.");
                string probeId = Guid.NewGuid().ToString("N");
                Serilog.Log.Information("ScreenSync application logging check {ProbeId}", probeId);
                var flushTime = System.Diagnostics.Stopwatch.StartNew();
                ScreenSync.App.Services.AppLogging.ShutdownAsync().GetAwaiter().GetResult();
                if (failures > 0 || flushTime.Elapsed.TotalSeconds >= 3) throw new Exception("Logging delivery reported an error or timed out. Check the endpoint and ingestion key.");
                Console.WriteLine($"Serilog pipeline flushed successfully. Search Seq for Application = 'ScreenSync' and ProbeId = '{probeId}'. No lighting was started.");
            }
            finally { Serilog.Debugging.SelfLog.Disable(); }
            return;
        }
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
        if (args.Contains("--algorithm-check"))
        {
            var selector = (ComboBox)window.FindName("StrategyBox");
            if (!selector.IsEnabled || selector.Items.Count != 5) throw new Exception("Algorithm selector is unavailable.");
            foreach (string name in ColorStrategies.Names)
            {
                selector.SelectedItem = name;
                if (string.IsNullOrWhiteSpace(((TextBlock)window.FindName("StrategyDescription")).Text)) throw new Exception("Algorithm has no explanation.");
                foreach (var (panel, expected) in new[] { ("WeightOptions", ColorStrategies.Weighted), ("BrightestOptions", ColorStrategies.Brightest), ("TrimOptions", ColorStrategies.Trimmed) })
                    if ((((FrameworkElement)window.FindName(panel)).Visibility == Visibility.Visible) != (name == expected))
                        throw new Exception($"Incorrect parameter controls for {name}.");
            }
            selector.SelectedItem = ColorStrategies.Weighted;
            Console.WriteLine("All five algorithm selections update their descriptions and parameter controls.");
        }
        string? strategyArgument = args.FirstOrDefault(a => a.StartsWith("--strategy="));
        if (strategyArgument is not null) ((ComboBox)window.FindName("StrategyBox")).SelectedItem = strategyArgument[11..];
        if (args.Contains("--icon-check"))
        {
            if (window.Icon is null) throw new Exception("Main window has no taskbar icon.");
            using var icon = Application.GetResourceStream(new Uri("/ScreenSync.App;component/Assets/ScreenSync.ico", UriKind.Relative)).Stream;
            var decoder = new IconBitmapDecoder(icon, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var expected = new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
            if (!decoder.Frames.Select(f => f.PixelWidth).Order().SequenceEqual(expected)) throw new Exception("Missing icon resolutions.");
            var board = new StackPanel { Background = new SolidColorBrush(Color.FromRgb(16, 18, 20)), Width = 560 };
            board.Children.Add(new TextBlock { Text = "ScreenSync · application icon", Foreground = Brushes.White, FontSize = 22, Margin = new Thickness(20) });
            var row = new WrapPanel { Margin = new Thickness(12) };
            foreach (var frame in decoder.Frames)
            {
                var rgba = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
                rgba.CopyPixels(pixels, frame.PixelWidth * 4, 0);
                if (pixels[3] != 0) throw new Exception("Icon corner transparency was lost.");
                var item = new StackPanel { Margin = new Thickness(8) };
                item.Children.Add(new Image { Source = frame, Width = frame.PixelWidth, Height = frame.PixelHeight, Stretch = Stretch.None });
                item.Children.Add(new TextBlock { Text = $"{frame.PixelWidth} px", Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
                row.Children.Add(item);
            }
            board.Children.Add(row);
            board.Measure(new Size(560, 600)); board.Arrange(new Rect(0, 0, 560, board.DesiredSize.Height)); board.UpdateLayout();
            var bitmap = new RenderTargetBitmap(560, (int)Math.Ceiling(board.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(board);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory("artifacts");
            using var iconPreviewFile = File.Create("artifacts/app-icon-check.png"); png.Save(iconPreviewFile);
            Console.WriteLine("Main window icon resource loaded; all ten resolutions retain transparency. Rendered artifacts/app-icon-check.png");
            return;
        }
        if (args.Contains("--game-integration") || args.Contains("--game-integration-details"))
        {
            ((Button)window.FindName("GameIntegrationNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        if (args.Contains("--music-sync"))
        {
            ((Button)window.FindName("MusicSyncNav")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var workspace = (MusicSyncWorkspace)window.FindName("MusicSyncPage");
            var tabs = (TabControl)workspace.FindName("Outputs");
            var music = (MusicSyncPanel)((TabItem)tabs.SelectedItem).Content;
            var presets = (ComboBox)music.FindName("PresetBox");
            presets.ApplyTemplate();
            if (workspace.Visibility != Visibility.Visible ||
                music.FindName("DeviceBox") is not ComboBox ||
                music.FindName("Spectrum") is not AudioSpectrum ||
                music.FindName("ColorWheel") is not MusicColorWheel ||
                music.FindName("PresetInfoButton") is not Button ||
                presets.Template.FindName("DropDownScrollViewer", presets) is not ScrollViewer ||
                ((Button)music.FindName("StartButton")).IsEnabled)
                throw new Exception("Music Sync should show discovery, scrollable presets, spectrum, and color controls.");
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
        string path = args.FirstOrDefault(a => !a.StartsWith("--")) ?? (args.Contains("--music-sync") ? "artifacts/music-sync-check.png" : args.Contains("--game-integration-details") ? "artifacts/game-integration-details-check.png" : args.Contains("--game-integration") ? "artifacts/game-integration-check.png" : "artifacts/gui-check.png");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path); encoder.Save(file);
        Console.WriteLine($"WPF XAML loaded and rendered: {Path.GetFullPath(path)}");
    }
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
