using System.Globalization;
using Avalonia.Media;
using BoostSSH.Sync;
using BoostSSH.Terminal;

namespace BoostSSH;

internal sealed record TerminalFont(string Name, string Value, string Family)
{
    public FontFamily Typeface => Value.Length == 0 ? Ui.Monospace : new("avares://BoostSSH/Fonts/Terminal#" + Family);
}

internal sealed record TerminalPreferences(int Theme = 2, string Font = "", int Margin = 0,
    string Type = "xterm-256color", bool Utf8 = true, int Backspace = 127, int Bell = 0, double Size = 15)
{
    internal static IReadOnlyList<TerminalFont> Fonts { get; } = Array.AsReadOnly<TerminalFont>([
        new("System Monospace", "", ""),
        new("Caskaydia Cove", "Caskaydia.Cove.Regular.Nerd.Font.Complete.Mono.otf", "CaskaydiaCove Nerd Font Mono"),
        new("Inconsolata", "Inconsolata.Nerd.Font.Complete.Mono.otf", "Inconsolata Nerd Font Mono"),
        new("Fira Code", "Fira.Code.Regular.Nerd.Font.Complete.ttf", "FiraCode Nerd Font"),
        new("Droid Sans Mono", "Droid.Sans.Mono.Nerd.Font.Complete.otf", "DroidSansMono Nerd Font"),
        new("OpenDyslexic", "OpenDyslexic.Regular.Nerd.Font.Complete.Mono.otf", "OpenDyslexic Nerd Font Mono"),
        new("JetBrains Mono", "JetBrains.Mono.Regular.Nerd.Font.Complete.Mono.ttf", "JetBrainsMono Nerd Font Mono"),
        new("Roboto Mono", "Roboto.Mono.Nerd.Font.Complete.Mono.ttf", "RobotoMono Nerd Font Mono"),
        new("Sauce Code Pro", "Sauce.Code.Pro.Nerd.Font.Complete.ttf", "SauceCodePro Nerd Font")
    ]);
    internal TerminalFont SelectedFont => Fonts.FirstOrDefault(f => f.Value == Font) ?? Fonts[0];
    internal static TerminalPreferences Read(SyncState state, double size, string? connection = null)
    {
        var profile = ConnectionTerminalProfile.Read(state, connection);
        string? Get(string key) => !profile.UseGlobal && profile.Values.Count > 0
            ? profile.Values.GetValueOrDefault(key[9..]) : state.GetPreference(key);
        if (double.TryParse(Get("terminal:desktop_font_size"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var storedSize)) size = storedSize;
        int Number(string name, int fallback) => int.TryParse(Get("terminal:" + name),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
        string font = Get("terminal:font") ?? "";
        return new(TerminalCatalog.Scheme(Number("theme", 2)).Id,
            Fonts.Any(f => f.Value == font) ? font : "", Math.Clamp(Number("margin", 0), 0, 100),
            TerminalCatalog.Type(Get("terminal:type")),
            Get("terminal:utf8") is not ("false" or "0"),
            Number("backspace", 127) == 8 ? 8 : 127, Math.Clamp(Number("bell_mode", 0), 0, 2),
            double.IsFinite(size) ? Math.Clamp(size, 8, 42) : 15);
    }
    internal Dictionary<string, string> Values() => new()
    {
        ["terminal:theme"] = Theme.ToString(CultureInfo.InvariantCulture), ["terminal:font"] = Font,
        ["terminal:margin"] = Margin.ToString(CultureInfo.InvariantCulture), ["terminal:type"] = Type,
        ["terminal:utf8"] = Utf8 ? "true" : "false", ["terminal:backspace"] = Backspace.ToString(CultureInfo.InvariantCulture),
        ["terminal:bell_mode"] = Bell.ToString(CultureInfo.InvariantCulture),
        ["terminal:desktop_font_size"] = Size.ToString(CultureInfo.InvariantCulture)
    };
    internal void ApplyChanges(SyncState current, TerminalPreferences original, string? connection = null)
    {
        var before = original.Values();
        var now = Read(current, original.Size, connection).Values();
        var edits = Values().Where(entry => before[entry.Key] != entry.Value).ToArray();
        foreach (var (key, value) in edits)
        {
            if (now[key] != before[key] && now[key] != value)
                throw new InvalidOperationException("Terminal settings changed on another device. Reopen settings to review the latest values.");
        }
        if (edits.Length == 0) return;
        var profile = ConnectionTerminalProfile.Read(current, connection);
        if (connection != null && !profile.UseGlobal)
        {
            if (!current.Connections.Any(c => c.Id == connection))
                throw new InvalidOperationException("This connection was removed. Reopen terminal settings.");
            var values = profile.Values.Count == 0 ? ConnectionTerminalProfile.GlobalValues(current) : new(profile.Values);
            values.TryAdd("desktop_font_size", original.Size.ToString(CultureInfo.InvariantCulture));
            foreach (var (key, value) in edits) values[key[9..]] = value;
            new ConnectionTerminalProfile(false, values).Save(current, connection);
        }
        else foreach (var (key, value) in edits) current.SetPreference(key, value);
    }
}
