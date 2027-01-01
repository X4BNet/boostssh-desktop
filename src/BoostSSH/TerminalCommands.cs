using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BoostSSH.Terminal;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class SessionWindow
{
    private readonly ScrollViewer tabScroller = new();
    private readonly TextBlock destination = StatusLabel("Destination");
    private readonly TextBlock state = StatusLabel("SessionStatus");
    private static readonly IBrush CanvasColor = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#101214"));

    private static TextBlock StatusLabel(string id) => new TextBlock
    {
        TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13,
        Foreground = new SolidColorBrush(Color.Parse("#d8e3e9")), VerticalAlignment = VerticalAlignment.Center
    }.Id(id);

    // Tab controls expose a named Invoke action without a second automation
    // subtree for the decorative icon, label and caret.
    private sealed class TerminalButton : Button
    {
        public TerminalButton(string caption, string id, Action action)
        {
            Content = caption;
            HorizontalContentAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetAutomationId(this, id);
            AutomationProperties.SetName(this, caption);
            Click += (_, _) => action();
        }

        protected override Type StyleKeyOverride => typeof(Button);
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        private sealed class Peer(Button owner) : ButtonAutomationPeer(owner)
        {
            protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
        }
    }

    private Control BuildTerminal()
    {
        var root = new DockPanel();
        BuildTabBar();
        DockPanel.SetDock(tabBar, Dock.Top);
        root.Children.Add(tabBar);
        destination.FlowDirection = FlowDirection.LeftToRight;
        void FitFooter() => state.MaxWidth = Math.Max(175, Bounds.Width * .6);
        FitFooter();
        SizeChanged += (_, _) => FitFooter();

        var footer = new Border
        {
            Background = CanvasColor,
            BorderBrush = new SolidColorBrush(Color.Parse("#35434a")),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 5), Child = Across(destination, state)
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new Grid { Background = CanvasColor, Children = { surface, BuildConnectionLog() } });

        // Remote applications that enable mouse reporting receive their clicks.
        // The keyboard, tab and footer menus are still available in that mode.
        root.ContextRequested += (_, e) =>
        {
            if (active == null) return;
            bool pointer = e.TryGetPosition(surface, out var point);
            if (pointer && !active.View.IsReadOnly && new Rect(surface.Bounds.Size).Contains(point) &&
                active.View.Snapshot is { MouseMode: > 0, ScrollOffset: 0 }) return;
            e.Handled = true;
            ShowTerminalMenu(active, !pointer);
        };
        // The drop indication overlays the client. Dragging a window over a
        // terminal must never change the remote PTY dimensions.
        return new Grid { Children = { root, mergeCue } };
    }

    private void UpdateStatus(Session session)
    {
        UpdateConnectionLog(session);
        destination.Text = session.Destination;
        string protocol = session.Address?.Protocol == "Local" ? "Local · " : "";
        string status = session.Message.Length == 0 ? Strings.Get("Connected") : session.Message;
        state.Text = protocol + status;
        ToolTip.SetTip(destination, destination.Text);
        ToolTip.SetTip(state, state.Text);
    }

    private void ShowTerminalMenu(Session session, bool keyboard = false)
    {
        if (ContextMenu?.IsOpen == true) return;
        if (active != session) Select(session);
        var menu = new ContextMenu
        {
            Placement = keyboard ? PlacementMode.Center : PlacementMode.Pointer
        }.Id("TerminalMenu");

        // Bind each command to the session for which the menu was opened.
        // In particular, a reconnect or a tab switch must never redirect input.
        bool Available() => session.Alive && !session.Closing && session.ConnectionLog == null;
        MenuItem Command(string name, string id, Action action, string? gesture = null, bool needsShell = false)
        {
            var item = new MenuItem { Header = name }.Id(id);
            if (gesture != null) item.InputGesture = KeyGesture.Parse(gesture);
            if (needsShell) item.IsEnabled = Available();
            item.Click += (_, _) =>
            {
                if (active == session && (!needsShell || Available())) action();
            };
            return item;
        }

        var copy = Command(Strings.Get("Copy"), "Copy", async () =>
        {
            try { await session.View.CopyAsync(); }
            catch (Exception ex) { await Warn(this, ex.Message); }
        }, "Ctrl+Shift+C");
        copy.IsEnabled = session.View.SelectedText.Length > 0;
        menu.Items.Add(copy);
        var clients = app.Assistant.Clients;
        if (clients.Count > 0)
        {
            MenuItem Share(string label, string id, McpClientSession client) =>
                Command(label, id, async () => await app.Assistant.Actions.Share(this, client, session.View.SelectedText));
            var share = clients.Count == 1
                ? Share("Share selection with assistant…", "McpShare", clients[0])
                : new MenuItem { Header = "Share selection with assistant" }.Id("McpShare");
            if (clients.Count > 1)
                foreach (var client in clients)
                    share.Items.Add(Share(AgentPrompt.Display(client.Name) + "…", "McpShareWith", client));
            share.IsEnabled = copy.IsEnabled;
            menu.Items.Add(share);
        }
        menu.Items.Add(Command(Strings.Get("Select all"), "SelectAll", session.View.SelectAll, "Ctrl+Shift+A"));
        // Keep the usual shell actions visible but disabled on disconnected tabs.
        if (!session.View.IsReadOnly || (session.Cluster == null && !session.Alive))
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Command(Strings.Get("Paste"), "Paste", Paste, "Ctrl+Shift+V", needsShell: true));
            menu.Items.Add(Command(Strings.Get("Run snippet…"), "RunSnippet", ChooseSnippet, needsShell: true));
        }
        if (session.Cluster is { } cluster)
        {
            menu.Items.Add(new Separator());
            foreach (var action in cluster.Commands)
                menu.Items.Add(Command(Strings.Get(action.Title), action.Id, async () => await action.Run()));
        }
        if (session.Address is null or { Protocol: "SSH" })
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Command(Strings.Get("Files"), "Files", () => FileActions.Browse(session), needsShell: true));
            menu.Items.Add(Command(Strings.Get("Ports…"), "Ports", () => FileActions.Forward(session), needsShell: true));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Command(Strings.Get("Terminal settings…"), "TerminalSettings", () => _ = EditTerminalSettings(session)));
        menu.Items.Add(Command(Strings.Get("Info…"), "SessionInfo", () => _ = SessionInformation.Show(session)));
        if (tabs.Count > 1) menu.Items.Add(Command(Strings.Get("Detach"), "Detach", Detach, "Ctrl+Shift+D"));
        var move = new MenuItem { Header = Strings.Get("Move to window") }.Id("MoveTab");
        foreach (var target in app.Windows.Values)
        {
            if (target == this || target.active == null || target.asking || target.OwnedWindows.Count != 0) continue;
            move.Items.Add(Command(Describe(target.active), "MoveTo-" + target.Group, () =>
            {
                if (!target.IsVisible || target.asking || target.OwnedWindows.Count != 0) return;
                app.Move(session, target.Group);
                target.Resume();
            }));
        }
        move.IsEnabled = move.Items.Count != 0;
        menu.Items.Add(move);
        menu.Items.Add(Command(Strings.Get("Close session"), "CloseTab", () => _ = CloseSessions([session]), "Ctrl+Shift+W"));
        ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ContextMenu == menu) ContextMenu = null;
            if (IsActive && OwnedWindows.Count == 0) active?.View.Focus();
        };
        menu.Open(this);
    }

    private async void Paste()
    {
        if (active is not { Alive: true, Closing: false } session) return;
        session.View.Focus();
        try { await session.View.PasteAsync(); }
        catch (Exception ex) { await Warn(this, ex.Message); }
    }

    private async void ChooseSnippet()
    {
        if (active is not { Alive: true, Closing: false } session) return;
        var snippets = app.Account.State.Snippets.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (snippets.Length == 0) { Editors.Snippets(this, app); return; }

        var dialog = Panel(Strings.Get("Run snippet"), out var body, 510, resizable: true);
        body.Children.Add(Label($"Review the commands before sending them to {session.Destination}."));
        var choices = new ComboBox
        {
            ItemsSource = snippets.Select(s => s.Name).ToArray(), SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        }.Id("RunSnippetChoice");
        var preview = Field("No commands", "RunSnippetPreview");
        preview.FlowDirection = FlowDirection.LeftToRight;
        preview.IsReadOnly = preview.AcceptsReturn = true;
        preview.TextWrapping = TextWrapping.Wrap;
        preview.Height = 150;
        preview.FontFamily = session.View.FontFamily;
        var confirm = Action(Strings.Get("Run"), "Run", () => dialog.Close(true), true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        void Review()
        {
            int index = choices.SelectedIndex;
            preview.Text = index >= 0 && index < snippets.Length
                ? TerminalInput.Paste(snippets[index].Content, false).TrimEnd('\r') : "";
            confirm.IsEnabled = !string.IsNullOrWhiteSpace(preview.Text);
        }
        choices.SelectionChanged += (_, _) => Review();
        Review();
        AutomationProperties.SetName(choices, Strings.Get("Snippet"));
        AutomationProperties.SetName(preview, Strings.Get("Commands"));
        body.Children.Add(Section(Strings.Get("Snippet")));
        body.Children.Add(choices);
        body.Children.Add(Section(Strings.Get("Commands")));
        body.Children.Add(preview);
        body.Children.Add(Actions(confirm, cancel));
        dialog.Opened += (_, _) => choices.Focus();
        bool accepted = await dialog.ShowDialog<bool>(this);
        if (active != session || !session.Alive || session.Closing) return;
        session.View.Focus();
        if (!accepted || !confirm.IsEnabled) return;
        if (session.Cluster?.RunSnippet is { } run) run(preview.Text ?? "");
        else session.SendInput((session.View.UseUtf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes(preview.Text + "\r"));
    }
}
