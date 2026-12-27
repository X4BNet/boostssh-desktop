using System.Text;
using System.Text.Json;
using Xunit;

namespace BoostSSH.Terminal.Tests;

public sealed class TerminalEngineTests
{
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(-1)]
    public void ChangingThemeRecolorsCachedRowsAndKeepsExplicitColorsAndText(int id)
    {
        using var terminal = new TerminalEngine(30, 2);
        terminal.Feed("plain \e[38;2;18;52;86mexplicit\e[0m"u8);
        var before = terminal.Snapshot();
        terminal.SetTheme(id);
        var after = terminal.Snapshot();
        var scheme = TerminalCatalog.Scheme(id);
        Assert.Equal(before.VisibleText(), after.VisibleText());
        Assert.Equal(scheme.Background, after.Background);
        Assert.Equal(scheme.Foreground, after.Lines[0].Runs[0].Foreground);
        Assert.Contains(after.Lines[0].Runs, r => r.Text == "explicit" && r.Foreground == 0x123456);
        Assert.NotSame(before.Lines[0], after.Lines[0]);
    }

    [Fact]
    public void LegacyTextDecodesEachByteWithoutBreakingAnsiSequences()
    {
        using var terminal = new TerminalEngine(20, 2);
        terminal.FeedLatin1([0x63, 0x61, 0x66, 0xe9, 27, 91, 51, 49, 109, 0xa3]);
        Assert.Equal("café£", terminal.Snapshot().VisibleText());
        var runs = terminal.Snapshot().Lines[0].Runs;
        Assert.NotEqual(runs[0].Foreground, runs.Single(r => r.Text == "£").Foreground);
    }

    [Fact]
    public void LargeLegacyOutputSurvivesPooledConversionAndSplitControlSequences()
    {
        using var terminal = new TerminalEngine(80, 4);
        terminal.FeedLatin1(Encoding.Latin1.GetBytes(new string('é', 1200) + "\e[3"));
        terminal.FeedLatin1([49, 109, 0xa3]);
        var frame = terminal.Snapshot();
        Assert.EndsWith("£", frame.VisibleText());
        Assert.DoesNotContain("\uFFFD", frame.VisibleText());
        Assert.Contains(frame.Lines.SelectMany(line => line.Runs), run => run.Text.Contains('£'));
    }

    [Fact]
    public void CopyRetainsSpacesAcrossSoftWrapEvenWhenTheFirstRowWasCached()
    {
        using var terminal = new TerminalEngine(4, 4);
        terminal.Feed("ls  "u8);
        Assert.Equal("ls", terminal.Snapshot().VisibleText());
        terminal.Feed("dir\r\nnext"u8);
        var frame = terminal.Snapshot();
        Assert.Equal("ls  dir\r\nnext", frame.Select(new(0, 0), new(3, 2)));
        Assert.Equal("ls  dir", frame.Select(new(2, 1), new(0, 0)));
    }

    [Fact]
    public void WorkDirectoryAndMultibyteTextSurviveEveryByteBoundary()
    {
        foreach (string end in new[] { "\a", "\e\\" })
        {
            byte[] data = Encoding.UTF8.GetBytes($"\e]7;file://host/café/a+b/../%E2%82%AC%20x{end}界🙂a\u0301!");
            for (int i = 0; i <= data.Length; i++)
            {
                using var terminal = new TerminalEngine(20, 3, 5);
                terminal.Feed(data.AsSpan(0, i));
                terminal.Feed(data.AsSpan(i));
                var frame = terminal.Snapshot();
                Assert.Equal("/café/a+b/../€ x", frame.WorkingDirectory);
                Assert.Equal("界🙂a\u0301!", frame.VisibleText());
                Assert.Equal(6, frame.CursorX);
                Assert.Equal("界", frame.Lines[0].Text(1, 1));
                Assert.Equal("🙂", frame.Lines[0].Text(2, 2));
            }
        }
    }

    [Fact]
    public void InvalidReportsNeverReplaceDirectoryAndRisClearsHints()
    {
        using var terminal = new TerminalEngine();
        terminal.Feed("\e]7;file:///safe\a\e]2;🔥 title\e\\\a"u8);
        foreach (string report in new[] { "ssh://other/x", "file:relative", "file://host", "file:///tmp?q",
            "file:///bad#f", "file://user@host/x", "file://host:22/x", "file:///bad%00", "file:///bad%0A",
            "file:///bad%FF", "file:///bad%", "file:///bad%XZ", "file:///" + new string('x', 600) })
        {
            terminal.Feed(Encoding.UTF8.GetBytes($"\e]7;{report}\a"));
            Assert.Equal("/safe", terminal.Snapshot().WorkingDirectory);
        }
        terminal.Feed("\e]7;file:///bad"u8);
        terminal.Feed([0xc3, 0x28, 7]);
        Assert.Equal("/safe", terminal.Snapshot().WorkingDirectory);
        terminal.Feed(Encoding.UTF8.GetBytes("\e]0;" + new string('a', 600) + "\a"));
        Assert.Equal("🔥 title", terminal.Snapshot().Title);
        Assert.Equal(1, terminal.Snapshot().BellCount);
        terminal.Feed("\ec"u8);
        Assert.Null(terminal.Snapshot().WorkingDirectory);
        Assert.Empty(terminal.Snapshot().Title);
    }

    [Fact]
    public void WordLookupStaysWithinTheViewport()
    {
        using var terminal = new TerminalEngine(6, 2);
        terminal.Feed("first!second"u8);
        var frame = terminal.Snapshot();
        Assert.Null(frame.WordAt(new(6, 0)));
        Assert.Null(frame.WordAt(new(-1, 1)));
        Assert.Null(frame.WebLinkAt(new(0, -1)));
        Assert.Null(frame.WebLinkAt(new(0, 2)));
    }

    [Theory]
    [InlineData("https://example.test/page_(one)")]
    [InlineData("(https://example.test/page_(one)).")]
    [InlineData("<https://example.test/page_(one)>")]
    public void LinkKeepsBalancedParenthesesAcrossSoftWraps(string line)
    {
        using var terminal = new TerminalEngine(10, 5);
        terminal.Feed(Encoding.UTF8.GetBytes(line));
        Assert.Equal("https://example.test/page_(one)", terminal.Snapshot().WebLinkAt(new(4, 1))!.AbsoluteUri);
    }

    [Fact]
    public void WordAndWebLinksRespectHardLinesAndWideGlyphs()
    {
        using var terminal = new TerminalEngine(7, 6);
        terminal.Feed("界🙂\u2003ab\r\nhttps://example.test/path!\r\nxxxxxxx"u8);
        var frame = terminal.Snapshot();
        var word = frame.WordAt(new(3, 0))!.Value;
        Assert.Equal("界🙂", frame.Select(word.Start, word.End));
        Assert.Null(frame.WebLinkAt(new(4, 0)));
        Assert.Null(frame.WebLinkAt(new(0, 5)));
        Assert.Equal("https://example.test/path!", frame.WebLinkAt(new(3, 2))!.AbsoluteUri);
        Assert.Equal("https://example.test/path!", frame.WebLinkAt(new(0, 1))!.AbsoluteUri);
        terminal.Resize(60, 4);
        terminal.Feed("\e[2J\e[Hfile:///tmp http://user@example.test"u8);
        Assert.Null(terminal.Snapshot().WebLinkAt(new(0, 0)));
        Assert.Null(terminal.Snapshot().WebLinkAt(new(18, 0)));
    }

    [Fact]
    public void RepeatedSnapshotsReuseRowsUntilWrittenRecycledOrRecolored()
    {
        using var terminal = new TerminalEngine(8, 2, 1, theme: new() { Background = "#123456" });
        terminal.Feed("hello\r\nok\e[44m  "u8);
        var first = terminal.Snapshot();
        Assert.Equal(0x123456, first.Background);
        Assert.Equal("  ", first.Lines[1].Runs[1].Text);
        terminal.Feed("!"u8);
        var second = terminal.Snapshot();
        Assert.Same(first.Lines[0], second.Lines[0]);
        Assert.NotSame(first.Lines[1], second.Lines[1]);
        terminal.Feed("\e[?5h"u8);
        Assert.NotSame(first.Lines[0], terminal.Snapshot().Lines[0]);
        terminal.Feed("\r\nnew\r\nlast"u8);
        Assert.Equal("new\nlast", terminal.Snapshot().VisibleText());
        Assert.Equal("hello\nok", first.VisibleText());
    }

    [Fact]
    public void ReportsDoNotRequireAnAttachedView()
    {
        using var terminal = new TerminalEngine();
        terminal.Feed("\e[5n\e[c"u8);
        var replies = new StringBuilder();
        terminal.ResponseRequested += bytes => replies.Append(Encoding.UTF8.GetString(bytes));
        terminal.Feed("\e[3;7H\e[5n\e[6n\e[c\eZ"u8);
        Assert.Equal("\e[0n\e[3;7R\e[?1;2c\e[?1;2c", replies.ToString());
        terminal.Feed("\e]52;c;?\a\e]52;c;YQ==\a\e[1;1;1;1;1;1*y"u8);
        Assert.DoesNotContain("52", replies.ToString());
        Assert.Empty(terminal.Snapshot().VisibleText());
    }

    [Fact]
    public void AlternateBufferKeepsPrimaryAndModeChangesAreCaptured()
    {
        using var terminal = new TerminalEngine();
        terminal.Feed("shell>\e[?1049h\e[Hvim\e[?25l\e[?1h\e=\e[?2004h\e[?1004h\e[?1000h\e[?1006h"u8);
        var frame = terminal.Snapshot();
        Assert.True(frame.AlternateScreen);
        Assert.True(frame.ApplicationCursorKeys);
        Assert.True(frame.ApplicationKeypad);
        Assert.True(frame.BracketedPaste);
        Assert.True(frame.ReportFocus);
        Assert.Equal(1000, frame.MouseMode);
        Assert.False(frame.CursorVisible);
        Assert.Equal("vim", frame.VisibleText());
        terminal.Resize(100, 12);
        terminal.Feed("\e[?1049l\e[?25h!"u8);
        Assert.Equal("shell>!", terminal.Snapshot().VisibleText());
        Assert.False(terminal.Snapshot().AlternateScreen);
        Assert.True(terminal.Snapshot().CursorVisible);
        Assert.Equal("vim", frame.VisibleText());
    }

    [Fact]
    public void ScrollingAcrossCapacityAndAFullSnapshotDoNotReplayAnything()
    {
        using var terminal = new TerminalEngine(8, 2, 3);
        for (int i = 0; i < 100; ++i) terminal.Feed(Encoding.UTF8.GetBytes($"{i}\r\n"));
        terminal.Feed("100"u8);
        var old = terminal.Snapshot(int.MaxValue);
        Assert.Equal(3, old.HistoryCount);
        Assert.Equal(3, old.ScrollOffset);
        Assert.False(old.CursorVisible);
        Assert.Equal("96\n97", old.VisibleText());
        Assert.Equal("99\n100", terminal.Snapshot(-1).VisibleText());
        var copy = JsonSerializer.Deserialize<TerminalSnapshot>(JsonSerializer.Serialize(old))!;
        Assert.Equal(old.VisibleText(), copy.VisibleText());
        Assert.Equal(old.Sequence, terminal.Snapshot().Sequence);
        terminal.Feed("\e[3J"u8);
        Assert.Equal(0, terminal.Snapshot().HistoryCount);
    }

    [Fact]
    public void SelectionKnowsSoftWrapAndDirection()
    {
        using var terminal = new TerminalEngine(4, 4);
        terminal.Feed("abcde\r\n123"u8);
        var frame = terminal.Snapshot();
        Assert.Equal("abcd\ne\n123", frame.VisibleText());
        Assert.Equal("cde\r\n12", frame.Select(new(1, 2), new(2, 0)));
        Assert.Equal("cde", frame.Select(new(2, 0), new(0, 1)));
        Assert.Equal("b", frame.Select(new(1, 0), new(1, 0)));
        terminal.Resize(8, 4);
        Assert.Contains("abcde", terminal.Snapshot().VisibleText());
    }

    [Fact]
    public void ColorRunsIncludeUnicodeAndConcealedTextNeverLeavesWorker()
    {
        using var terminal = new TerminalEngine();
        terminal.Feed("X界\e[1;2;3;4;9;38;2;18;52;86;48;2;1;2;3mTest\e[7mZ\e[0;8msecret\e[0m!"u8);
        var frame = terminal.Snapshot();
        var runs = frame.Lines[0].Runs;
        Assert.Equal("Test", runs[2].Text);
        Assert.Equal(3, runs[2].Column);
        Assert.Equal(0x123456, runs[2].Foreground);
        Assert.Equal(0x010203, runs[2].Background);
        Assert.Equal(TerminalStyle.Bold | TerminalStyle.Dim | TerminalStyle.Italic |
                     TerminalStyle.Strike | TerminalStyle.Underline, runs[2].Style);
        Assert.Equal(0x010203, runs[3].Foreground);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(frame));
        Assert.Equal("X界TestZ      !", frame.VisibleText());
        terminal.Feed("\e[?5h"u8);
        Assert.NotEqual(frame.Background, terminal.Snapshot().Background);
    }

    [Fact]
    public void CursorGapsArePreservedAndDimensionsBounded()
    {
        using var terminal = new TerminalEngine(0, -7);
        terminal.Resize(1000, 1000);
        terminal.Feed("\e[2;9Habc\e[800$|"u8);
        var frame = terminal.Snapshot();
        Assert.Equal(400, frame.Columns);
        Assert.Equal(200, frame.Rows);
        Assert.Equal("\n        abc", frame.VisibleText());
    }
}
