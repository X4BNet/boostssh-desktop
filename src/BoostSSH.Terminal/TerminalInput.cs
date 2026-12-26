using System.Text;
using XTerm.Input;

namespace BoostSSH.Terminal;

/// <summary>BoostSSH's Android TermKeyListener mappings with xterm modifier support.</summary>
public static class TerminalInput
{
    private static readonly string[] FunctionSuffixes =
        ["OP", "OQ", "OR", "OS", "[15~", "[17~", "[18~", "[19~", "[20~", "[21~", "[23~", "[24~"];

    public static string FunctionKey(int number, string terminalType)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, 12);
        if (number <= 5 && terminalType.StartsWith("linux", StringComparison.Ordinal))
            return "\e[[" + (char)('A' + number - 1);
        if (number is >= 5 and <= 10 && terminalType == "vt100")
            return "\eO" + "tuvlwx"[number - 5];
        return "\e" + FunctionSuffixes[number - 1];
    }

    public static string? Control(char symbol, string terminalType) => char.ToUpperInvariant(symbol) switch
    {
        >= 'A' and <= 'Z' => ((char)(symbol & 31)).ToString(),
        ' ' or '2' or '@' => "\0",
        '[' or '3' => "\e",
        '\\' or '4' => "\x1c",
        ']' or '5' => "\x1d",
        '^' or '6' => "\x1e",
        '_' or '7' => "\x1f",
        '?' or '8' => "\x7f",
        '9' => FunctionKey(11, terminalType),
        '0' => FunctionKey(12, terminalType),
        _ => null
    };

    public static string Cursor(char direction, bool applicationMode, bool shift, bool alt, bool ctrl)
    {
        int modifier = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);
        if (modifier != 1) return $"\e[1;{modifier}{direction}";
        return (applicationMode ? "\eO" : "\e[") + direction;
    }

    /// <summary>Strip control characters, including embedded bracketed-paste delimiters.</summary>
    public static string Paste(string text, bool bracketed)
    {
        var result = new StringBuilder(text.Length);
        foreach (char c in text.ReplaceLineEndings("\r"))
            if (!char.IsControl(c) || c is '\t' or '\r') result.Append(c);
        if (result.Length == 0) return "";
        return bracketed ? $"\e[200~{result}\e[201~" : result.ToString();
    }

    /// <summary>Return a PTY mouse report using the exact negotiated binary or text encoding.</summary>
    public static byte[] Mouse(TerminalSnapshot frame, int button, CellPosition cell,
                               bool released = false, bool motion = false,
                               int pixelX = 0, int pixelY = 0, int modifiers = 0)
    {
        var mode = (MouseTrackingMode)frame.MouseMode;
        if (mode == MouseTrackingMode.None ||
            (mode == MouseTrackingMode.X10 && (released || button >= 64)) ||
            (motion && mode != MouseTrackingMode.AnyEvent &&
             (mode != MouseTrackingMode.ButtonEvent || button == 3)))
            return [];

        int x = cell.Column + 1, y = cell.Row + 1;
        int flags = (motion ? 32 : 0) | (mode == MouseTrackingMode.X10 ? 0 : modifiers);
        var format = (MouseEncoding)frame.MouseEncoding;
        if (format is MouseEncoding.SGR or MouseEncoding.SGRPixels)
        {
            if (format == MouseEncoding.SGRPixels) (x, y) = (pixelX + 1, pixelY + 1);
            return Encoding.ASCII.GetBytes($"\e[<{button | flags};{x};{y}{(released ? 'm' : 'M')}");
        }

        int code = 32 + ((released ? 3 : button) | flags);
        if (format == MouseEncoding.URXVT) return Encoding.ASCII.GetBytes($"\e[{code};{x};{y}M");
        if (format == MouseEncoding.Utf8) return Encoding.UTF8.GetBytes($"\e[M{(char)code}{(char)(x + 32)}{(char)(y + 32)}");
        return [27, 91, 77, (byte)code, (byte)Math.Min(x + 32, 255), (byte)Math.Min(y + 32, 255)];
    }
}
