using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using System.Text;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private Task ShowLogs(PodContainer[] containers, PodContainer selected, bool partial = false)
    {
        var tool = new PodTool(this, $"Logs · {selected.Namespace}/{selected}");
        var output = new LogTerminal();
        tool.ThemeChanged += output.SetTheme;
        var colors = new CheckBox { Content = "ANSI colors", IsChecked = true };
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
        wrap.IsCheckedChanged += (_, _) => output.SetWrap(wrap.IsChecked == true);
        colors.IsCheckedChanged += (_, _) => output.SetColors(colors.IsChecked == true);
        var history = new LogHistory();
        LogHistory? paused = null;
        CancellationTokenSource? active = null;
        void Refresh()
        {
            output.Update(paused ?? history, search.Text ?? "");
            if (active != null && paused == null && history.Dropped != 0)
                tool.Report($"Showing recent lines · {history.Dropped:N0} older lines dropped");
        }
        search.TextChanged += (_, _) => Refresh();
        pause.IsCheckedChanged += (_, _) =>
        {
            if (pause.IsChecked == true)
            {
                // Keep filtering the paused lines even as live history evicts them.
                paused = new LogHistory();
                foreach (var (text, spans) in history.Lines) paused.Append(text, spans);
            }
            else
            {
                paused = null;
                Refresh();
            }
        };
        // Coalesce bursts without keeping idle tabs on a polling timer.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void ScheduleRefresh()
        {
            if (!timer.IsEnabled && pause.IsChecked != true && !tool.Stop.IsCancellationRequested) timer.Start();
        }
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (pause.IsChecked != true) Refresh();
        };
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
            Refresh();
            stop.IsEnabled = true;
            tool.Report((sources.Length == 1 ? "Reading logs" : $"Reading {sources.Length} streams") +
                (partial ? " · Partial results" : ""));
            using var session = TrackSession(tool, "Logs", sources.Length == 1
                ? $"{sources[0].Namespace}/{sources[0]}" : $"{selected.Namespace} · {sources.Length} containers", running.Cancel);
            async Task Read(PodContainer source)
            {
                var reader = new LogSource(history, sources.Length > 1 ? $"[{source}] " : "");
                var args = source.Logs((int)count, follow.IsChecked == true, previous.IsChecked == true, timestamps.IsChecked == true);
                await using var stream = client.Start("logs", args);
                bool failed = false;
                try
                {
                    await ContainerTransfer.AwaitOpen(stream, running.Token);
                    while (true)
                    {
                        var frame = await stream.Next(running.Token);
                        if (frame.Complete) break;
                        if (frame.Data == null) continue;
                        reader.Feed(frame.Data);
                        ScheduleRefresh();
                    }
                }
                catch (OperationCanceledException) when (running.IsCancellationRequested) { }
                catch (Exception) { failed = true; }
                finally
                {
                    // One source can finish with an incomplete line while the rest keep following.
                    reader.Feed([], true);
                    if (failed) history.Append($"[{source}] Log stream failed. Check access and whether the container still exists.");
                    ScheduleRefresh();
                }
            }
            try { await Task.WhenAll(sources.Select(Read)); }
            finally
            {
                active = null;
                timer.Stop();
                stop.IsEnabled = false;
                picker.IsEnabled = tail.IsEnabled = previous.IsEnabled = timestamps.IsEnabled = true;
                follow.IsEnabled = previous.IsChecked != true;
                if (paused == null) Refresh();
                tool.Report("Stopped" + (history.Dropped == 0 ? "" : $" · {history.Dropped:N0} older lines dropped"));
            }
        });
        start.Classes.Add("accent");
        Task Latest()
        {
            pause.IsChecked = false;
            Refresh();
            output.Scroll(0);
            return Task.CompletedTask;
        }
        async Task Export()
        {
            string visible = output.Export();
            using (var file = await PickWorkspaceFile(tool.OwnerWindow, "Export visible log lines", "container.log"))
            {
                if (file == null) return;
                await using var stream = await file.Write();
                if (stream.CanSeek) stream.SetLength(0);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(visible), tool.Stop);
            }
            tool.Report("Log saved");
        }
        var options = new ToggleButton { Content = "Log options", IsChecked = !tool.Hosted };
        var settings = new StackPanel
        {
            IsVisible = options.IsChecked == true,
            Children =
            {
                new TextBlock { Text = "Select up to 16 containers" +
                    (partial ? " · Partial results, narrow the workload for more" : "") },
                picker,
                PodTool.Row(new TextBlock { Text = "Tail" }, tail, previous, follow, timestamps),
                PodTool.Row(wrap, colors, tool.Button("Export visible lines…", Export))
            }
        };
        options.IsCheckedChanged += (_, _) => settings.IsVisible = options.IsChecked == true;
        tool.AddCommand("Jump to latest logs", "Kube.Logs.Latest", Latest);
        tool.AddCommand("Export visible lines…", "Kube.Logs.Export", Export);
        tool.DisplayTerminal(output.View, true,
            PodTool.Row(search, pause, tool.Button("Latest", Latest), options, start, stop),
            settings, output.Horizontal);
        start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        return Task.CompletedTask;
    }
}
