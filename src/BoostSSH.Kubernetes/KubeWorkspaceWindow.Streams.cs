using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    internal sealed record LocalFile(string Name, string? Path, Func<Task<Stream>> Read, Func<Task<Stream>> Write,
        IDisposable? Handle = null) : IDisposable
    {
        public void Dispose() => Handle?.Dispose();
    }

    internal Func<Window, string, string?, Task<LocalFile?>> PickWorkspaceFile { get; init; } = PickLocalFile;

    internal static async Task<LocalFile?> PickLocalFile(Window owner, string title, string? suggestedName)
    {
        var storage = owner.StorageProvider;
        var file = suggestedName == null
            ? (await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false })).FirstOrDefault()
            : await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                { Title = title, SuggestedFileName = suggestedName, ShowOverwritePrompt = true });
        return file == null ? null : new(file.Name, file.TryGetLocalPath(), file.OpenReadAsync, file.OpenWriteAsync, file);
    }

    internal Control PodTools(JsonObject target, JsonObject resource)
    {
        var bar = new WrapPanel();
        string type = target.Str("resource");
        if (type == "pods")
        {
            var containers = PodContainer.From(resource).ToArray();
            if (containers.Length != 0)
            {
                var picker = new ComboBox { ItemsSource = containers, SelectedIndex = 0, MaxWidth = 300, Margin = new Thickness(4) };
                AutomationProperties.SetName(picker, "Container");
                PodContainer Selected() => picker.SelectedItem as PodContainer ?? throw new InvalidDataException("Select a container.");
                bar.Children.Add(picker);
                bar.Children.Add(Action("Logs…", () => ShowLogs(containers, Selected())));
                bar.Children.Add(Action("Terminal…", () => OpenTerminal(Selected(), false)));
                bar.Children.Add(Action("Attach…", async () =>
                {
                    var container = Selected();
                    if (await Confirm("Attach to the running process?", $"Input goes to the existing process in {container}."))
                        await OpenTerminal(container, true);
                }));
                bar.Children.Add(Action("Run command…", () => CommandWindow(Selected())));
                bar.Children.Add(Action("Files…", () => ContainerFiles(Selected())));
            }
        }
        if (type is "deployments" or "statefulsets" or "daemonsets" or "replicasets" or "jobs" or "cronjobs" or "replicationcontrollers")
            bar.Children.Add(Action("Workload logs…", async () =>
            {
                var pods = await client.Call("workloadPods", target.Copy(), lifetime.Token);
                var sources = pods.Items().SelectMany(PodContainer.From).ToArray();
                if (sources.Length == 0) throw new InvalidDataException("No pods with containers were found.");
                await ShowLogs(sources, sources[0], pods.Str("partial").Equals("true", StringComparison.OrdinalIgnoreCase));
            }));
        if (type is "pods" or "services")
            bar.Children.Add(Action("Port forward…", () => ForwardWindow(target.Copy(), resource)));
        foreach (var child in bar.Children.OfType<Button>()) child.Margin = new Thickness(0, 4, 6, 4);
        bar.IsVisible = bar.Children.Count != 0;
        return bar;
    }

    private Task CommandWindow(PodContainer container)
    {
        var tool = new PodTool(this, $"Run command · {container}");
        var executable = new TextBox { PlaceholderText = "Executable", MinWidth = 190 };
        var arguments = new TextBox { AcceptsReturn = true, PlaceholderText = "Arguments, one per line", Height = 85 };
        var text = PodTool.Output();
        var run = tool.Button("Run command", async () =>
        {
            var args = container.Execution(executable.Text ?? "", arguments.Text ?? "", false, false);
            text.Text = "";
            using var running = CancellationTokenSource.CreateLinkedTokenSource(tool.Stop);
            using var session = TrackSession(tool, "Run command", $"{container.Namespace}/{container}", running.Cancel);
            tool.Report("Running command…");
            await container.Check(client, running.Token);
            await TrackOperation(session, container, running.Token, async () =>
            {
                var result = await client.Call("command", args, running.Token);
                var state = result.Str("state") == "completed" && int.TryParse(result.Str("exitCode"), out int exit)
                    ? "Exit code " + exit : "Connection ended. Check the result before retrying.";
                tool.Report(state + " · " + result.Str("durationMillis") + " ms");
                text.Text = "Standard output\n" + result.Str("stdout") + "\n\nStandard error\n" +
                    result.Str("stderr") + (result?["truncated"]?.GetValue<bool>() == true ? "\n[Output truncated]" : "");
                return state;
            });
        });
        run.Classes.Add("accent");
        var tty = tool.Button("Run in terminal…", () => OpenTerminal(container, false, executable.Text ?? "", arguments.Text ?? ""));
        tool.Display(text, PodTool.Row(executable, run, tty), arguments);
        return Task.CompletedTask;
    }

    private async Task OpenTerminal(PodContainer container, bool attach, string command = "sh", string arguments = "",
        LiveClusterStream? resume = null)
    {
        var args = container.Execution(command, arguments, attach, true);
        var tool = new PodTool(this, $"{(attach ? "Attach" : "Terminal")} · {container.Namespace}/{container}")
            { Recoverable = true, Placement = resume?.Placement };
        var terminal = new TerminalControl { FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetName(terminal, "Container terminal");
        int initialColumns = 80, initialRows = 24;
        void RememberSize(int columns, int rows) => (initialColumns, initialRows) = (columns, rows);
        terminal.ResizeRequested += RememberSize;
        tool.AddCommand("Files", "Files", async () =>
        {
            var (current, _) = await CurrentPod();
            Reveal();
            await ContainerFiles(current);
        });
        tool.AddCommand("Ports…", "Ports", async () =>
        {
            var (current, pod) = await CurrentPod();
            Reveal();
            await ForwardWindow(current.Target(), pod);
        });
        tool.AddCommand("Logs…", "Kube.Logs", async () =>
        {
            var (current, _) = await CurrentPod();
            await ShowLogs([current], current);
        });
        async Task<(PodContainer, JsonObject)> CurrentPod()
        {
            var pod = await client.Call("get", container.Target(), tool.Stop);
            tool.Stop.ThrowIfCancellationRequested();
            // Restored exec streams have a pod UID but no recorded restart count.
            var current = pod == null ? null : PodContainer.From(pod).FirstOrDefault(c =>
                c.Uid == container.Uid && c.Name == container.Name && (container.Instance == "" || c == container));
            if (current == null) throw new InvalidDataException("The pod or container changed. Reopen the pod before continuing.");
            return (current, pod!.AsObject());
        }
        tool.DisplayTerminal(terminal, false);
        tool.Report("Opening terminal…");
        using var session = TrackSession(tool, attach ? "Attach" : "Terminal", $"{container.Namespace}/{container}", tool.Close);
        var stop = tool.Stop;
        try
        {
            if (resume == null) await container.Check(client, stop);
            await using var stream = resume != null ? client.Resume(resume.Id) : client.Start("exec", args);
            if (resume == null) await ContainerTransfer.AwaitOpen(stream, stop);
            tool.StreamOpened(stream);
            terminal.ResizeRequested -= RememberSize;
            await PumpTerminal(tool, terminal, stream, initialColumns, initialRows,
                attach ? "Attached · Close to detach" : "Connected · Close to disconnect");
        }
        catch (Exception error) { tool.Failure(error); }
        finally
        {
            terminal.ResizeRequested -= RememberSize;
            tool.EndTerminal();
        }
    }

    private static async Task PumpTerminal(PodTool tool, TerminalControl terminal, IWorkspaceTerminal stream,
        int initialColumns, int initialRows, string label)
    {
        var stop = tool.Stop;
        stop.ThrowIfCancellationRequested();
        var engine = new TerminalEngine(terminalType: terminal.TerminalType);
        engine.SetTheme(tool.Theme);
        var input = Channel.CreateBounded<(byte[]? Data, int Columns, int Rows)>(64);
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void Queue(byte[]? data, int columns = 0, int rows = 0)
        {
            if (!input.Writer.TryWrite((data, columns, rows))) end.Cancel();
        }
        void Keys(byte[] bytes) => Queue(bytes);
        void Refresh(int offset) => terminal.Snapshot = engine.Snapshot(offset);
        void ApplyTheme(int theme)
        {
            engine.SetTheme(theme);
            Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
        }
        void Resize(int columns, int rows)
        {
            columns = Math.Clamp(columns, 2, TerminalEngine.MaxColumns);
            rows = Math.Clamp(rows, 2, TerminalEngine.MaxRows);
            engine.Resize(columns, rows);
            Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
            Queue(null, columns, rows);
        }
        async Task Send()
        {
            try
            {
                await foreach (var item in input.Reader.ReadAllAsync(end.Token))
                {
                    if (item.Data != null) await stream.Write(item.Data, end.Token);
                    else await stream.Resize(item.Columns, item.Rows, end.Token);
                }
            }
            catch { await end.CancelAsync(); throw; }
        }
        var sender = Send();
        terminal.Input += Keys;
        terminal.ScrollRequested += Refresh;
        terminal.ResizeRequested += Resize;
        engine.ResponseRequested += Keys;
        tool.ThemeChanged += ApplyTheme;
        // Keep scrollback available after EOF until the user closes the tab.
        tool.Closed += (_, _) =>
        {
            terminal.ScrollRequested -= Refresh;
            tool.ThemeChanged -= ApplyTheme;
            engine.Dispose();
        };
        try
        {
            tool.Report(label);
            Resize(initialColumns, initialRows);
            terminal.Focus();
            while (true)
            {
                var frame = await stream.Next(end.Token);
                end.Token.ThrowIfCancellationRequested();
                if (frame.Complete) break;
                if (frame.Data == null) continue;
                engine.Feed(frame.Data);
                Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
            }
            tool.Report("Session ended");
        }
        finally
        {
            // Standalone windows have no tab host to switch the retained output to local navigation.
            terminal.IsReadOnly = true;
            terminal.Input -= Keys;
            terminal.ResizeRequested -= Resize;
            engine.ResponseRequested -= Keys;
            input.Writer.TryComplete();
            await end.CancelAsync();
            try { await sender; } catch (OperationCanceledException) { }
        }
    }

    private Task ForwardWindow(JsonObject target, JsonObject resource)
    {
        string name = target.Str("name"), ns = target.Str("namespace");
        bool service = target.Str("resource") == "services";
        string key = $"{ns}/{target.Str("resource")}/{name}";
        var tool = new PodTool(this, "TCP port forward · " + key) { Width = 560, Height = 290, MinWidth = 480, MinHeight = 250 };
        var forwards = Preferences["forwards"] as JsonObject ?? new();
        if (Preferences["forwards"] == null) Preferences["forwards"] = forwards;
        var preset = forwards[key];
        var ports = service ? (resource["spec"]?["ports"]).Items() :
            (resource["spec"]?["containers"]).Items().SelectMany(container => container["ports"].Items());
        int? port = ports.FirstOrDefault(p => p.Str("protocol") is "" or "TCP")?[service ? "port" : "containerPort"]?.GetValue<int>();
        var remote = new NumericUpDown { Minimum = 1, Maximum = 65535, Width = 122, Value = preset?["remote"]?.GetValue<int>() ?? port };
        var local = new NumericUpDown { Minimum = 0, Maximum = 65535, Width = 122, Value = preset?["local"]?.GetValue<int>() ?? 0 };
        AutomationProperties.SetName(remote, "Remote TCP port");
        AutomationProperties.SetName(local, "Local TCP port");
        var address = new TextBox { IsReadOnly = true, VerticalAlignment = VerticalAlignment.Top, PlaceholderText = "Listening address" };
        CancellationTokenSource? active = null;
        var stop = tool.Button("Stop", () => { active?.Cancel(); return Task.CompletedTask; });
        stop.IsEnabled = false;
        var start = tool.Button("Save and start", async () =>
        {
            if (remote.Value is not { } r || local.Value is not { } l || r != decimal.Truncate(r) || l != decimal.Truncate(l) ||
                r is < 1 or > 65535 || l is < 0 or > 65535)
                throw new InvalidDataException("Enter a remote TCP port and a local port. Use 0 to select a free local port.");
            var args = new JsonObject { ["namespace"] = ns, [service ? "service" : "pod"] = name,
                ["uid"] = target.Str("uid"), ["remotePort"] = (int)r, ["localPort"] = (int)l };
            using var session = active = CancellationTokenSource.CreateLinkedTokenSource(tool.Stop);
            stop.IsEnabled = true;
            remote.IsEnabled = local.IsEnabled = false;
            tool.Report("Opening forward…");
            try
            {
                await using var stream = client.Start("forward", args);
                var frame = await stream.Next(session.Token);
                if (frame.Event != "open" || frame.Port is < 1 or > 65535) throw new InvalidDataException("Unable to open forward.");
                address.Text = $"127.0.0.1:{frame.Port}";
                forwards[key] = new JsonObject { ["remote"] = (int)r, ["local"] = (int)l };
                await SavePreferences();
                tool.Report("Listening locally · Close this window to stop");
                using var activity = TrackSession(tool, "Port forward", $"{key} · {address.Text}", session.Cancel);
                while (!(await stream.Next(session.Token)).Complete) { }
                tool.Report("Forward ended");
            }
            catch (OperationCanceledException) { tool.Report("Forward stopped"); }
            finally
            {
                active = null;
                stop.IsEnabled = false;
                remote.IsEnabled = local.IsEnabled = true;
                address.Text = "";
            }
        });
        start.Classes.Add("accent");
        var forget = tool.Button("Forget saved ports", async () =>
        {
            forwards.Remove(key);
            await SavePreferences();
            tool.Report("Saved ports removed");
        });
        tool.Display(address, PodTool.Row(new TextBlock { Text = "Remote" }, remote, new TextBlock { Text = "Local" }, local),
            new TextBlock { Text = "Set the local port to 0 to use a free port." }, PodTool.Row(start, stop, forget));
        return Task.CompletedTask;
    }

    private sealed partial class PodTool
    {
        internal double Width { get; init; } = 920;
        internal double Height { get; init; } = 620;
        internal double MinWidth { get; init; } = 600;
        internal double MinHeight { get; init; } = 380;
        private readonly KubeWorkspaceWindow workspace;
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        internal CancellationToken Stop { get; }
        internal string SessionStatus => status.Text ?? "Active";

        internal PodTool(KubeWorkspaceWindow owner, string title)
        {
            workspace = owner;
            this.title = title;
            end = CancellationTokenSource.CreateLinkedTokenSource(owner.lifetime.Token);
            Stop = end.Token;
        }

        internal void Report(string message)
        {
            status.Text = message;
            host?.Report(message);
            workspace.SessionProgress?.Invoke();
        }
        internal void Failure(Exception error) => Report(error switch
        {
            OperationCanceledException => "Stopped",
            InvalidDataException invalid => invalid.Message,
            _ => "The operation ended unexpectedly. Check access, connectivity and the selected resource."
        });

        internal Button Button(string label, Func<Task> run)
        {
            var button = new Button { Content = label };
            button.Click += async (_, _) =>
            {
                if (!button.IsEnabled || Stop.IsCancellationRequested) return;
                button.IsEnabled = false;
                try { await run(); }
                catch (Exception error) { Failure(error); }
                finally { button.IsEnabled = true; }
            };
            return button;
        }

        internal static WrapPanel Row(params Control[] controls)
        {
            var row = new WrapPanel();
            foreach (var control in controls)
            {
                control.Margin = new Thickness(0, 0, 8, 4);
                control.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(control);
            }
            return row;
        }

        internal static TextBox Output() => new() { IsReadOnly = true, AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,DejaVu Sans Mono,monospace"), FlowDirection = FlowDirection.LeftToRight };

        internal void Display(Control body, params Control[] headers)
        {
            var panel = new DockPanel { Margin = new Thickness(12) };
            foreach (var header in headers)
            {
                DockPanel.SetDock(header, Dock.Top);
                header.Margin = new Thickness(0, 0, 0, 6);
                panel.Children.Add(header);
            }
            DockPanel.SetDock(status, Dock.Bottom);
            panel.Children.Add(status);
            panel.Children.Add(body);
            window = new Window
            {
                Title = title, Icon = workspace.Icon, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = Width, Height = Height, MinWidth = MinWidth, MinHeight = MinHeight, Content = panel
            };
            window.Closed += (_, _) => Finish();
            window.Show(workspace);
        }
    }
}
