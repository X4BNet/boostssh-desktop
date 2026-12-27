using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using System.Text;
using System.Text.Json.Nodes;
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
    public async Task StyledLogsWrapFilterAndExportPlainTextWithoutTerminalActions()
    {
        using var folder = new TestFolder();
        var file = Path.Combine(folder.Root, "color.log");
        using var host = new Host(new Files { Save = file });
        var window = host.Open("Logs…");
        var request = Assert.Single(host.Sent("logs"));
        window.RequestedThemeVariant = ThemeVariant.Light;
        var plain = Find<TextBox>(window).Single(t => t.IsReadOnly);
        var colors = Find<CheckBox>(window).Single(t => t.Content?.ToString() == "ANSI colors");
        var wrap = Find<CheckBox>(window).Single(t => t.Content?.ToString() == "Wrap");
        host.Send(request.Request, new("data", Data: "start \e[1;31mred\nnext\e[39m!\e[22m done\n"u8.ToArray()));
        await Until(() => !plain.IsVisible && Find<SelectableTextBlock>(window).Any());
        var view = Find<SelectableTextBlock>(window).Single();
        Run[] Runs() => view.Inlines!.OfType<Run>().ToArray();
        var hot = Runs().First(r => r.Text == "red");
        Assert.Equal(FontWeight.Bold, hot.FontWeight);
        Assert.Equal(Brushes.Firebrick, hot.Foreground);
        window.RequestedThemeVariant = ThemeVariant.Dark;
        await Until(() => Runs().Any(r => r.Foreground == Brushes.Salmon));
        Edit(window, "Filter lines").Text = "NEXT";
        await Until(() => Runs().First().Text == "next");
        var runs = Runs();
        Assert.Equal(FontWeight.Bold, runs[0].FontWeight);
        Assert.Equal(FontWeight.Bold, runs[1].FontWeight);
        wrap.IsChecked = true;
        Assert.Equal(TextWrapping.Wrap, view.TextWrapping);
        wrap.IsChecked = false;
        Assert.Equal(TextWrapping.NoWrap, view.TextWrapping);
        Click(window, "Export visible lines…");
        await Until(() => HasText(window, "Log saved"));
        Assert.Equal("next! done", File.ReadAllText(file));
        colors.IsChecked = false;
        Assert.True(plain.IsVisible);
        Assert.Equal("next! done", plain.Text);
        colors.IsChecked = true;
        Assert.False(plain.IsVisible);
        host.Send(request.Request, new("result"));
        await Until(() => HasText(window, "Stopped"));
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
        Assert.DoesNotContain("last", Find<TextBox>(window).Single(t => t.IsReadOnly).Text ?? "");
        pause.IsChecked = false;
        await Until(() => HasText(window, "older lines dropped"));
        host.Send(request.Request, new("result"));
        await Until(() => HasText(window, "Stopped"));
        Assert.True(HasText(window, "2 older lines dropped"));
    }

    private sealed class DelayedClose : MemoryStream
    {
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
        await Until(() => Find<SelectableTextBlock>(window).Any());
        var view = Find<SelectableTextBlock>(window).Single();
        Assert.Equal("ready", Assert.Single(view.Inlines!.OfType<Run>()).Text);
        Click(window, "Export visible lines…");
        await Until(() => HasText(window, "operation ended unexpectedly"));
        Assert.Equal("ready", Assert.Single(view.Inlines!.OfType<Run>()).Text);
        Assert.False(HasText(window, "Log saved"));
    }
}
