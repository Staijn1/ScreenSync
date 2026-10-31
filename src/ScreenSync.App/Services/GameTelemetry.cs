using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed record TelemetryRead(string RunKey, bool GamePresent, TelemetryFrame? Frame, string Message);

public interface ITelemetrySource : IDisposable
{
    TelemetryRead Read(RacingGame requested);
}

// Kunos Windows shared-memory layouts: pack=4, wchar_t=2. Read only the needed
// prefixes, not third-party native structs whose packing/field lists can differ.
public static class KunosTelemetryParser
{
    public static TelemetryFrame Parse(RacingGame game, ReadOnlySpan<byte> physics, ReadOnlySpan<byte> graphics, ReadOnlySpan<byte> info)
    {
        if (game is not (RacingGame.AssettoCorsa or RacingGame.Competizione) || physics.Length < 24 || info.Length < 416 || graphics.Length < (game == RacingGame.Competizione ? 1532 : 272))
            throw new InvalidDataException("Unsupported or incomplete shared-memory layout.");
        int status = Int(graphics, 4), rpm = Int(physics, 20), max = Int(info, 412), gear = Int(physics, 16) - 1;
        string car = Encoding.Unicode.GetString(info.Slice(68, 66)).Split('\0')[0].Trim();
        if (status is < 0 or > 3 || rpm is < 0 or > 30000 || gear is < -1 or > 10 || max is < 500 or > 30000 || car.Length == 0)
            throw new InvalidDataException("Game telemetry is not ready or its layout is unsupported.");
        int value = Int(graphics, game == RacingGame.Competizione ? 1224 : 268);
        var driver = value >= 0 && value <= (game == RacingGame.Competizione ? 8 : 6) ? (RaceFlag)value : RaceFlag.None;
        RaceFlag global = RaceFlag.None;
        int sectors = 0;
        bool live = status == 2;
        if (game == RacingGame.Competizione)
        {
            global = Int(graphics, 1528) != 0 ? RaceFlag.Red : Int(graphics, 1500) != 0 ? RaceFlag.Yellow :
                Int(graphics, 1524) != 0 ? RaceFlag.Chequered : Int(graphics, 1516) != 0 ? RaceFlag.White :
                Int(graphics, 1520) != 0 ? RaceFlag.Green : RaceFlag.None;
            for (int i = 0; i < 3; i++) if (Int(graphics, 1504 + i * 4) != 0) sectors |= 1 << i;
            live &= Int(graphics, 1256) == 0; // Restore while ACC's setup/garage menu is open.
        }
        return new(game, car, rpm, max, gear, live, driver, global, sectors);
    }
    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
}

public sealed class GameTelemetry : ITelemetrySource
{
    private MemoryMappedFile? _physics, _graphics, _static;
    private MemoryMappedViewAccessor? _pv, _gv, _sv;
    private readonly byte[] _p = new byte[24], _g = new byte[1532], _s = new byte[416];
    private string _runKey = "";
    private string _detectedKey = "";
    private RacingGame _detectedGame;
    private int _lastPhysics, _lastGraphics;
    private bool _physicsAdvanced, _graphicsAdvanced;
    private long _physicsAt, _graphicsAt, _detectAt;
    private readonly Func<long> _clock;
    private readonly Func<(RacingGame Game, string Key, bool Ambiguous)> _detect;
    private readonly string _mapPrefix;
    private long Now => _clock();
    public GameTelemetry() : this(DetectGame, () => Environment.TickCount64, "Local\\acpmf_") { }
    internal GameTelemetry(Func<(RacingGame Game, string Key, bool Ambiguous)> detect, Func<long> clock, string mapPrefix)
    { _detect = detect; _clock = clock; _mapPrefix = mapPrefix; }

    public TelemetryRead Read(RacingGame requested)
    {
        if (Now >= _detectAt)
        {
            _detectAt = Now + 500;
            var detected = _detect();
            if (detected.Ambiguous)
            {
                CloseMaps(); _detectedKey = ""; _detectedGame = RacingGame.Auto;
                return new("", false, null, "Both games are open and share telemetry map names. Close one game.");
            }
            _detectedGame = detected.Game;
            _detectedKey = detected.Key;
        }
        var game = _detectedGame;
        string key = _detectedKey;
        if (requested != RacingGame.Auto && requested != game) game = RacingGame.Auto;
        if (key != _runKey) { CloseMaps(); _runKey = key; }
        if (game == RacingGame.Auto) { CloseMaps(); return new(key, false, null, "Waiting for selected game. Ambient Lighting remains manual."); }
        try
        {
            if (_pv is null)
            {
                _physics = MemoryMappedFile.OpenExisting(_mapPrefix + "physics", MemoryMappedFileRights.Read);
                _graphics = MemoryMappedFile.OpenExisting(_mapPrefix + "graphics", MemoryMappedFileRights.Read);
                _static = MemoryMappedFile.OpenExisting(_mapPrefix + "static", MemoryMappedFileRights.Read);
                _pv = _physics.CreateViewAccessor(0, 24, MemoryMappedFileAccess.Read);
                _gv = _graphics.CreateViewAccessor(0, game == RacingGame.Competizione ? 1532 : 272, MemoryMappedFileAccess.Read);
                _sv = _static.CreateViewAccessor(0, 416, MemoryMappedFileAccess.Read);
                _lastPhysics = _pv.ReadInt32(0); _lastGraphics = _gv.ReadInt32(0);
                _physicsAt = _graphicsAt = Now;
            }
            if (!CopyStable(_pv, _p, 24) || !CopyStable(_gv!, _g, game == RacingGame.Competizione ? 1532 : 272))
                return new(key, true, null, "Waiting for a consistent telemetry frame.");
            _sv!.ReadArray(0, _s, 0, _s.Length);
            int p = BitConverter.ToInt32(_p), g = BitConverter.ToInt32(_g);
            if (p != _lastPhysics) { _lastPhysics = p; _physicsAt = Now; _physicsAdvanced = true; }
            if (g != _lastGraphics) { _lastGraphics = g; _graphicsAt = Now; _graphicsAdvanced = true; }
            var frame = KunosTelemetryParser.Parse(game, _p, _g, _s);
            bool fresh = _physicsAdvanced && _graphicsAdvanced && Now - _physicsAt < 1000 && Now - _graphicsAt < 1000;
            frame = frame with { Live = frame.Live && fresh };
            return new(key, true, frame, !fresh ? "Waiting for fresh telemetry." : frame.Live ? "Live driving" : "Paused, replay or garage — previous WLED state restored.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            CloseMaps();
            return new(key, true, null, ex is FileNotFoundException ? "Waiting for game shared memory." : $"Telemetry unavailable: {ex.Message}");
        }
    }

    private static bool CopyStable(MemoryMappedViewAccessor view, byte[] buffer, int length)
    {
        for (int i = 0; i < 3; i++)
        {
            int before = view.ReadInt32(0);
            view.ReadArray(0, buffer, 0, length);
            if (before == BitConverter.ToInt32(buffer) && before == view.ReadInt32(0)) return true;
        }
        return false;
    }
    private static string Find(params string[] names)
    {
        foreach (string name in names)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                    try { return $"{process.Id}:{process.StartTime.Ticks}"; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return "";
    }
    private static (RacingGame, string, bool) DetectGame()
    {
        string ac = Find("acs", "acs_x86"), acc = Find("AC2-Win64-Shipping");
        return ac.Length > 0 && acc.Length > 0 ? (RacingGame.Auto, "", true) :
            ac.Length > 0 ? (RacingGame.AssettoCorsa, $"AC:{ac}", false) :
            acc.Length > 0 ? (RacingGame.Competizione, $"ACC:{acc}", false) : (RacingGame.Auto, "", false);
    }
    private void CloseMaps()
    {
        _pv?.Dispose(); _gv?.Dispose(); _sv?.Dispose(); _physics?.Dispose(); _graphics?.Dispose(); _static?.Dispose();
        _pv = _gv = _sv = null; _physics = _graphics = _static = null;
        _physicsAdvanced = _graphicsAdvanced = false;
    }
    public void Dispose() => CloseMaps();
}
