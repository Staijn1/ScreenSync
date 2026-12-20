using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using ScreenSync.Core;
using Serilog;

namespace ScreenSync.App.Services;

public sealed record TelemetryRead(string RunKey, bool GamePresent, TelemetryFrame? Frame, string Message);

public interface ITelemetrySource : IDisposable
{
    TelemetryRead Read(RacingGame requested);
}

// Kunos Windows shared-memory layouts use 4-byte packing. Read only the required fields.
public static class KunosTelemetryParser
{
    private const int EvoMaxRpmOffset = 588;
    private const int EvoDriverFlagOffset = 2404;
    private const int EvoGlobalFlagOffset = 2408;
    private const int EvoCarOffset = 3086;
    private const int EvoCarLength = 33;

    internal static int PhysicsLength(RacingGame game) => game == RacingGame.AssettoCorsaEvo ? EvoMaxRpmOffset + 4 : 24;
    internal static int GraphicsLength(RacingGame game) => game switch
    {
        RacingGame.AssettoCorsa => 272,
        RacingGame.Competizione => 1532,
        RacingGame.AssettoCorsaEvo => EvoCarOffset + EvoCarLength,
        _ => 0
    };
    internal static int StaticLength(RacingGame game) => game == RacingGame.AssettoCorsaEvo ? 0 : 416;

    public static TelemetryFrame Parse(RacingGame game, ReadOnlySpan<byte> physics, ReadOnlySpan<byte> graphics, ReadOnlySpan<byte> info)
    {
        int graphicsLength = GraphicsLength(game);
        if (graphicsLength == 0 || physics.Length < PhysicsLength(game) || graphics.Length < graphicsLength || info.Length < StaticLength(game))
            throw new InvalidDataException("Unsupported or incomplete shared-memory layout.");
        bool evo = game == RacingGame.AssettoCorsaEvo;
        int status = Int(graphics, 4), rpm = Int(physics, 20), max = MaxRpm(game, physics, info), gear = Int(physics, 16) - 1;
        string car = (evo ? Encoding.UTF8.GetString(graphics.Slice(EvoCarOffset, EvoCarLength))
            : Encoding.Unicode.GetString(info.Slice(68, 66))).Split('\0')[0].Trim();
        bool validMax = max is >= 500 and <= 30000 || (evo && max == 0);
        if (status is < 0 or > 3 || rpm is < -30000 or > 30000 || gear is < -1 or > 10 || !validMax || car.Length == 0)
            throw new InvalidDataException("Game telemetry is not ready or its layout is unsupported.");
        // A stalled engine can oscillate through negative angular velocity. The
        // lighting display treats backwards/zero rotation as stopped, not lost data.
        rpm = Math.Max(0, rpm);
        bool live = status == 2 && !InSetup(game, graphics);
        if (evo)
            return new(game, car, rpm, max, gear, live,
                EvoFlag(Int(graphics, EvoDriverFlagOffset)), EvoFlag(Int(graphics, EvoGlobalFlagOffset)));

        int value = Int(graphics, game == RacingGame.Competizione ? 1224 : 268);
        var driver = value >= 0 && value <= (game == RacingGame.Competizione ? 8 : 6) ? (RaceFlag)value : RaceFlag.None;
        RaceFlag global = RaceFlag.None;
        int sectors = 0;
        if (game == RacingGame.Competizione)
        {
            global = Int(graphics, 1528) != 0 ? RaceFlag.Red : Int(graphics, 1500) != 0 ? RaceFlag.Yellow :
                Int(graphics, 1524) != 0 ? RaceFlag.Chequered : Int(graphics, 1516) != 0 ? RaceFlag.White :
                Int(graphics, 1520) != 0 ? RaceFlag.Green : RaceFlag.None;
            for (int i = 0; i < 3; i++) if (Int(graphics, 1504 + i * 4) != 0) sectors |= 1 << i;
        }
        return new(game, car, rpm, max, gear, live, driver, global, sectors);
    }

    internal static int MaxRpm(RacingGame game, ReadOnlySpan<byte> physics, ReadOnlySpan<byte> info) =>
        game == RacingGame.AssettoCorsaEvo ? Int(physics, EvoMaxRpmOffset) : Int(info, 412);

    internal static bool InSetup(RacingGame game, ReadOnlySpan<byte> graphics) =>
        game == RacingGame.Competizione && Int(graphics, 1256) != 0;

    // EVO's flag values are different from AC/ACC. Display the slippery-surface flag as a yellow caution.
    private static RaceFlag EvoFlag(int value) => value switch
    {
        1 => RaceFlag.White,
        2 => RaceFlag.Green,
        3 => RaceFlag.Red,
        4 => RaceFlag.Blue,
        5 or 10 => RaceFlag.Yellow,
        6 => RaceFlag.Black,
        7 => RaceFlag.Penalty,
        8 => RaceFlag.Chequered,
        9 => RaceFlag.Orange,
        _ => RaceFlag.None
    };

    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
}

public sealed class GameTelemetry : ITelemetrySource
{
    private MemoryMappedFile? _physics, _graphics, _static;
    private MemoryMappedViewAccessor? _pv, _gv, _sv;
    private readonly byte[] _p = new byte[KunosTelemetryParser.PhysicsLength(RacingGame.AssettoCorsaEvo)];
    private readonly byte[] _g = new byte[KunosTelemetryParser.GraphicsLength(RacingGame.AssettoCorsaEvo)];
    private readonly byte[] _s = new byte[416];
    private string _runKey = "";
    private string _detectedKey = "";
    private RacingGame _detectedGame;
    private RacingGame _requestedGame;
    private bool _ambiguous;
    private int _lastPhysics, _lastGraphics;
    private bool _physicsAdvanced, _graphicsAdvanced;
    private long _physicsAt, _graphicsAt, _detectAt;
    private TelemetryFrame? _lastLiveFrame;
    private long _lastLiveAt;
    private readonly Func<long> _clock;
    private readonly Func<RacingGame, (RacingGame Game, string Key, bool Ambiguous)> _detect;
    private readonly Func<RacingGame, string> _mapPrefix;
    private readonly TelemetryDiagnostics _diagnostics;
    private long Now => _clock();
    public GameTelemetry() : this(DetectGame, () => Environment.TickCount64,
        game => game == RacingGame.AssettoCorsaEvo ? "Local\\acevo_pmf_" : "Local\\acpmf_") { }
    internal GameTelemetry(Func<RacingGame, (RacingGame Game, string Key, bool Ambiguous)> detect, Func<long> clock, Func<RacingGame, string> mapPrefix)
    {
        _detect = detect; _clock = clock; _mapPrefix = mapPrefix;
        _diagnostics = new(Log.ForContext<GameTelemetry>().ForContext("Output", "GameIntegration"), clock);
    }

    public TelemetryRead Read(RacingGame requested)
    {
        var read = ReadCore(requested);
        _diagnostics.Observe(read, _detectedGame);
        return read;
    }

    private TelemetryRead ReadCore(RacingGame requested)
    {
        if (Now >= _detectAt || requested != _requestedGame)
        {
            _detectAt = Now + 500;
            _requestedGame = requested;
            (_detectedGame, _detectedKey, _ambiguous) = _detect(requested);
        }
        if (_ambiguous)
        {
            _diagnostics.Issue("AmbiguousGameProcesses");
            CloseMaps(); _runKey = "";
            return new("", false, null, "Multiple games are open. Close the other games or select Assetto Corsa EVO if it is running.");
        }
        var game = _detectedGame;
        string key = _detectedKey;
        if (requested != RacingGame.Auto && requested != game) game = RacingGame.Auto;
        if (key != _runKey) { CloseMaps(); _runKey = key; }
        if (game == RacingGame.Auto) { CloseMaps(); return new(key, false, null, "Waiting for selected game. Ambient Lighting remains manual."); }
        bool graphicsStable = false;
        int physicsLength = KunosTelemetryParser.PhysicsLength(game);
        int graphicsLength = KunosTelemetryParser.GraphicsLength(game);
        int staticLength = KunosTelemetryParser.StaticLength(game);
        try
        {
            if (_pv is null)
            {
                string prefix = _mapPrefix(game);
                _physics = MemoryMappedFile.OpenExisting(prefix + "physics", MemoryMappedFileRights.Read);
                _graphics = MemoryMappedFile.OpenExisting(prefix + "graphics", MemoryMappedFileRights.Read);
                if (staticLength > 0)
                {
                    _static = MemoryMappedFile.OpenExisting(prefix + "static", MemoryMappedFileRights.Read);
                    _sv = _static.CreateViewAccessor(0, staticLength, MemoryMappedFileAccess.Read);
                }
                _pv = _physics.CreateViewAccessor(0, physicsLength, MemoryMappedFileAccess.Read);
                _gv = _graphics.CreateViewAccessor(0, graphicsLength, MemoryMappedFileAccess.Read);
                _lastPhysics = _pv.ReadInt32(0); _lastGraphics = _gv.ReadInt32(0);
                _physicsAt = _graphicsAt = Now;
            }
            // Read graphics independently so an explicit pause/replay is honored
            // even if physics is temporarily inconsistent.
            graphicsStable = CopyStable(_gv!, _g, graphicsLength);
            bool physicsStable = CopyStable(_pv, _p, physicsLength);
            if (!graphicsStable || !physicsStable)
            {
                _diagnostics.Issue("InconsistentSharedMemory");
                return TransientRead(key, game, graphicsStable, "Waiting for a consistent telemetry frame.");
            }
            _sv?.ReadArray(0, _s, 0, staticLength);
            int p = BitConverter.ToInt32(_p), g = BitConverter.ToInt32(_g);
            if (p != _lastPhysics) { _lastPhysics = p; _physicsAt = Now; _physicsAdvanced = true; }
            if (g != _lastGraphics) { _lastGraphics = g; _graphicsAt = Now; _graphicsAdvanced = true; }
            int rawRpm = BitConverter.ToInt32(_p, 20);
            if (rawRpm < 0 && BitConverter.ToInt32(_g, 4) == 2 && !KunosTelemetryParser.InSetup(game, _g))
                _diagnostics.Issue("NegativeEngineRpm", rawRpm, KunosTelemetryParser.MaxRpm(game, _p, _s), BitConverter.ToInt32(_p, 16), BitConverter.ToInt32(_g, 4));
            var frame = KunosTelemetryParser.Parse(game, _p.AsSpan(0, physicsLength), _g.AsSpan(0, graphicsLength), _s.AsSpan(0, staticLength));
            bool fresh = _physicsAdvanced && _graphicsAdvanced && Now - _physicsAt < 1000 && Now - _graphicsAt < 1000;
            if (frame.Live && !fresh && (Now - _physicsAt >= 1000 || Now - _graphicsAt >= 1000)) _diagnostics.Issue("StalePackets", rawRpm);
            frame = frame with { Live = frame.Live && fresh };
            if (frame.Live) { _lastLiveFrame = frame; _lastLiveAt = Now; }
            else _lastLiveFrame = null;
            return new(key, true, frame, !fresh ? "Waiting for fresh telemetry." : frame.Live ? "Live driving" : "Paused, replay or garage — previous WLED state restored.");
        }
        catch (InvalidDataException ex)
        {
            // A stalled AC engine can alternate between usable and rejected samples.
            // Treating each rejection as a session ending restores WLED's previous
            // effect between live frames, causing distracting flashes while driving.
            // An isolated bad sample must not relinquish lighting ownership.
            _diagnostics.Issue("InvalidSample", BitConverter.ToInt32(_p, 20), KunosTelemetryParser.MaxRpm(game, _p, _s), BitConverter.ToInt32(_p, 16), BitConverter.ToInt32(_g, 4));
            return TransientRead(key, game, graphicsStable, $"Telemetry unavailable: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _diagnostics.Issue("SharedMemoryUnavailable");
            CloseMaps();
            return new(key, true, null, ex is FileNotFoundException ? "Waiting for game shared memory." : $"Telemetry unavailable: {ex.Message}");
        }
    }

    private TelemetryRead TransientRead(string key, RacingGame game, bool graphicsStable, string message)
    {
        bool explicitlyInactive = graphicsStable && (BitConverter.ToInt32(_g, 4) is 0 or 1 or 3 ||
            KunosTelemetryParser.InSetup(game, _g));
        if (explicitlyInactive) _lastLiveFrame = null;
        if (_lastLiveFrame is { } previous && Now - _lastLiveAt < 1000)
            return new(key, true, previous with { Rpm = 0 }, "Brief telemetry interruption — keeping lighting active with RPM at zero.");
        return new(key, true, null, message);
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
    private static (RacingGame, string, bool) DetectGame(RacingGame requested)
    {
        string evo = requested is RacingGame.Auto or RacingGame.AssettoCorsaEvo ? Find("AssettoCorsaEVO") : "";
        var evoGame = evo.Length > 0 ? (RacingGame.AssettoCorsaEvo, $"EVO:{evo}", false) : (RacingGame.Auto, "", false);
        if (requested == RacingGame.AssettoCorsaEvo) return evoGame;

        string ac = Find("acs", "acs_x86"), acc = Find("AC2-Win64-Shipping");
        bool legacyRunning = ac.Length > 0 || acc.Length > 0;
        if ((ac.Length > 0 && acc.Length > 0) || (evo.Length > 0 && legacyRunning)) return (RacingGame.Auto, "", true);
        return ac.Length > 0 ? (RacingGame.AssettoCorsa, $"AC:{ac}", false) :
            acc.Length > 0 ? (RacingGame.Competizione, $"ACC:{acc}", false) : evoGame;
    }
    private void CloseMaps()
    {
        _pv?.Dispose(); _gv?.Dispose(); _sv?.Dispose(); _physics?.Dispose(); _graphics?.Dispose(); _static?.Dispose();
        _pv = _gv = _sv = null; _physics = _graphics = _static = null;
        _physicsAdvanced = _graphicsAdvanced = false;
        _lastLiveFrame = null;
    }
    public void Dispose() => CloseMaps();
}
