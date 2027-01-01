using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using System.Text;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    [Fact]
    public void LogColorsPersistOnlyOnTheirSourceAndControlPayloadsAreNeverSearchable()
    {
        var history = new LogHistory();
        var a = new LogSource(history, "a ");
        var b = new LogSource(history, "b ");
        var spans = new List<LogSpan>();
        // One byte at a time covers split UTF-8, CSI, OSC and ST boundaries.
        foreach (byte value in "hi\e[01;31mred\n\e]8;;https://example.invalid\e\\🦊\e]8;;\a\tbright\e[22m!\e[39m.\r\n"u8)
            a.Feed([value]);
        b.Feed("plain\e[2J \ePsecret\e\\end\0\n"u8);
        a.Feed("\e[92mgreen\e[0m \e[1mbold\e[m \e[38;5;1mplain\e[1234567890123456789m\eZ!\n"u8);
        var text = history.Text("", spans);
        Assert.Equal(string.Join(Environment.NewLine, "a hired", "a 🦊\tbright!.", "b plain end", "a green bold plain!"), text);
        Assert.Equal(new[] { "red", "🦊\tbright", "!", "green", "bold" },
            spans.Select(s => text.Substring(s.Start, s.Length)));
        Assert.Equal(new[] { 2, 2, 2, 3, 0 }, spans.Select(s => s.Color));
        Assert.Equal(new[] { true, true, false, false, true }, spans.Select(s => s.Bold));
        Assert.Empty(history.Text("example.invalid"));
        spans.Clear();
        var visible = history.Text("BRIGHT", spans);
        Assert.Equal("a 🦊\tbright!.", visible);
        Assert.Equal(2, spans.Count);
        Assert.Equal(2, spans[0].Start);
        Assert.True(spans[0].Bold);
        Assert.Equal("!", visible.Substring(spans[1].Start, spans[1].Length));
    }

    [Theory]
    [InlineData('x')]
    [InlineData('é')]
    public void LogLineAtChunkLimitDoesNotInventAnEmptyLine(char fill)
    {
        var history = new LogHistory();
        var source = new LogSource(history, "pod ");
        string line = new(fill, 32768);
        source.Feed(Encoding.UTF8.GetBytes(line));
        source.Feed("\e[0m\r"u8);
        source.Feed("\n\nnext\n"u8, true);
        Assert.Equal(["pod " + line, "pod ", "pod next"], history.Lines.Select(l => l.Text));
    }

    [Fact]
    public void ExtendedColorsDoNotHideFollowingStylesOrTreatComponentsAsCommands()
    {
        var history = new LogHistory();
        var source = new LogSource(history, "");
        foreach (byte b in "\e[31mred\e[38;5;1;1mbold\e[48;2;0;31;1;22;32mgreen\e[38;2;1;22;32;0mplain\n"u8)
            source.Feed([b]);
        var line = Assert.Single(history.Lines);
        Assert.Equal("redboldgreenplain", line.Text);
        Assert.Equal([new LogSpan(0, 3, 2, false), new LogSpan(3, 4, 0, true), new LogSpan(7, 5, 3, false)],
            line.Spans);
    }

    [Fact]
    public void ExcessiveColorsAreBoundedWithoutDiscardingTextOrBreakingLargeUtf8()
    {
        var history = new LogHistory();
        var source = new LogSource(history, "");
        var line = string.Concat(Enumerable.Repeat("\e[30mx\e[97mx", 110));
        for (int i = 0; i < 40; i++) source.Feed(Encoding.UTF8.GetBytes(line + "\n"));
        source.Feed(Encoding.UTF8.GetBytes("\e[" + new string('1', 200) + "m\e[0m" + new string('a', 32767) + "🙂"), true);
        var spans = new List<LogSpan>();
        var text = history.Text("", spans);
        Assert.Equal(4096, spans.Count);
        Assert.Equal(8800, text.Count(c => c == 'x'));
        Assert.EndsWith("a🙂", text);
        Assert.DoesNotContain("\ufffd", text);
        Assert.DoesNotContain('1', text);
    }

    [AvaloniaFact]
    public async Task HostedLogsUseTerminalColorsFilterAndExportPlainTextWithoutTerminalActions()
    {
        using var folder = new TestFolder();
        var file = Path.Combine(folder.Root, "color.log");
        using var tabs = new FakeTabs();
        using var host = new Host(new Files { Save = file }, terminalHost: tabs.Open);
        host.Launch("Logs…");
        var tab = Assert.Single(tabs.Opened);
        Assert.Empty(host.Window.OwnedWindows);
        Assert.Contains("demo/server / web", tab.Session.Title);
        var window = tab.Owner;
        var terminal = Assert.Single(Find<TerminalControl>(window));
        Assert.Same(tab.Session.View, terminal);
        Assert.True(terminal.IsReadOnly);
        Assert.Null(tab.Session.RunSnippet);
        var options = Find<ToggleButton>(window).Single(t => t.Content?.ToString() == "Log options");
        Assert.False(options.IsChecked);
        options.IsChecked = true;
        var colors = Find<CheckBox>(window).Single(t => t.Content?.ToString() == "ANSI colors");
        var request = Assert.Single(host.Sent("logs"));
        tab.Session.SetTheme(0);
        host.Send(request.Request, new("data", Data: "start \e[1;31mred\nnext\e[39m!\e[22m done\n"u8.ToArray()));
        TerminalRun[] Runs() => terminal.Snapshot!.Lines[0].Runs;
        await Until(() => Runs().Length > 0);
        var hot = Runs().First(r => r.Text == "red");
        Assert.Equal(TerminalStyle.Bold, hot.Style);
        Assert.Equal(0xb22222, hot.Foreground);
        tab.Session.SetTheme(2);
        Assert.Contains(Runs(), r => r.Foreground == 0xfa8072);
        Assert.Equal(TerminalCatalog.Scheme(2).Background, terminal.Snapshot!.Background);
        Edit(window, "Filter lines").Text = "NEXT";
        await Until(() => Runs().First().Text == "next");
        Assert.Equal(TerminalStyle.Bold, Runs()[0].Style);
        Assert.Equal(TerminalStyle.Bold, Runs()[1].Style);
        await tab.Session.Commands.Single(c => c.Id == "Kube.Logs.Export").Run();
        Assert.Equal("Log saved", tab.Status);
        Assert.Equal("next! done", File.ReadAllText(file));
        colors.IsChecked = false;
        Assert.Equal("next! done", terminal.Snapshot.VisibleText());
        Assert.All(Runs(), run => Assert.Equal(TerminalStyle.None, run.Style));
        colors.IsChecked = true;
        Assert.Equal(TerminalStyle.Bold, Runs()[0].Style);
        host.Send(request.Request, new("result"));
        await Until(() => tab.Status == "Stopped");
    }

    [AvaloniaFact]
    public async Task HostedLogsFlushFinishedSourcesAndCancelOnlyRemainingStreamsOnClose()
    {
        using var tabs = new FakeTabs();
        using var host = new Host(terminalHost: tabs.Open);
        host.Launch("Logs…");
        var tab = Assert.Single(tabs.Opened);
        var first = Assert.Single(host.Sent("logs"));
        host.Send(first.Request, new("result"));
        await Until(() => tab.Status == "Stopped");
        var options = Find<ToggleButton>(tab.Owner).Single(t => t.Content?.ToString() == "Log options");
        options.IsChecked = true;
        var picker = Assert.Single(Find<ListBox>(tab.Owner));
        picker.SelectedItems!.Add(picker.Items[1]);
        Click(tab.Owner, "Show logs");
        var requests = host.Sent("logs").Skip(1).ToArray();
        Assert.Equal(2, requests.Length);
        host.Send(requests[0].Request, new("data", Data: "unfinished"u8.ToArray()));
        host.Send(requests[0].Request, new("error", Error: "private detail"));
        var terminal = tab.Session.View;
        await Until(() => terminal.Snapshot!.VisibleText().Contains("Log stream failed"));
        var text = terminal.Snapshot!.VisibleText();
        Assert.Contains("unfinished", text);
        Assert.True(text.IndexOf("unfinished", StringComparison.Ordinal) < text.IndexOf("Log stream failed", StringComparison.Ordinal));
        Assert.DoesNotContain("private detail", terminal.Snapshot!.VisibleText());
        Assert.Equal("Reading 2 streams", tab.Status);
        terminal.SendUserInput("ignored"u8.ToArray());
        Assert.Empty(host.Sent("write"));
        tab.Close();
        await Until(() => host.Sent("cancel").Any());
        Assert.Equal(requests[1].Request, Assert.Single(host.Sent("cancel")).Request);
    }

    [AvaloniaFact]
    public async Task PausedLogsStayFrozenWhenFilteringAndWhenTheStreamEnds()
    {
        using var host = new Host();
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        var terminal = Assert.Single(Find<TerminalControl>(window));
        var pause = Find<CheckBox>(window).Single(t => t.Content?.ToString() == "Pause display");
        host.Send(request.Request, new("data", Data: "skip\nkeep one\n"u8.ToArray()));
        await Until(() => terminal.Snapshot!.VisibleText().Contains("keep one"));
        pause.IsChecked = true;
        host.Send(request.Request, new("data", Data: "keep two\n"u8.ToArray()));
        await Until(() => host.Sent("next").Count() > 2);
        Edit(window, "Filter lines").Text = "keep";
        await Until(() => !terminal.Snapshot!.VisibleText().Contains("skip"));
        Assert.DoesNotContain("keep two", terminal.Snapshot!.VisibleText());

        host.Send(request.Request, new("result"));
        await Until(() => HasText(window, "Stopped"));
        Assert.DoesNotContain("keep two", terminal.Snapshot.VisibleText());
        pause.IsChecked = false;
        await Until(() => terminal.Snapshot.VisibleText().Contains("keep two"));
    }

    [AvaloniaFact]
    public async Task LiveLogDisplayHonorsPauseAndReportsDroppedHistory()
    {
        using var host = new Host();
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        var pause = Find<CheckBox>(window).Single(t => t.Content?.ToString() == "Pause display");
        Edit(window, "Filter lines").Text = "last";
        await Task.Yield();
        Pump();
        pause.IsChecked = true;
        host.Send(request.Request, new("data", Data: Encoding.ASCII.GetBytes(new string('\n', 10001) + "last\n")));
        await Until(() => host.Sent("next").Count() > 1);
        await Task.Delay(320, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("last", Assert.Single(Find<TerminalControl>(window)).Snapshot!.VisibleText());
        pause.IsChecked = false;
        await Until(() => HasText(window, "older lines dropped"));
        host.Send(request.Request, new("result"));
        await Until(() => HasText(window, "Stopped"));
        Assert.True(HasText(window, "2 older lines dropped"));
    }

    private sealed class DelayedClose : MemoryStream
    {
        public override bool CanSeek => false;
        internal readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask DisposeAsync()
        {
            Closing.TrySetResult();
            await Release.Task;
            await base.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task LogExportWaitsForTheOutputStreamToCloseBeforeReportingSuccess()
    {
        using var output = new DelayedClose();
        using var host = new Host(new Files { Save = "out.log", OpenWriter = () => output });
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        host.Send(request.Request, new("data", Data: "ready\n"u8.ToArray()));
        host.Send(request.Request, new("result"));
        await Until(() => HasText(window, "Stopped"));
        Click(window, "Export visible lines…");
        try
        {
            await Until(() => output.Closing.Task.IsCompleted);
            Assert.False(HasText(window, "Log saved"));
        }
        finally { output.Release.TrySetResult(); }
        await Until(() => HasText(window, "Log saved"));
        Assert.False(output.CanWrite);
        Assert.Equal("ready", Encoding.UTF8.GetString(output.ToArray()));
    }

    [AvaloniaFact]
    public async Task SolidColorLinesHaveNoExtraRunAndFailedExportKeepsTheVisibleLog()
    {
        using var folder = new TestFolder();
        using var host = new Host(new Files { Save = Path.Combine(folder.Root, "missing", "file.log") });
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        host.Send(request.Request, new("data", Data: "\e[96mready\n"u8.ToArray()));
        host.Send(request.Request, new("result"));
        var view = Assert.Single(Find<TerminalControl>(window));
        await Until(() => view.Snapshot!.VisibleText() == "ready");
        Assert.Equal("ready", Assert.Single(view.Snapshot!.Lines[0].Runs).Text);
        Click(window, "Export visible lines…");
        await Until(() => HasText(window, "operation ended unexpectedly"));
        Assert.Equal("ready", Assert.Single(view.Snapshot!.Lines[0].Runs).Text);
        Assert.False(HasText(window, "Log saved"));
    }
}
