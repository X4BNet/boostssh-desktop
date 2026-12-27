using Avalonia;
using Avalonia.Controls;
using BoostSSH.TerminalView;

namespace BoostSSH.Kubernetes;

// The workspace owns the transport. Moving a tab never disposes its stream.
internal interface IKubeTerminalHost
{
    Window Owner { get; }
    void Activate();
    void Report(string status);
    void End();
    void Close();
}

internal sealed record KubeTerminalAction(string Title, string Id, Func<Task> Run);

internal sealed record KubeTerminal(Guid ProfileId, string Title, string Context, string Server, string Route,
    TerminalControl View, Control Content, IReadOnlyList<KubeTerminalAction> Commands,
    Action Closed, Action<int> SetTheme, Action<string>? RunSnippet,
    KubePlacement? Placement, Action<KubePlacement>? Remember);

internal sealed partial class KubeWorkspaceWindow
{
    internal Func<KubeTerminal, IKubeTerminalHost>? TerminalHost { get; init; }
    private readonly HashSet<PodTool> hosted = [];
    private readonly string server, route;

    private void Reveal()
    {
        if (!IsVisible)
        {
            Show();
            if (!initializing && view.IsCancellationRequested) _ = Safe(() => Navigate(tab));
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private sealed partial class PodTool
    {
        private readonly List<KubeTerminalAction> commands = [];
        private IKubeTerminalHost? host;
        private Window? window;
        private WorkspaceStream? stream;
        private KubePlacement? pending;
        private bool saving;
        internal bool Recoverable { get; init; }
        internal KubePlacement? Placement { get; init; }
        private bool closed;
        private readonly string title;
        private readonly CancellationTokenSource end;
        internal Window OwnerWindow => host?.Owner ?? window ?? workspace;
        internal bool Hosted => workspace.TerminalHost != null;
        internal int Theme { get; private set; } = 2;
        internal event Action<int>? ThemeChanged;
        internal Action<string>? RunSnippet { get; set; }
        internal event EventHandler? Closed;

        internal void AddCommand(string title, string id, Func<Task> callback)
        {
            commands.Add(new(title, id, async () =>
            {
                if (Stop.IsCancellationRequested) return;
                try { await callback(); }
                catch (Exception ex) { Failure(ex); }
            }));
        }

        internal void DisplayTerminal(TerminalControl terminal, bool readOnly, params Control[] headers)
        {
            terminal.IsReadOnly = readOnly;
            if (workspace.TerminalHost is not { } open)
            {
                Display(terminal, headers);
                return;
            }
            Control content = terminal;
            if (headers.Length > 0)
            {
                var bar = new StackPanel { Margin = new Thickness(8, 6), Spacing = 4 };
                foreach (var header in headers) bar.Children.Add(header);
                var tools = new ScrollViewer { Content = bar, Classes = { "terminalTools" } };
                var split = new Grid { RowDefinitions = new("Auto,*") };
                split.SizeChanged += (_, e) => tools.MaxHeight = Math.Max(44, e.NewSize.Height * .55);
                Grid.SetRow(terminal, 1);
                split.Children.Add(tools);
                split.Children.Add(terminal);
                content = split;
            }
            AddCommand("Show Kubernetes workspace", "Kube.Workspace", () =>
            {
                workspace.Reveal();
                return Task.CompletedTask;
            });
            void SetTheme(int value)
            {
                Theme = value;
                ThemeChanged?.Invoke(value);
            }
            workspace.hosted.Add(this);
            try
            {
                host = open(new(workspace.profile.Id, title, workspace.profile.Context, workspace.server,
                    workspace.route, terminal, content, commands, Finish, SetTheme, RunSnippet,
                    Placement, Recoverable ? Remember : null));
            }
            catch { Finish(); throw; }
        }

        internal void Activate()
        {
            if (host != null) host.Activate();
            else if (window != null)
            {
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }
        }

        // Window creation precedes the API server's acknowledgement of exec.
        // Coalesce placement changes while opening or waiting for the broker.
        internal void StreamOpened(WorkspaceStream opened)
        {
            stream = opened;
            if (pending != null) Remember(pending);
        }

        private async void Remember(KubePlacement placement)
        {
            pending = placement;
            if (stream == null || saving || Stop.IsCancellationRequested) return;
            saving = true;
            try
            {
                while (stream != null && pending is { } latest && !Stop.IsCancellationRequested)
                {
                    pending = null;
                    await stream.Remember(latest, Stop);
                }
            }
            catch (Exception) { /* Placement is best effort if the stream or desktop has gone away. */ }
            finally { saving = false; }
        }

        internal void EndTerminal()
        {
            stream = null;
            host?.End();
        }
        internal void Close()
        {
            if (host != null) host.Close();
            else window?.Close();
        }

        private void Finish()
        {
            if (closed) return;
            closed = true;
            window = null;
            host = null;
            bool last = workspace.hosted.Remove(this) && workspace.hosted.Count == 0;
            end.Cancel();
            Closed?.Invoke(this, EventArgs.Empty);
            end.Dispose();
            if (last && !workspace.IsVisible && !workspace.lifetime.IsCancellationRequested) workspace.Close();
        }
    }
}
