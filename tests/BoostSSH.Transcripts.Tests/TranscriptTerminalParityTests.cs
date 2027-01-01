using System.Reflection;
using System.Text;
using BoostSSH.Terminal;
using XTerm.Parser;

namespace BoostSSH.Transcripts.Tests;

public sealed class TranscriptTerminalParityTests
{
    private const string Hidden = "SYNTHETIC-ALTERNATE-ONLY";
    private const string Visible = "SYNTHETIC-NORMAL-AFTER";

    public static IEnumerable<object[]> EquivalentModes()
    {
        (string Enter, string Exit)[] modes =
        [
            ("\e[?1049h", "\e[?1049l"),
            ("\e[?0001049h", "\e[?000047l"),
            ("\e[?10\0" + "49h", "\e[?104\x01" + "7l"),
            ("\e[?" + new string('0', 150) + "1049h", "\e[?" + new string('0', 150) + "1047l"),
            ("\e[?1049:7h", "\e[?47:9l"),
            ("\e[?25;;0001047;1049;47h", "\e[?1049;1047;47;25l"),
            ("\e[?10\u007f49h", "\e[?10\u008547l"),
            ("\e[?10🙂49h", "\e[?1049l")
        ];
        foreach (bool utf8 in new[] { true, false })
        foreach (int chunk in new[] { 1, 257 })
        foreach (var mode in modes)
        {
            if (!utf8 && mode.Enter.Contains("🙂")) continue;
            yield return [utf8, chunk, mode.Enter, mode.Exit];
        }
    }

    [Theory]
    [MemberData(nameof(EquivalentModes))]
    public void NumericModesAndEquivalentAliasExitsFollowActualTerminal(bool utf8, int chunk, string enter, string exit)
    {
        using var probe = new Probe(utf8, chunk);
        probe.Feed("before\r\n" + enter);
        probe.AssertAlternate(true);
        probe.Feed(Hidden + "\r\n" + exit);
        probe.AssertAlternate(false);
        probe.Feed(Visible + "\r\n");
        probe.Finish();
        Assert.DoesNotContain(Hidden, probe.Output);
        Assert.Contains(Visible, probe.Output);
        Assert.Contains(Visible, probe.Terminal.Snapshot().VisibleText());
        Assert.DoesNotContain(Hidden, probe.Terminal.Snapshot().VisibleText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlternateScreenContentIsOmittedByTheDurableWriterAndReopenedStore(bool utf8)
    {
        using var folder = new Folder();
        (string Name, string Enter, string Exit)[] modes =
        [
            ("canonical", "\e[?1049h", "\e[?1049l"),
            ("zero", "\e[?0001049h", "\e[?0001049l"),
            ("control", "\e[?10\0" + "49h", "\e[?1049l"),
            ("long", "\e[?" + new string('0', 150) + "1049h", "\e[?47l"),
            ("reset", "\e[?0001049h", "\ec")
        ];
        using (var settings = folder.Open()) settings.Configure(true, 30, false, "");
        foreach (var mode in modes)
        {
            using var terminal = new TerminalEngine(80, 10, 0);
            using var writer = TranscriptWriter.Open(folder.Root, mode.Name, "synthetic", utf8)!;
            void Feed(string text)
            {
                byte[] bytes = (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(text);
                foreach (byte b in bytes)
                {
                    writer.Append([b]);
                    if (utf8) terminal.Feed([b]); else terminal.FeedLatin1([b]);
                }
            }
            Feed("before\r\n" + mode.Enter);
            Assert.True(terminal.Snapshot().AlternateScreen);
            Feed(Hidden + "\r\n" + mode.Exit + Visible + "\r\n");
            Assert.False(terminal.Snapshot().AlternateScreen);
            writer.Finish(true);
            Assert.False(writer.Failed);
        }
        using var reopened = folder.Open();
        Assert.Equal(modes.Length, reopened.List().Count);
        foreach (var recording in reopened.List())
        {
            string output = string.Join("\n", reopened.Read(recording.Id).Select(e => e.Text));
            Assert.Equal("COMPLETE", recording.State);
            Assert.DoesNotContain(Hidden, output);
            Assert.Contains(Visible, output);
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 257)]
    public void MixedAliasesSavedModesAndResetsUseOneActualAlternateBuffer(bool utf8, int chunk)
    {
        using var probe = new Probe(utf8, chunk);
        probe.Feed("\e[?47r");
        probe.AssertAlternate(false);
        probe.Feed("\e[?47s\e[?1047h\e[?1049h\e[?1049s" + Hidden);
        probe.AssertAlternate(true);
        probe.Feed("\e[?47l"); // Any alias exits even after enabling both others.
        probe.AssertAlternate(false);
        probe.Feed("normal-one\r\n\e[?1049r");
        probe.AssertAlternate(true);
        probe.Feed("\e[!p" + Hidden); // DECSTR leaves the alternate screen active.
        probe.AssertAlternate(true);
        probe.Feed("\e[?47r"); // Its saved value was the normal buffer.
        probe.AssertAlternate(false);
        probe.Feed("normal-two\r\n\e[?1049r" + Hidden + "\ec");
        probe.AssertAlternate(false);
        probe.Feed("normal-three\r\n\e[?1049r"); // RIS preserves this saved alias in XTerm 3.0.7.
        probe.AssertAlternate(true);
        probe.Feed(Hidden + "\e[?1047l" + Visible + "\r\n");
        probe.AssertAlternate(false);
        probe.Finish();
        Assert.DoesNotContain(Hidden, probe.Output);
        foreach (var value in new[] { "normal-one", "normal-two", "normal-three", Visible })
            Assert.Contains(value, probe.Output);
    }

    public static IEnumerable<object[]> NonModes()
    {
        string[] headers =
        [
            "\e[1049h", "\e[>1049h", "\e[??1049h", "\e[?1049 h", "\e[?1049$h",
            "\e[1049?h", "\e[?1049;?47h", "\e[?104:9h", "\e[?999999999999999999h",
            "\e[?1049\x18h", "\e[?1049\x1ah", "\e[?1049\ec", "\u009b?1049h",
            "\e[?" + new string('0', 1100) + "1049h",
            "\e[?1049" + new string(';', 64) + "h",
            "\e[?1049" + new string(':', 257) + "h",
            "\e[" + new string('?', 17) + "1049h"
        ];
        foreach (bool utf8 in new[] { true, false })
        foreach (var header in headers) yield return [utf8, header];
    }

    [Theory]
    [MemberData(nameof(NonModes))]
    public void MalformedCancelledOrOversizedHeadersDoNotHideNormalOutput(bool utf8, string header)
    {
        using var probe = new Probe(utf8, 1);
        probe.Feed(header);
        probe.AssertAlternate(false);
        probe.Feed(Visible + "\r\n");
        probe.Finish();
        Assert.Contains(Visible, probe.Output);
        Assert.Contains(Visible, probe.Terminal.Snapshot().VisibleText());
        Assert.DoesNotContain(probe.Events, e => e.Kind == "TUI_START");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 257)]
    public void OversizedExitsCannotResumeLoggingAndRecoveryDoesNotLoseNormalText(bool utf8, int chunk)
    {
        using var probe = new Probe(utf8, chunk);
        for (int i = 0; i < 3; ++i)
        {
            probe.Feed("\e[?1049h");
            probe.AssertAlternate(true);
            foreach (var exit in new[]
            {
                "\e[?" + new string('0', 8192) + "1049l",
                "\e[?1049" + new string(';', 8192) + "l",
                "\e[?1049" + new string(':', 8192) + "l",
                "\e[?1049?" + new string('0', 8192) + "l"
            })
            {
                probe.Feed(exit + Hidden);
                probe.AssertAlternate(true);
                probe.AssertBoundedParser();
            }
            probe.Feed("\e[?1049l" + Visible + i + "\r\n");
            probe.AssertAlternate(false);
        }
        probe.Finish();
        Assert.DoesNotContain(Hidden, probe.Output);
        for (int i = 0; i < 3; ++i) Assert.Contains(Visible + i, probe.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StringTerminatorsAndCancellationFollowActualTerminal(bool utf8)
    {
        using var probe = new Probe(utf8, 1);
        probe.Feed("osc-before\e]0;string-private\aosc-after\r\n");
        foreach (string introducer in new[] { "Pq", "_", "^", "X" })
        {
            // BEL does not end DCS/APC/PM/SOS. C1 ST does, even split in UTF-8.
            probe.Feed("\e" + introducer + "string-private\astring-private\u009cplain\r\n");
        }
        foreach (string introducer in new[] { "Pq", "_", "]0;" })
            probe.Feed("\e" + introducer + "string-private\x18" + "cancelled\r\n");
        foreach (string introducer in new[] { "^", "X" })
            probe.Feed("\e" + introducer + "string-private\x18\x1astring-private\e\\plain\r\n");
        // ESC interrupts a string and can immediately start a real alternate-screen mode.
        probe.Feed("\ePqstring-private\e[?0001049h" + Hidden + "\e[?47l" + Visible + "\r\n");
        probe.AssertAlternate(false);
        probe.Finish();
        foreach (var value in new[] { "osc-beforeosc-after", "plain", "cancelled", Visible })
        {
            Assert.Contains(value, probe.Output);
            Assert.Contains(value, probe.Terminal.Snapshot().VisibleText());
        }
        Assert.DoesNotContain("string-private", probe.Output);
        Assert.DoesNotContain(Hidden, probe.Output);
    }

    [Theory]
    [InlineData("abc\e[2DZ", "aZc")]
    [InlineData("abc\e[0DZ", "abZ")]
    [InlineData("abc\e[99DZ", "Zbc")]
    [InlineData("abc\r\e[CX", "aXc")]
    [InlineData("abc\r\e[5CX", "abc  X")]
    [InlineData("abc\e[2GX", "aXc")]
    [InlineData("abc\e[GZ", "Zbc")]
    [InlineData("abc\e[2`X", "aXc")]
    [InlineData("abc\r\e[2aX", "abX")]
    [InlineData("abcde\r\e[2X", "  cde")]
    [InlineData("abcde\r\e[X", " bcde")]
    [InlineData("abcde\r\e[2P", "cde")]
    [InlineData("abcde\r\e[P!", "!cde")]
    [InlineData("abcde\r\e[2@!", "! abcde")]
    public void InlineEditsMatchTheLiveTerminal(string input, string expected)
    {
        using var probe = new Probe(true, 1);
        probe.Feed(input);
        probe.Finish();
        Assert.Equal(expected, probe.Terminal.Snapshot().Lines[0].Text());
        Assert.Equal(expected, probe.Output);
    }

    private sealed class Probe(bool utf8, int chunk) : IDisposable
    {
        internal readonly TerminalEngine Terminal = new(80, 20, 0);
        internal readonly List<TranscriptEvent> Events = [];
        private TranscriptText? text;
        private TranscriptText Text => text ??= new(Events.Add, utf8);
        internal string Output => string.Join("\n", Events.Where(e => e.Kind == "OUTPUT").Select(e => e.Text));
        internal void Feed(string value)
        {
            byte[] bytes = (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(value);
            for (int offset = 0; offset < bytes.Length; offset += chunk)
            {
                var part = bytes.AsSpan(offset, Math.Min(chunk, bytes.Length - offset));
                if (utf8) Terminal.Feed(part); else Terminal.FeedLatin1(part);
                Text.Accept(part, 1000);
            }
        }
        internal void AssertAlternate(bool expected)
        {
            Assert.Equal(expected, Terminal.Snapshot().AlternateScreen);
            Assert.Equal(expected, Events.LastOrDefault(e => e.Kind is "TUI_START" or "TUI_END")?.Kind == "TUI_START");
        }
        internal void AssertBoundedParser()
        {
            var parser = (EscapeSequenceParser)typeof(TranscriptText).GetField("parser", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Text)!;
            var collect = (StringBuilder)typeof(EscapeSequenceParser).GetField("_collect", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parser)!;
            var parameters = (Params)typeof(EscapeSequenceParser).GetField("_params", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parser)!;
            Assert.InRange(collect.Capacity, 0, 32);
            foreach (string name in new[] { "_params", "_subParamStart" })
                Assert.InRange(((List<int>)typeof(Params).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parameters)!).Capacity, 0, 64);
            Assert.InRange(((List<int>)typeof(Params).GetField("_subParams", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(parameters)!).Capacity, 0, 256);
        }
        internal void Finish() => Text.Accept([], 2000, true);
        public void Dispose() => Terminal.Dispose();
    }
}
