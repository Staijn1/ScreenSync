using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed record Settings
{
    public string Host { get; init; } = "wled.local";
    public ScreenRegion Region { get; init; }
    public int Brightness { get; init; } = 70;
    public int SmoothingMs { get; init; } = 15;
    public int UpdateHz { get; init; } = 60;
    public bool ReverseAmbientStrip { get; init; }
    public string Strategy { get; init; } = "Linear-light average";
    public double LuminanceWeight { get; init; } = 1;
    public int BrightestPercent { get; init; } = 20;
    public int TrimPercent { get; init; } = 10;
    public GameIntegrationSettings GameIntegration { get; init; } = new();
    public MusicSyncSettings MusicSync { get; init; } = new();
    public MusicSyncSettings[] MusicSyncOutputs { get; init; } = [];
}

public static class SettingsStore
{
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenSync");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    public static Settings Load()
    {
        try
        {
            return Parse(File.ReadAllText(FilePath));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    internal static Settings Parse(string json)
    {
        var root = JsonNode.Parse(json);
        // Read the previous persisted key solely for compatibility; saves only
        // emit the functional GameIntegration name. A current key takes priority.
        if (root is JsonObject obj && !obj.ContainsKey(nameof(Settings.GameIntegration)) && obj.TryGetPropertyValue("Desk", out var previous))
            obj[nameof(Settings.GameIntegration)] = previous?.DeepClone();
        var s = root?.Deserialize<Settings>() ?? new();
        var music = s.MusicSync ?? new();
        if (root?[nameof(Settings.MusicSync)] is JsonObject legacyMusic &&
            !legacyMusic.ContainsKey(nameof(MusicSyncSettings.Host)) &&
            legacyMusic["UseGameStrip"] is JsonValue flag && flag.TryGetValue<bool>(out bool useGameStrip))
            music = music with { Host = (useGameStrip ? s.GameIntegration?.Host : s.Host) ?? "" };
        var outputs = s.MusicSyncOutputs?.OfType<MusicSyncSettings>().Select(NormalizeMusic).ToArray() ?? [];
        return s with { Brightness = Math.Clamp(s.Brightness, 0, 100), SmoothingMs = Math.Clamp(s.SmoothingMs, 0, 200), UpdateHz = Math.Clamp(s.UpdateHz, 15, 120),
            Strategy = ColorStrategies.Normalize(s.Strategy), LuminanceWeight = Math.Clamp(s.LuminanceWeight, 0, 4),
            BrightestPercent = Math.Clamp(s.BrightestPercent, 1, 100), TrimPercent = Math.Clamp(s.TrimPercent, 0, 49),
            GameIntegration = (s.GameIntegration ?? new()).Normalize(), MusicSync = NormalizeMusic(music),
            MusicSyncOutputs = outputs.Length > 0 ? outputs : [NormalizeMusic(music)] };
    }

    private static MusicSyncSettings NormalizeMusic(MusicSyncSettings music) => music with
    {
        Host = music.Host?.Trim() ?? "",
        GainMode = Enum.IsDefined(music.GainMode) ? music.GainMode : MusicGainMode.Manual,
        Gain = float.IsFinite(music.Gain) ? Math.Clamp(music.Gain, 0, 30) : 1,
        Squelch = Math.Clamp(music.Squelch, 0, 100),
        Port = Math.Clamp(music.Port, 1, 65535)
    };
    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(Folder);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, true);
    }
}
