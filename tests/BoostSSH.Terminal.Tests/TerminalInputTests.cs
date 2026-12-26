using System.Text;
using Xunit;

namespace BoostSSH.Terminal.Tests;

public sealed class TerminalInputTests
{
    [Fact]
    public void AndroidTermTypeMappings()
    {
        string[] xterm = ["OP", "OQ", "OR", "OS", "[15~", "[17~", "[18~", "[19~", "[20~", "[21~", "[23~", "[24~"];
        string[] vt100 = ["OP", "OQ", "OR", "OS", "Ot", "Ou", "Ov", "Ol", "Ow", "Ox", "[23~", "[24~"];
        string[] linux = ["[[A", "[[B", "[[C", "[[D", "[[E", "[17~", "[18~", "[19~", "[20~", "[21~", "[23~", "[24~"];
        foreach (var (type, expected) in new[] { ("linux", linux), ("linux-16color", linux),
                     ("xterm", xterm), ("screen-256colors", xterm), ("vt100", vt100) })
        {
            for (int n = 1; n <= expected.Length; n++)
                Assert.Equal("\e" + expected[n - 1], TerminalInput.FunctionKey(n, type));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => TerminalInput.FunctionKey(0, "linux"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TerminalInput.FunctionKey(13, "linux"));
    }

    [Fact]
    public void AndroidControlKeys()
    {
        foreach (var (key, result) in new[] { ('a', "\x01"), ('Z', "\x1a"), (' ', "\0"), ('2', "\0"),
                     ('[', "\e"), ('3', "\e"), ('\\', "\x1c"), ('4', "\x1c"), (']', "\x1d"),
                     ('5', "\x1d"), ('^', "\x1e"), ('6', "\x1e"), ('_', "\x1f"), ('7', "\x1f"),
                     ('8', "\x7f"), ('9', "\e[23~"), ('0', "\e[24~") })
            Assert.Equal(result, TerminalInput.Control(key, "linux"));

        Assert.Null(TerminalInput.Control('!', "linux"));
        Assert.Equal("\eOB", TerminalInput.Cursor('B', true, false, false, false));
        Assert.Equal("\e[C", TerminalInput.Cursor('C', false, false, false, false));
        Assert.Equal("\e[1;8D", TerminalInput.Cursor('D', true, true, true, true));
    }

    [Fact]
    public void PasteSanitizesControlsAndNormalizesNewlines()
    {
        Assert.Equal("a\rb\rc\rd", TerminalInput.Paste("a\r\nb\nc\rd", false));
        Assert.Equal("\e[200~α\t[201~β\e[201~",
            TerminalInput.Paste("α\t\e[201~\u009bβ\a", true));
        Assert.Empty(TerminalInput.Paste("\0", true));
    }

    [Fact]
    public void BinaryAndTextMouseModesIncludeLargeCoordinatesAndRelease()
    {
        using var terminal = new TerminalEngine(300, 10, 0);
        byte[] Report(int button = 0, bool release = false, bool motion = false) =>
            TerminalInput.Mouse(terminal.Snapshot(), button, new(219, 2), release, motion, 101, 9, 16);
        Assert.Empty(Report());
        terminal.Feed("\e[?9h"u8);
        Assert.Equal(new byte[] { 27, 91, 77, 32, 252, 35 }, Report());
        Assert.Empty(Report(0, true));
        Assert.Empty(Report(64));
        terminal.Feed("\e[?1000h"u8);
        Assert.Empty(Report(0, false, true));
        Assert.Equal(new byte[] { 27, 91, 77, 51, 252, 35 }, Report(0, true));
        terminal.Feed("\e[?1005h"u8);
        Assert.Equal(Encoding.UTF8.GetBytes("\e[M0ü#"), Report());
        terminal.Feed("\e[?1015h"u8);
        Assert.Equal("\e[48;220;3M"u8.ToArray(), Report());
        terminal.Feed("\e[?1006h\e[?1002h"u8);
        Assert.Equal("\e[<16;220;3m"u8.ToArray(), Report(0, true));
        Assert.Empty(Report(3, false, true));
        Assert.Equal("\e[<48;220;3M"u8.ToArray(), Report(0, false, true));
        terminal.Feed("\e[?1016h\e[?1003h"u8);
        Assert.Equal("\e[<51;102;10M"u8.ToArray(), Report(3, false, true));
    }
}
