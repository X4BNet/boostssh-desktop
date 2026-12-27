using Avalonia.Controls;
using BoostSSH.Kubernetes;

namespace BoostSSH;

internal sealed partial class App
{
    private IEnumerable<Session> Terminals => live.Values.Concat(Windows.Values.SelectMany(w => w.ClusterSessions));

    private Guid? DefaultTabGroup()
    {
        var visible = Windows.Values.Where(x => x.IsVisible);
        var window = visible.FirstOrDefault(x => x.WindowState != WindowState.Minimized) ?? visible.FirstOrDefault();
        return window?.Group ?? (pendingGroups.Count > 0 ? pendingGroups.Values.First().Group : null);
    }

    // A launch from '+' targets a specific window once. Later tools follow
    // the current preference, including changes while the workspace is open.
    internal Func<KubeTerminal, IKubeTerminalHost> CreateKubeHost(Guid? targetGroup = null) => terminal =>
    {
        Guid? group = targetGroup is Guid id && Windows.ContainsKey(id) ? id : null;
        targetGroup = null;
        if (Options.Tabs) group ??= DefaultTabGroup();
        var address = new SessionAddress("Kubernetes", terminal.Context, terminal.ProfileId,
            TerminalOptions.Type, true, TerminalOptions.Theme);
        var session = new Session(this, Guid.NewGuid(), terminal.Title, address, terminal);
        terminal.SetTheme(TerminalOptions.Theme);
        var placement = terminal.Placement is { } saved
            ? new Placement(saved.Group, saved.Index, false, saved.X, saved.Y, saved.Width, saved.Height, saved.Active)
            : new Placement(group ?? Guid.NewGuid(), Active: true);
        var window = GetWindow(placement);
        try
        {
            window.Add(session, placement.Active, terminal.Placement?.Index);
            if (terminal.Placement == null) window.Resume(session);
            return new ClusterHost(session);
        }
        catch
        {
            window.Release(session);
            window.CloseIfEmpty();
            throw;
        }
    };

    // Resolve the owner on every call. A live session may move between
    // windows while a stream or a workspace operation is in flight.
    private sealed class ClusterHost(Session session) : IKubeTerminalHost
    {
        public Window Owner => session.Window;
        public void Activate() => session.Window.Resume(session);
        public void Report(string status) => session.Status(status);
        public void End()
        {
            session.Alive = false;
            session.View.IsReadOnly = true;
        }
        public void Close() => session.CloseCluster();
    }
}

internal sealed partial class Session
{
    internal void CloseCluster()
    {
        if (Closing) return;
        Closing = true;
        Alive = false;
        Window.Remove(this);
        app.Launcher?.UpdateTarget();
    }
}
