using Avalonia.Headless.XUnit;
using BoostSSH.Terminal;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public class LogTerminalTests
{
    [AvaloniaFact]
    public void WrappedSelectionAndLinksUseOnlyVisibleGraphemesAndNeverInterpretTerminalCommands()
    {
        var view = new LogTerminal();
        var history = new LogHistory();
        view.Resize(8, 6);
        view.SetWrap(true);
        new LogSource(history, "").Feed(
            "\e]8;;https://hidden.invalid\ahttps://visible.test/x\e]8;;\a\n\e]52;c;hidden\a\e[2J\e[6n界🦊é🇺🇸\n"u8);
        view.Update(history, "");
        var page = view.View.Snapshot!;
        Assert.True(view.View.IsReadOnly);
        Assert.False(page.CursorVisible);
        Assert.Equal(0, page.BellCount);
        Assert.False(page.Lines[0].IsWrapped);
        Assert.True(page.Lines[1].IsWrapped);
        Assert.True(page.Lines[2].IsWrapped);
        Assert.False(page.Lines[3].IsWrapped);
        Assert.Equal("https://visible.test/x", page.WebLinkAt(new(4, 1))!.AbsoluteUri);
        Assert.Equal("https://visible.test/x\r\n界🦊é🇺🇸", page.Select(new(0, 0), new(7, 3)));
        Assert.Equal("界", page.Select(new(1, 3), new(1, 3)));
        Assert.Equal("🦊", page.Select(new(3, 3), new(3, 3)));
        Assert.Equal("é", page.Select(new(4, 3), new(4, 3)));
        Assert.Equal("🇺🇸", page.Select(new(6, 3), new(6, 3)));
        Assert.DoesNotContain("hidden", view.Export());
        Assert.DoesNotContain('\e', view.Export());
    }

    [AvaloniaFact]
    public void HorizontalScrollingAndWrapRespectWideCharactersTabsColorsAndResize()
    {
        var view = new LogTerminal();
        var history = new LogHistory();
        new LogSource(history, "").Feed("abc\e[1m界d\e[0m\tend\n"u8);
        view.Resize(4, 4);
        view.Update(history, "");
        Assert.True(view.Horizontal.IsVisible);
        Assert.Equal(7, view.Horizontal.Maximum);
        Assert.Equal("abc", view.View.Snapshot!.VisibleText());
        view.Horizontal.Value = 3;
        Assert.Equal("界d", view.View.Snapshot.VisibleText());
        view.Horizontal.Value = 4;
        Assert.Equal(" d", view.View.Snapshot.VisibleText());
        view.Horizontal.Value = 7;
        Assert.Equal(" end", view.View.Snapshot.VisibleText());
        view.SetWrap(true);
        Assert.False(view.Horizontal.IsVisible);
        Assert.Equal("abc\n界d\nend", view.View.Snapshot.VisibleText());
        var glyph = view.View.Snapshot.Lines[1].Runs[0];
        Assert.Equal(TerminalStyle.Bold | TerminalStyle.Cluster, glyph.Style);
        view.Resize(12, 1);
        Assert.Equal("abc界d  end", view.View.Snapshot.VisibleText());
        view.SetWrap(false);
        Assert.Equal("abc界d\tend", view.Export());
    }

    [AvaloniaFact]
    public void AFullRowBeforeATabResumesAtTheNextTabStopAndPreservesEmojiPresentation()
    {
        var view = new LogTerminal();
        var history = new LogHistory();
        history.Append("12345678\tＡ❤️©");
        view.SetTheme(4);
        view.SetWrap(true);
        view.Resize(8, 3);
        view.Update(history, "");
        var page = view.View.Snapshot!;
        Assert.Equal("12345678\n\nＡ❤️©", page.VisibleText());
        Assert.Equal("        ", page.Lines[1].Text(trimRight: false));
        Assert.Equal([2, 2, 1], page.Lines[2].Runs.Select(run => run.Width));
        Assert.Equal(TerminalCatalog.Scheme(4).Foreground, page.Lines[2].Runs[1].Foreground);
    }

    [AvaloniaFact]
    public void NewFilterStartsAtTheLeftEdgeButAppendingPreservesHorizontalScroll()
    {
        var view = new LogTerminal();
        var history = new LogHistory();
        view.Resize(4, 1);
        history.Append("keep-123456");
        view.Update(history, "");
        view.Horizontal.Value = 5;
        history.Append("keep-abcdef");
        view.Update(history, "");
        Assert.Equal("abcd", view.View.Snapshot!.VisibleText());
        view.Update(history, "keep");
        Assert.Equal("keep", view.View.Snapshot.VisibleText());
        Assert.Equal(0, view.Horizontal.Value);
    }

    [AvaloniaFact]
    public void ReaderPositionSurvivesAppendsAndEvictionAndFilterUsesOnlyCurrentHistory()
    {
        var view = new LogTerminal();
        var history = new LogHistory(maxLines: 4);
        view.Resize(4, 2);
        new LogSource(history, "").Feed("a1\nb2\na3\nb4\n"u8);
        view.Update(history, "");
        Assert.Equal("a3\nb4", view.View.Snapshot!.VisibleText());
        view.Scroll(1);
        Assert.Equal("b2\na3", view.View.Snapshot.VisibleText());
        history.Append("a5");
        view.Update(history, "");
        Assert.Equal("b2\na3", view.View.Snapshot.VisibleText());
        Assert.Equal(2, view.View.Snapshot.ScrollOffset);
        history.Append("b6");
        view.Update(history, "");
        Assert.Equal("a3\nb4", view.View.Snapshot.VisibleText());
        view.Scroll(0);
        Assert.Equal("a5\nb6", view.View.Snapshot.VisibleText());
        view.Update(history, "B");
        Assert.Equal("b4\nb6", view.View.Snapshot.VisibleText());
        Assert.Equal(0, view.View.Snapshot.HistoryCount);
        Assert.Equal(string.Join(Environment.NewLine, "b4", "b6"), view.Export());
        view.Update(new LogHistory(), "B");
        Assert.Empty(view.View.Snapshot.VisibleText());
    }

    [AvaloniaFact]
    public void OffscreenWrapRendersOnlyTheRequestedRows()
    {
        var view = new LogTerminal();
        var history = new LogHistory();
        history.Append(new string('a', 32_768));
        history.Append("last");
        view.Resize(80, 2);
        view.SetWrap(true);
        view.Update(history, "");
        var page = view.View.Snapshot!;
        Assert.Equal(409, page.HistoryCount);
        Assert.Equal(new string('a', 48) + "\nlast", page.VisibleText());
        Assert.True(page.Lines[0].IsWrapped);
        view.Scroll(int.MaxValue);
        Assert.Equal(409, view.View.Snapshot!.ScrollOffset);
        Assert.All(view.View.Snapshot.Lines, line => Assert.Equal(80, Assert.Single(line.Runs).Width));
    }
}
