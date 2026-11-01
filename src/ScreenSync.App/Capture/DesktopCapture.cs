using ScreenSync.Core;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace ScreenSync.App.Capture;

public interface IScreenCapture : IDisposable
{
    Rgb[] Pixels { get; }
    int SampleWidth { get; }
    int SampleHeight { get; }
    bool Capture();
}

// All D3D resources are created, used and released on the single capture worker.
public sealed class DesktopCapture : IScreenCapture
{
    private readonly List<OutputCapture> _outputs = [];
    private readonly ScreenRegion _region;
    public Rgb[] Pixels { get; }
    public int SampleWidth { get; }
    public int SampleHeight { get; }
    public DesktopCapture(ScreenRegion region, int ledCount = 1)
    {
        if (!region.IsValid) throw new ArgumentException("Select a capture region first.");
        _region = region;
        double scale = Math.Min(1, Math.Sqrt(8192.0 / ((double)region.Width * region.Height)));
        // Preserve horizontal detail for individual LEDs, bounded by actual screen pixels.
        SampleWidth = Math.Max(Math.Max(1, (int)(region.Width * scale)), Math.Min(region.Width, ledCount));
        SampleHeight = Math.Max(1, Math.Min((int)(region.Height * scale), 8192 / SampleWidth));
        Pixels = new Rgb[SampleWidth * SampleHeight];
        try
        {
            using var factory = CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var d = output.Description;
                        if (!d.AttachedToDesktop) continue;
                        var b = d.DesktopCoordinates;
                        int left = Math.Max(region.X, b.Left), top = Math.Max(region.Y, b.Top);
                        int right = Math.Min(region.X + region.Width, b.Right), bottom = Math.Min(region.Y + region.Height, b.Bottom);
                        if (left >= right || top >= bottom) continue;
                        if (d.Rotation is not ModeRotation.Identity and not ModeRotation.Unspecified)
                            throw new NotSupportedException("Rotated displays are not supported yet. Select a landscape display.");
                        _outputs.Add(new OutputCapture(adapter, output, b.Left, b.Top,
                            new(left, top, right - left, bottom - top)));
                    }
                }
            }
            if (_outputs.Count == 0) throw new InvalidOperationException("The selected rectangle does not overlap an active display. Select it again.");
        }
        catch { Dispose(); throw; }
    }

    public bool Capture()
    {
        bool ready = true;
        foreach (var output in _outputs) ready &= output.Read(_region, Pixels, SampleWidth, SampleHeight);
        return ready;
    }

    public void Dispose() { foreach (var output in _outputs) output.Dispose(); _outputs.Clear(); }

    private sealed class OutputCapture : IDisposable
    {
        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private IDXGIOutputDuplication? _duplication;
        private ID3D11Texture2D? _staging;
        private readonly ScreenRegion _crop;
        private readonly int _originX, _originY;
        private bool _hasFrame;

        public OutputCapture(IDXGIAdapter adapter, IDXGIOutput output, int originX, int originY, ScreenRegion crop)
        {
            _crop = crop; _originX = originX; _originY = originY;
            try
            {
                D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0], out _device, out _context).CheckError();
                using var output1 = output.QueryInterface<IDXGIOutput1>();
                _duplication = output1.DuplicateOutput(_device);
                _staging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)crop.Width, Height = (uint)crop.Height,
                    MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new(1, 0), Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read
                });
            }
            catch { Dispose(); throw; }
        }

        public unsafe bool Read(ScreenRegion region, Rgb[] pixels, int width, int height)
        {
            var result = _duplication!.AcquireNextFrame(0, out _, out var resource);
            if (result.Code == unchecked((int)0x887A0027)) return _hasFrame; // Static desktop: retain previous samples.
            result.CheckError();
            try
            {
                using (resource)
                using (var texture = resource.QueryInterface<ID3D11Texture2D>())
                {
                    var box = new Box(_crop.X - _originX, _crop.Y - _originY, 0,
                        _crop.X - _originX + _crop.Width, _crop.Y - _originY + _crop.Height, 1);
                    _context!.CopySubresourceRegion(_staging!, 0, 0, 0, 0, texture, 0, box);
                }
                var mapped = _context!.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    // Regular grid across the entire ROI; proportional area weighting across displays.
                    for (int y = 0; y < height; y++)
                    {
                        int sy = region.Y + (int)((y + .5) * region.Height / height);
                        if (sy < _crop.Y || sy >= _crop.Y + _crop.Height) continue;
                        byte* row = (byte*)mapped.DataPointer + (sy - _crop.Y) * mapped.RowPitch;
                        for (int x = 0; x < width; x++)
                        {
                            int sx = region.X + (int)((x + .5) * region.Width / width);
                            if (sx < _crop.X || sx >= _crop.X + _crop.Width) continue;
                            byte* p = row + (sx - _crop.X) * 4;
                            pixels[y * width + x] = new(p[2], p[1], p[0]);
                        }
                    }
                }
                finally { _context.Unmap(_staging!, 0); }
                _hasFrame = true;
                return true;
            }
            finally { _duplication.ReleaseFrame().CheckError(); }
        }

        public void Dispose() { _staging?.Dispose(); _duplication?.Dispose(); _context?.Dispose(); _device?.Dispose(); }
    }
}
