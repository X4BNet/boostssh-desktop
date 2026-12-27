using System.Reflection;
using System.Text;
using XTerm.Options;
using XTerm.Parser;
using Xunit;

namespace BoostSSH.Terminal.Tests;

public sealed class TerminalSequenceBoundsTests
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    private static string Attack(string kind) => kind switch
    {
        "escape" => "\e" + new string(' ', 8192),
        "private" => "\e[" + new string('?', 8192),
        "csi-intermediate" => "\e[1" + new string(' ', 8192),
        "parameters" => "\e[" + new string(';', 8192),
        "subparameters" => "\e[1" + new string(':', 8192),
        "dcs-parameters" => "\eP" + new string(';', 8192),
        "dcs-intermediate" => "\eP1" + new string(' ', 8192),
        "digits" => "\e[" + new string('9', 8192),
        _ => throw new ArgumentException(nameof(kind))
    };

    private static void Feed(TerminalEngine engine, string text, int chunk)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        for (int offset = 0; offset < bytes.Length; offset += chunk)
            engine.Feed(bytes.AsSpan(offset, Math.Min(chunk, bytes.Length - offset)));
    }

    // Check the real dependency's retained storage, rather than counters in the
    // guard. Reflection is deliberately confined to this regression test.
    private static void Bounded(TerminalEngine engine, bool reset = false)
    {
        var terminal = typeof(TerminalEngine).GetField("terminal", Fields)!.GetValue(engine)!;
        var parser = (EscapeSequenceParser)terminal.GetType().GetField("_parser", Fields)!.GetValue(terminal)!;
        var collected = (StringBuilder)typeof(EscapeSequenceParser).GetField("_collect", Fields)!.GetValue(parser)!;
        var parameters = (Params)typeof(EscapeSequenceParser).GetField("_params", Fields)!.GetValue(parser)!;
        var values = (List<int>)typeof(Params).GetField("_params", Fields)!.GetValue(parameters)!;
        var starts = (List<int>)typeof(Params).GetField("_subParamStart", Fields)!.GetValue(parameters)!;
        var subvalues = (List<int>)typeof(Params).GetField("_subParams", Fields)!.GetValue(parameters)!;
        Assert.InRange(collected.Length, 0, 16);
        Assert.InRange(collected.Capacity, 0, 16);
        Assert.InRange(values.Count, 0, 64);
        Assert.InRange(values.Capacity, 0, 64);
        Assert.InRange(starts.Count, 0, 64);
        Assert.InRange(starts.Capacity, 0, 64);
        Assert.InRange(subvalues.Count, 0, 256);
        Assert.InRange(subvalues.Capacity, 0, 256);
        if (!reset) return;
        Assert.Empty(values);
        Assert.Empty(starts);
        Assert.Empty(subvalues);
        Assert.Equal(0, collected.Length);
    }

    [Theory]
    [InlineData("escape")]
    [InlineData("private")]
    [InlineData("csi-intermediate")]
    [InlineData("parameters")]
    [InlineData("subparameters")]
    [InlineData("dcs-parameters")]
    [InlineData("dcs-intermediate")]
    [InlineData("digits")]
    public void RepeatedUnterminatedHeadersCannotGrowRetainedParserStorage(string kind)
    {
        foreach (int chunk in new[] { 1, 257 })
        {
            using var engine = new TerminalEngine();
            for (int repeat = 0; repeat < 3; repeat++)
            {
                Feed(engine, Attack(kind), chunk);
                Bounded(engine);
                engine.Feed("\ec"u8);
                Bounded(engine, reset: true);
            }
            engine.Feed("after"u8);
            Assert.Equal("after", engine.Snapshot().VisibleText());
        }
    }

    [Theory]
    [InlineData("\u009b")]
    [InlineData("\u0090")]
    public void Utf8C1IntroducersCannotBypassTheActualParserBounds(string introducer)
    {
        // The pinned parser executes these C1 controls without opening a header.
        // Pin its storage outcome too: an upstream change to that grammar must
        // not silently introduce another unguarded parameter accumulator.
        using var engine = new TerminalEngine();
        Feed(engine, introducer + new string(';', 8192), 1);
        Bounded(engine);
        engine.Feed("\ec"u8);
        Bounded(engine, reset: true);
    }

    [Theory]
    [InlineData("escape")]
    [InlineData("private")]
    [InlineData("csi-intermediate")]
    [InlineData("parameters")]
    [InlineData("subparameters")]
    [InlineData("dcs-parameters")]
    [InlineData("dcs-intermediate")]
    [InlineData("digits")]
    public void LegacyEncodingUsesTheSameBoundedParser(string kind)
    {
        foreach (int chunk in new[] { 1, 2048 })
        {
            using var engine = new TerminalEngine();
            byte[] bytes = Encoding.Latin1.GetBytes(Attack(kind));
            for (int offset = 0; offset < bytes.Length; offset += chunk)
                engine.FeedLatin1(bytes.AsSpan(offset, Math.Min(chunk, bytes.Length - offset)));
            Bounded(engine);
            engine.FeedLatin1("\ec"u8);
            Bounded(engine, reset: true);
            engine.FeedLatin1([0xe9]);
            Assert.Equal("é", engine.Snapshot().VisibleText());
        }
    }

    [Fact]
    public void ControlsAndDelDoNotRestartAnAccumulatingHeaderBudget()
    {
        using var engine = new TerminalEngine();
        Feed(engine, "\e[" + string.Concat(Enumerable.Repeat(";\0\u007f\u009b", 128)), 1);
        Bounded(engine);
        engine.Feed("mX"u8);
        Assert.Equal("X", engine.Snapshot().VisibleText());
        engine.Feed("\ec"u8);
        Feed(engine, "\e " + string.Concat(Enumerable.Repeat(" \0\a\u007f\u009c", 64)), 1);
        Bounded(engine);
        engine.Feed("BX"u8);
        Assert.Equal("X", engine.Snapshot().VisibleText());
        Assert.Equal(64, engine.Snapshot().BellCount);
    }

    [Fact]
    public void OversizedCommandsAreNotExecutedAsTruncatedPrefixes()
    {
        using var engine = new TerminalEngine();
        var replies = new StringBuilder();
        engine.ResponseRequested += data => replies.Append(Encoding.UTF8.GetString(data));
        engine.Feed("safe"u8);
        int foreground = engine.Snapshot().Lines[0].Runs[0].Foreground;
        Feed(engine, "\e[31" + new string(';', 8192) + "mX", 257);
        Assert.Equal("safeX", engine.Snapshot().VisibleText());
        Assert.All(engine.Snapshot().Lines[0].Runs, run => Assert.Equal(foreground, run.Foreground));
        Feed(engine, Attack("digits") + "DX", 257);
        Assert.Equal("safeXX", engine.Snapshot().VisibleText());
        Feed(engine, Attack("escape") + "ZX", 257);
        Assert.Equal("safeXXX", engine.Snapshot().VisibleText());
        Feed(engine, Attack("dcs-parameters") + "$qmPAYLOAD\e\\X", 257);
        Assert.Equal("safeXXXX", engine.Snapshot().VisibleText());
        Assert.Empty(replies.ToString());
        Bounded(engine);
    }

    [Theory]
    [InlineData("\u0018")]
    [InlineData("\u001a")]
    [InlineData("\e[0m")]
    public void AnOversizedHeaderCanBeAbandonedByTheNextControlSequence(string recovery)
    {
        foreach (string kind in new[] { "escape", "parameters", "subparameters", "dcs-intermediate" })
        {
            using var engine = new TerminalEngine();
            Feed(engine, Attack(kind), 257);
            Feed(engine, recovery + "OK\e[32m!", 1);
            Assert.Equal("OK!", engine.Snapshot().VisibleText());
            Bounded(engine);
        }
    }

    [Theory]
    [InlineData("\e\\")]
    [InlineData("\u009c")]
    public void OversizedDcsDiscardsItsPayloadUntilEitherStringTerminator(string end)
    {
        using var engine = new TerminalEngine();
        Feed(engine, Attack("dcs-parameters") + "qhidden\0\a" + end + "OK", 1);
        Assert.Equal("OK", engine.Snapshot().VisibleText());
        Assert.Equal(0, engine.Snapshot().BellCount);
        Bounded(engine);
    }

    [Fact]
    public void UnicodePrefixesSurviveEmptyAndRepeatedlyIncompleteReads()
    {
        // PTY reads can end more than once within the same rune. Empty reads here
        // model callers polling without adding data, not the transport's EOF.
        SameAsPinned(new byte[] { 0xf0 }, ReadOnlyMemory<byte>.Empty,
            new byte[] { 0x9f }, new byte[] { 0x99, 0x82 });
        SameAsPinned(new byte[] { 0xe2 }, new byte[] { 0x82 },
            ReadOnlyMemory<byte>.Empty, new byte[] { 0xac });
        // An invalid maximal subsequence can end at the held bytes while a new
        // incomplete prefix remains in this read. Replacement timing must match.
        SameAsPinned(new byte[] { 0xf0, 0x9f }, new byte[] { 0xf0 },
            new byte[] { 0x9f }, new byte[] { 0x99, 0x82 });
    }

    [Theory]
    [InlineData("escape", "B", 1)]
    [InlineData("parameters", "m", 1)]
    [InlineData("dcs-parameters", "qhidden\e\\", 0)]
    public void SplitUnicodeInDiscardedSequencesNeverLeaksOrPreventsRecovery(string kind, string end, int bells)
    {
        using var engine = new TerminalEngine();
        engine.Feed("safe"u8);
        Feed(engine, Attack(kind), 257);
        // A C0 control preceding a split rune still has the original semantics:
        // BEL executes in ESC/CSI, but remains ignored inside a DCS header/payload.
        engine.Feed(new byte[] { 7, 0xf0 });
        engine.Feed(ReadOnlySpan<byte>.Empty);
        engine.Feed(new byte[] { 0x9f });
        engine.Feed(new byte[] { 0x99, 0x82 });
        engine.Feed(new byte[] { 0xc3 });
        engine.Feed(new byte[] { 0xc3 });
        engine.Feed(new byte[] { 0xa9 });
        Assert.Equal("safe", engine.Snapshot().VisibleText());
        Feed(engine, end + "OK", 1);
        Assert.Equal("safeOK", engine.Snapshot().VisibleText());
        Assert.Equal(bells, engine.Snapshot().BellCount);
        Bounded(engine);
    }

    [Fact]
    public void APartialUnicodeCharacterCannotCarryAnOversizedHeaderPastItsBudget()
    {
        foreach (bool malformed in new[] { false, true })
        {
            using var engine = new TerminalEngine();
            engine.Feed("safe"u8);
            Feed(engine, "\e[" + new string('9', 1024), 257);
            if (malformed)
            {
                engine.Feed(new byte[] { 0xc3 });
                engine.Feed(new byte[] { 0xc3 });
                engine.Feed(new byte[] { 0xa9 });
            }
            else
            {
                engine.Feed(new byte[] { 0xe2 });
                engine.Feed(new byte[] { 0x82 });
                engine.Feed(new byte[] { 0xac });
            }
            // A truncated CUB would move left and overwrite "safe". The whole
            // oversized command must be abandoned before its final is seen.
            engine.Feed("DOK"u8);
            Assert.Equal("safeOK", engine.Snapshot().VisibleText());
            Bounded(engine);
        }
    }

    [Fact]
    public void UnfinishedAndMalformedDcsHeadersKeepControlsAndPayloadPrivate()
    {
        string[] scripts =
        [
            "\eP?1;2qhidden\e\\OK",
            "\eP:1qhidden\u009cOK",
            "\eP1?qhidden\u009cOK",
            "\eP$1qhidden\u009cOK",
            "\eP$?qhidden\u009cOK",
            "\eP$é$qhidden\u009cOK",
            "\ePé?1qhidden\u009cOK",
            "\eP1éqhidden\u009cOK",
            "\eP1;\0\a\u007f$qm\u009cOK",
            "\eP\0\a\u007f\u009cOK",
            "\eP1\u009cOK",
            "\eP$\u009cOK"
        ];
        foreach (string script in scripts)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(script);
            for (int split = 0; split <= bytes.Length; split++)
                SameAsPinned(bytes.AsMemory(0, split), bytes.AsMemory(split));
            using var engine = new TerminalEngine();
            Feed(engine, script, 1);
            Assert.Equal("OK", engine.Snapshot().VisibleText());
            Assert.Equal(0, engine.Snapshot().BellCount);
            Bounded(engine);
        }
    }

    [Fact]
    public void IgnoredHeaderCharactersAndSosTerminationMatchThePinnedParser()
    {
        string[] scripts =
        [
            "\eéOK",
            "\e(éBOK",
            "\e[é31mOK",
            "\e[ é mOK",
            "\e[$1mOK",
            "\e[ $:1?mOK",
            "\e[1?é5hOK",
            "\eXhidden\u001ahidden\u009cOK"
        ];
        foreach (string script in scripts)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(script);
            for (int split = 0; split <= bytes.Length; split++)
                SameAsPinned(bytes.AsMemory(0, split), bytes.AsMemory(split));
        }
    }

    [Fact]
    public void ControlCharactersCannotReplaceAnExistingTerminalTitle()
    {
        using var engine = new TerminalEngine();
        engine.Feed("\e]2;safe title\a"u8);
        // DEL is payload in the pinned OSC grammar, unlike the ignored C0/C1
        // controls. It must still be rejected before reaching window metadata.
        Feed(engine, "\e]2;untrusted\u007ftitle\aOK", 1);
        Assert.Equal("safe title", engine.Snapshot().Title);
        Assert.Equal("OK", engine.Snapshot().VisibleText());
        Assert.Equal(0, engine.Snapshot().BellCount);
        Bounded(engine);
    }

    private static void SameAsPinned(params ReadOnlyMemory<byte>[] chunks)
    {
        using var engine = new TerminalEngine(80, 24);
        using var raw = new XTerm.Terminal(new TerminalOptions
        {
            Cols = 80, Rows = 24, TermName = "linux",
            SixelEnabled = false, KittyGraphicsEnabled = false, ITerm2ImagesEnabled = false,
            KittyKeyboardEnabled = false, KittyNotificationsEnabled = false,
            ClipboardReadEnabled = false, ClipboardWriteEnabled = false,
            ChecksumReportsEnabled = false, KeyboardActionModeAllowed = false
        });
        var guardedReplies = new StringBuilder();
        var rawReplies = new StringBuilder();
        engine.ResponseRequested += data => guardedReplies.Append(Encoding.UTF8.GetString(data));
        raw.DataReceived += (_, reply) => rawReplies.Append(reply.Data);
        long bells = 0;
        raw.BellRang += (_, _) => bells++;
        foreach (var chunk in chunks)
        {
            engine.Feed(chunk.Span);
            raw.Write(chunk.Span);
            if (chunks.Length <= 4) Compare();
        }
        Compare();

        void Compare()
        {
            var frame = engine.Snapshot();
            string text = string.Join('\n', Enumerable.Range(0, raw.Rows).Select(row =>
                raw.Buffer.Lines[raw.Buffer.YBase + row]!.TranslateToString(trimRight: true))).TrimEnd('\n');
            Assert.Equal(text, frame.VisibleText());
            Assert.Equal(raw.Buffer.X, frame.CursorX);
            Assert.Equal(raw.Buffer.Y, frame.CursorY);
            Assert.Equal(raw.CursorVisible, frame.CursorVisible);
            Assert.Equal(raw.BracketedPasteMode, frame.BracketedPaste);
            Assert.Equal(raw.ApplicationCursorKeys, frame.ApplicationCursorKeys);
            Assert.Equal(raw.ApplicationKeypad, frame.ApplicationKeypad);
            Assert.Equal(bells, frame.BellCount);
            Assert.Equal(rawReplies.ToString(), guardedReplies.ToString());
            Bounded(engine);
        }
    }

    [Fact]
    public void NormalSequencesControlsUnicodeAndC1MatchThePinnedParserAtEveryByteSplit()
    {
        byte[][] scripts =
        [
            Encoding.UTF8.GetBytes("界🙂e\u0301\e(\nBtext\e[3;\t4Hé\e[38:2::18:52:86mX\e[0m\e[6n"),
            Encoding.UTF8.GetBytes("\e]2;title\u009cA\eP$qm\u009cB\e^ignored\u0018payload\u009cC\e_ignored\e\\D"),
            Encoding.UTF8.GetBytes("A\u009b31mB\u0090;1qC\u009cD\e[?25lX\e[?25h\e[?2004h"),
            Encoding.UTF8.GetBytes("\e[1:2;3mA\e[1?5hB\eP1:2ignored\e\\C\e[12\u0018X\e[31\u001aY"),
            new byte[] { 0x1b, (byte)'[', (byte)'3', 0xc3, (byte)'1', (byte)'m', (byte)'X',
                0xf0, 0x9f, 0x1b, (byte)'[', (byte)'0', (byte)'m', 0x9b, (byte)'Y' },
            new byte[] { 0xc3, 0xc3, 0xa9, (byte)'!', 0xf0, 0x9f, 0xc3, 0xc3, 0xa9 }
        ];
        foreach (var bytes in scripts)
            for (int split = 0; split <= bytes.Length; split++)
                SameAsPinned(bytes.AsMemory(0, split), bytes.AsMemory(split));
    }

    [Fact]
    public void StringPayloadsContainingHeaderCharactersKeepTheirExistingLimitsAndBehavior()
    {
        string body = new string(';', 2048);
        byte[] bytes = Encoding.UTF8.GetBytes($"\e]2;{body}\u009cA\ePq{body}\e\\B\e_{body}\u009cC\e^{body}\e\\D");
        for (int chunk = 1; chunk <= 257; chunk += 256)
            SameAsPinned(bytes.Chunk(chunk).Select(part => (ReadOnlyMemory<byte>)part).ToArray());
    }
}
