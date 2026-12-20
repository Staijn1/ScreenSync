using System.Text.Json.Nodes;
using ScreenSync.Core;

namespace ScreenSync.App.Services;

internal sealed record WledEffectControl(string Key, string Label, bool IsSwitch, int Maximum);

internal sealed record WledEffectSegment(int Id, WledPresetEffect Effect, string Name, IReadOnlyDictionary<string, int> Values)
{
    public override string ToString() => $"{Name} · {Effect.Name}";
}

internal sealed record WledMusicState(int MainSegment, Rgb? PrimaryColor, WledEffectSegment[] Segments, bool Playlist);

internal sealed record WledEffectCatalog(string[] Names, string[] Metadata)
{
    internal WledPresetEffect Find(int id) => new(id, Names.ElementAtOrDefault(id) ?? $"Effect {id}", Metadata.ElementAtOrDefault(id));
}

internal static class WledEffectTuning
{
    private static readonly WledEffectControl[] Slots =
    [
        new("sx", "Effect speed", false, 255), new("ix", "Effect intensity", false, 255),
        new("c1", "Custom 1", false, 255), new("c2", "Custom 2", false, 255), new("c3", "Custom 3", false, 31),
        new("o1", "Option 1", true, 1), new("o2", "Option 2", true, 1), new("o3", "Option 3", true, 1)
    ];

    internal static WledEffectControl[] Controls(WledPresetEffect effect)
    {
        // Empty metadata is an explicit declaration for some effects, including Solid.
        if (effect.Metadata is null) return [];
        var labels = effect.Fields[0].Split(',', StringSplitOptions.TrimEntries);
        var controls = new List<WledEffectControl>();
        for (int i = 0; i < Math.Min(labels.Length, Slots.Length); i++)
        {
            if (labels[i].Length == 0) continue;
            var slot = Slots[i];
            controls.Add(labels[i] == "!" ? slot : slot with { Label = labels[i] });
        }
        return controls.ToArray();
    }

    internal static WledMusicState ReadState(JsonObject state, WledEffectCatalog catalog)
    {
        int main = state["mainseg"]?.GetValue<int>() ?? 0;
        var segments = (state["seg"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        var primary = segments.FirstOrDefault(segment => segment["id"]?.GetValue<int>() == main);
        var colors = primary?["col"] as JsonArray;
        Rgb? color = colors is { Count: > 0 } && colors[0] is JsonArray { Count: >= 3 } rgb
            ? new(rgb[0]!.GetValue<byte>(), rgb[1]!.GetValue<byte>(), rgb[2]!.GetValue<byte>())
            : null;
        var effects = new List<WledEffectSegment>();
        foreach (var segment in segments)
        {
            if (segment["stop"]?.GetValue<int>() == 0 || segment["on"]?.GetValue<bool>() == false ||
                segment["id"]?.GetValue<int>() is not int id || segment["fx"]?.GetValue<int>() is not int fx || fx < 0)
                continue;
            var effect = catalog.Find(fx);
            var values = new Dictionary<string, int>();
            foreach (var control in Controls(effect))
            {
                if (segment[control.Key] is not JsonValue value) continue;
                if (control.IsSwitch && value.TryGetValue<bool>(out bool enabled)) values[control.Key] = enabled ? 1 : 0;
                else if (value.TryGetValue<int>(out int number)) values[control.Key] = Math.Clamp(number, 0, control.Maximum);
            }
            string? name = segment["n"]?.GetValue<string>();
            effects.Add(new(id, effect, string.IsNullOrWhiteSpace(name) ? $"Segment {id + 1}" : name, values));
        }
        return new(main, color, effects.ToArray(), state["pl"]?.GetValue<int>() >= 0);
    }

    internal static JsonObject CreatePatch(int segment, IReadOnlyDictionary<string, int> values)
    {
        var patch = new JsonObject { ["id"] = segment };
        foreach (var (key, value) in values)
        {
            var control = Slots.FirstOrDefault(slot => slot.Key == key)
                ?? throw new ArgumentException($"Unsupported WLED effect setting '{key}'.", nameof(values));
            if (value < 0 || value > control.Maximum)
                throw new ArgumentOutOfRangeException(nameof(values), $"The value for {key} must be between 0 and {control.Maximum}.");
            patch[key] = control.IsSwitch ? JsonValue.Create(value != 0) : JsonValue.Create(value);
        }
        return patch;
    }
}
