using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Text;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private static readonly IBrush[] LightLogColors = [
        Brushes.DimGray, Brushes.Firebrick, Brushes.DarkGreen, Brushes.DarkGoldenrod,
        Brushes.RoyalBlue, Brushes.DarkMagenta, Brushes.DarkCyan, Brushes.DarkSlateGray];
    private static readonly IBrush[] DarkLogColors = [
        Brushes.LightSlateGray, Brushes.Salmon, Brushes.LightGreen, Brushes.Gold,
        Brushes.LightSkyBlue, Brushes.Plum, Brushes.Turquoise, Brushes.WhiteSmoke];

    private static InlineCollection FormatLog(string text, List<LogSpan> spans, bool dark)
    {
        var result = new InlineCollection();
        int position = 0;
        foreach (var span in spans)
        {
            if (span.Start > position) result.Add(new Run(text[position..span.Start]));
            var run = new Run(text.Substring(span.Start, span.Length));
            if (span.Color > 0) run.Foreground = (dark ? DarkLogColors : LightLogColors)[span.Color - 1];
            if (span.Bold) run.FontWeight = FontWeight.Bold;
            result.Add(run);
            position = span.Start + span.Length;
        }
        if (position < text.Length) result.Add(new Run(text[position..]));
        return result;
    }

    private Task ShowLogs(PodContainer[] containers, PodContainer selected, bool partial = false)
    {
        var tool = new PodTool(this, $"Logs · {selected.Namespace}");
        var output = PodTool.Output();
        var styled = new SelectableTextBlock { FontFamily = output.FontFamily, FlowDirection = output.FlowDirection };
        var scroll = new ScrollViewer
        {
            Content = styled, IsVisible = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var colors = new CheckBox { Content = "ANSI colors", IsChecked = true };
        var spans = new List<LogSpan>();
        string visible = "";
        var picker = new ListBox
        {
            ItemsSource = containers,
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
            SelectedItem = selected,
            MaxHeight = 104
        };
        AutomationProperties.SetName(picker, "Containers to follow");
        var tail = new NumericUpDown { Width = 110, Maximum = 10_000, Minimum = 1, Value = 1000 };
        AutomationProperties.SetName(tail, "Lines per container");
        var previous = new CheckBox { Content = "Previous" };
        var follow = new CheckBox { Content = "Follow", IsChecked = true };
        previous.IsCheckedChanged += (_, _) => follow.IsEnabled = previous.IsChecked != true;
        var timestamps = new CheckBox { Content = "Timestamps", IsChecked = true };
        var search = new TextBox { PlaceholderText = "Filter lines", Width = 200 };
        var pause = new CheckBox { Content = "Pause display" };
        var wrap = new CheckBox { Content = "Wrap" };
        wrap.IsCheckedChanged += (_, _) =>
        {
            bool enabled = wrap.IsChecked == true;
            output.TextWrapping = styled.TextWrapping = enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
            scroll.HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        };
        var history = new LogHistory();
        CancellationTokenSource? active = null;
        int last = -1;
        void Latest()
        {
            if (scroll.IsVisible) Dispatcher.UIThread.Post(scroll.ScrollToEnd, DispatcherPriority.Loaded);
            else output.CaretIndex = visible.Length;
        }
        void Refresh()
        {
            if (last == history.Revision) return;
            last = history.Revision;
            spans.Clear();
            visible = history.Text(search.Text ?? "", colors.IsChecked == true ? spans : null);
            scroll.IsVisible = spans.Count > 0;
            output.IsVisible = !scroll.IsVisible;
            if (scroll.IsVisible) styled.Inlines = FormatLog(visible, spans, tool.ActualThemeVariant == ThemeVariant.Dark);
            else output.Text = visible;
            Latest();
            if (history.Dropped != 0) tool.Report($"Showing recent lines · {history.Dropped:N0} older lines dropped");
        }
        search.TextChanged += (_, _) => { last = -1; Refresh(); };
        colors.IsCheckedChanged += (_, _) => { last = -1; Refresh(); };
        tool.ActualThemeVariantChanged += (_, _) => { last = -1; Refresh(); };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => { if (pause.IsChecked != true) Refresh(); };
        tool.Closed += (_, _) => timer.Stop();
        var stop = tool.Button("Stop", () => { active?.Cancel(); return Task.CompletedTask; });
        stop.IsEnabled = false;
        var start = tool.Button("Show logs", async () =>
        {
            var sources = picker.SelectedItems!.OfType<PodContainer>().ToArray();
            if (sources.Length is 0 or > 16) throw new InvalidDataException("Choose between 1 and 16 containers.");
            if (tail.Value is not { } count || count != decimal.Truncate(count))
                throw new InvalidDataException("Enter a whole number of lines.");
            using var running = active = CancellationTokenSource.CreateLinkedTokenSource(tool.Stop);
            picker.IsEnabled = tail.IsEnabled = previous.IsEnabled = follow.IsEnabled = timestamps.IsEnabled = false;
            pause.IsChecked = false;
            history = new LogHistory();
            last = -1;
            stop.IsEnabled = true;
            tool.Report($"Reading {sources.Length} stream(s)");
            using var session = TrackSession(tool, "Logs", sources.Length == 1
                ? $"{sources[0].Namespace}/{sources[0]}" : $"{selected.Namespace} · {sources.Length} containers", running.Cancel);
            timer.Start();
            async Task Read(PodContainer source)
            {
                var reader = new LogSource(history, sources.Length > 1 ? $"[{source}] " : "");
                var args = source.Logs((int)count, follow.IsChecked == true, previous.IsChecked == true, timestamps.IsChecked == true);
                await using var stream = client.Start("logs", args);
                try
                {
                    await ContainerTransfer.AwaitOpen(stream, running.Token);
                    while (true)
                    {
                        var frame = await stream.Next(running.Token);
                        if (frame.Complete) break;
                        if (frame.Data != null) reader.Feed(frame.Data);
                    }
                }
                catch (OperationCanceledException) when (running.IsCancellationRequested) { }
                catch (Exception) { history.Append($"[{source}] Log stream failed. Check access and whether the container still exists."); }
                finally { reader.Feed([], true); }
            }
            try { await Task.WhenAll(sources.Select(Read)); }
            finally
            {
                active = null;
                timer.Stop();
                stop.IsEnabled = false;
                picker.IsEnabled = tail.IsEnabled = previous.IsEnabled = timestamps.IsEnabled = true;
                follow.IsEnabled = previous.IsChecked != true;
                Refresh();
                tool.Report("Stopped" + (history.Dropped == 0 ? "" : $" · {history.Dropped:N0} older lines dropped"));
            }
        });
        start.Classes.Add("accent");
        var latest = tool.Button("Latest", () =>
        {
            pause.IsChecked = false;
            Refresh();
            Latest();
            return Task.CompletedTask;
        });
        var export = tool.Button("Export visible lines…", async () =>
        {
            using (var file = await PickWorkspaceFile(tool, "Export visible log lines", "container.log"))
            {
                if (file == null) return;
                await using var stream = await file.Write();
                if (stream.CanSeek) stream.SetLength(0);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(visible), tool.Stop);
            }
            tool.Report("Log saved");
        });
        tool.Display(new Grid { Children = { output, scroll } }, new TextBlock
            {
                Text = "Select up to 16 containers" + (partial ? " · Partial results, narrow the workload for more" : "")
            }, picker,
            PodTool.Row(new TextBlock { Text = "Tail" }, tail, previous, follow, timestamps, start, stop),
            PodTool.Row(search, pause, wrap, colors, latest, export));
        start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        return Task.CompletedTask;
    }
}
