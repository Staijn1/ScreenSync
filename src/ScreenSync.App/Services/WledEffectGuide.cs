using System.IO;
using System.Text.Json.Nodes;
using Serilog;

namespace ScreenSync.App.Services;

internal sealed record WledPresetEffect(int Id, string Name, string? Metadata)
{
    internal string[] Fields => (Metadata ?? "").Split(';', 5);
    internal string Flags => Fields.ElementAtOrDefault(3) ?? "";
    internal bool RequiresMatrix => Flags.Contains('2') && !Flags.Contains('1');
}

internal sealed record WledEffectHint(string Name, string Audio, string Description, string Controls, string Layout, Uri Source);

internal static class WledEffectGuide
{
    internal static readonly Uri EffectsReference = new("https://kno.wled.ge/features/effects/");
    private static readonly Lazy<IReadOnlyDictionary<string, WledEffectHint>> Catalog = new(LoadCatalog);

    internal static int[] PresetEffectIds(JsonObject preset)
    {
        IEnumerable<JsonObject> segments = preset["seg"] switch
        {
            JsonObject segment => [segment],
            JsonArray array => array.OfType<JsonObject>(),
            _ => []
        };
        var ids = new HashSet<int>();
        foreach (var segment in segments)
        {
            if (segment["on"] is JsonValue on && on.TryGetValue<bool>(out bool enabled) && !enabled) continue;
            if (segment["stop"] is JsonValue stop && stop.TryGetValue<int>(out int end) && end == 0) continue;
            if (segment["fx"] is JsonValue effect && effect.TryGetValue<int>(out int id) && id >= 0)
                ids.Add(id);
        }
        return ids.ToArray();
    }

    internal static WledEffectHint Describe(WledPresetEffect effect)
    {
        var fields = effect.Fields;
        string flags = effect.Flags;
        string layout = effect.RequiresMatrix ? "Requires a 2D matrix." : "";
        if (Catalog.Value.TryGetValue(effect.Name, out var hint))
            return hint with { Layout = layout };

        string audio = (flags.Contains('v'), flags.Contains('f')) switch
        {
            (true, true) => "Volume and frequency bands.",
            (true, false) => "Overall volume.",
            (false, true) => "Frequency bands.",
            _ => effect.Metadata is not null ? "WLED does not mark this effect as audio-reactive." : "Audio input is not specified by the controller."
        };
        string controls = string.Join(", ", fields[0].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(control => control != "!"));
        return new(effect.Name, audio, "", controls, layout, EffectsReference);
    }

    internal static IReadOnlyDictionary<string, WledEffectHint> ParseCatalog(IEnumerable<string> lines)
    {
        var catalog = new Dictionary<string, WledEffectHint>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            if (!line.StartsWith('|')) continue;
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length != 7 || cells[1].Length == 0 || cells[3].Length == 0) continue;
            string link = cells[5];
            int start = link.IndexOf("](", StringComparison.Ordinal);
            if (start < 0 || !link.EndsWith(')') ||
                !Uri.TryCreate(link[(start + 2)..^1], UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                continue;
            catalog[cells[1]] = new(cells[1], cells[2], cells[3], cells[4], "", uri);
        }
        return catalog;
    }

    private static IReadOnlyDictionary<string, WledEffectHint> LoadCatalog()
    {
        try { return ParseCatalog(File.ReadLines(Path.Combine(AppContext.BaseDirectory, "wled-effect-research.md"))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.ForContext(typeof(WledEffectGuide)).Debug(ex, "WLED effect guide could not be read");
            return new Dictionary<string, WledEffectHint>();
        }
    }
}
