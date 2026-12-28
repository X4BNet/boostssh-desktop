using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Sync;

/// <summary>Portable connection preference; no snapshot is created until a terminal edit.</summary>
public sealed record ConnectionTerminalProfile(
    [property: JsonPropertyName("useGlobal")] bool UseGlobal,
    [property: JsonPropertyName("values")] Dictionary<string, string> Values)
{
    public static string Key(string id) => "terminal:connection_settings:" + Guid.Parse(id).ToString();
    public static ConnectionTerminalProfile Read(SyncState state, string? id)
    {
        if (id == null || state.GetPreference(Key(id)) is not { } encoded) return new(true, []);
        try
        {
            using var json = JsonDocument.Parse(encoded);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("useGlobal", out var scope)
                || scope.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new(true, []);
            var profile = JsonSerializer.Deserialize<ConnectionTerminalProfile>(encoded);
            return profile?.Values != null && profile.Values.All(p => p.Value != null) ? profile : new(true, []);
        }
        catch (JsonException) { return new(true, []); }
    }
    public void Save(SyncState state, string id) => state.SetPreference(Key(id), JsonSerializer.Serialize(this));

    public static Dictionary<string, string> GlobalValues(SyncState state)
    {
        // Include Android's input and shortcut preferences, even when desktop has no control for them.
        Dictionary<string, string> values = new()
        {
            ["font_size"] = "8", ["font"] = "", ["theme"] = "2", ["margin"] = "0",
            ["type"] = "xterm-256color", ["utf8"] = "true", ["backspace"] = "127",
            ["bell_mode"] = "0", ["autocomplete"] = "0", ["horizontal_swipe_mode"] = "0",
            ["keyboard_position"] = "1", ["keyboard_layout"] = ""
        };
        foreach (var field in state.Snapshot.Rows("ConfigField"))
            if (field.Get("name") is { } name && name.StartsWith("terminal:", StringComparison.Ordinal)
                && !name[9..].Contains(':') && state.GetPreference(name) is { } value)
                values[name[9..]] = value;
        return values;
    }
}
