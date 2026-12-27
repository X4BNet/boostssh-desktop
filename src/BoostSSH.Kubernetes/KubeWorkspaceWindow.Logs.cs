using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Text;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private Task ShowLogs(PodContainer[] containers, PodContainer selected, bool partial = false)
    {
        var tool = new PodTool(this, $"Logs · {selected.Namespace}");
        var output = PodTool.Output();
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
        wrap.IsCheckedChanged += (_, _) => output.TextWrapping = wrap.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
        var history = new LogHistory();
        CancellationTokenSource? active = null;
        int last = -1;
        void Latest() => output.CaretIndex = output.Text?.Length ?? 0;
        void Refresh()
        {
            if (last == history.Revision) return;
            last = history.Revision;
            output.Text = history.Text(search.Text ?? "");
            Latest();
            if (history.Dropped != 0) tool.Report($"Showing recent lines · {history.Dropped:N0} older lines dropped");
        }
        search.TextChanged += (_, _) => { last = -1; Refresh(); };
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
            using var file = await tool.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export visible log lines", SuggestedFileName = "container.log", ShowOverwritePrompt = true
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(output.Text ?? ""), tool.Stop);
            tool.Report("Log saved");
        });
        tool.Display(output, new TextBlock
            {
                Text = "Select up to 16 containers" + (partial ? " · Partial results, narrow the workload for more" : "")
            }, picker,
            PodTool.Row(new TextBlock { Text = "Tail" }, tail, previous, follow, timestamps, start, stop),
            PodTool.Row(search, pause, wrap, latest, export));
        start.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        return Task.CompletedTask;
    }
}
