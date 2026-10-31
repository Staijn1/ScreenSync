using System.IO;
using System.Text.Json;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

public sealed record Settings
{
    public string Host { get; init; } = "wled.local";
    public ScreenRegion Region { get; init; }
    public int Brightness { get; init; } = 70;
    public int SmoothingMs { get; init; } = 15;
    public int UpdateHz { get; init; } = 60;
    public string Strategy { get; init; } = "Linear-light average";
}

public static class SettingsStore
{
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenSync");
    private static string FilePath => Path.Combine(Folder, "settings.json");
    public static Settings Load()
    {
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new();
            return s with { Brightness = Math.Clamp(s.Brightness, 0, 100), SmoothingMs = Math.Clamp(s.SmoothingMs, 0, 200), UpdateHz = Math.Clamp(s.UpdateHz, 15, 120) };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(Folder);
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, true);
    }
}
