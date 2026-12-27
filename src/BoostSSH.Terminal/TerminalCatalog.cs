using XTerm.Options;

namespace BoostSSH.Terminal;

public sealed record TerminalColorScheme(int Id, string Name, int Foreground, int Background)
{
    public ThemeOptions Theme() => new()
    {
        Foreground = $"#{Foreground:X6}", Background = $"#{Background:X6}", Cursor = $"#{Foreground:X6}",
        Blue = Background is 0xf6f2e8 or 0xfdf6e3 ? "#005FCC" : "#78A9FF",
        BrightBlue = Background is 0xf6f2e8 or 0xfdf6e3 ? "#174EA6" : "#A0C6FF"
    };
}

/// <summary>Theme IDs and terminal names match Android's TerminalCatalog.</summary>
public static class TerminalCatalog
{
    public static IReadOnlyList<TerminalColorScheme> Schemes { get; } = Array.AsReadOnly<TerminalColorScheme>([
        new(2, "BoostSSH", 0xf2f2f2, 0x101214),
        new(3, "Solarized Dark", 0x839496, 0x002b36),
        new(4, "Solarized Light", 0x657b83, 0xfdf6e3),
        new(0, "Black on White", 0x202020, 0xf6f2e8),
        new(1, "Green Screen", 0x33ff33, 0x050805),
        new(5, "Monokai", 0xf8f8f2, 0x272822)
    ]);
    public static IReadOnlyList<string> Types { get; } = Array.AsReadOnly<string>(["xterm-256color", "xterm", "screen", "vt100", "linux"]);
    public static TerminalColorScheme Scheme(int id) => Schemes.FirstOrDefault(s => s.Id == id) ?? Schemes[0];
    public static string Type(string? value) => Types.Contains(value) ? value! : Types[0];
}
