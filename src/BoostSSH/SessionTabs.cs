using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class SessionWindow
{
    private const double TabBarHeight = 42;
    // Leave room for Windows' native caption buttons and a draggable gutter.
    private const double CaptionSpace = 180;
    private readonly Border tabBar = new() { Height = TabBarHeight, IsVisible = false };
    private bool revealPending;
    private Button tabList = null!;

    private sealed record TabHeader(Border Root, Button Button, Button Close, TextBlock Label, Viewbox Icon)
    {
        public ConnectionIcon? Artwork { get; set; }
    }

    private void BuildTabBar()
    {
        tabScroller.Content = strip;
        tabScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        tabScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        tabScroller.Id("TabStrip");
        tabScroller.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y == 0 || e.KeyModifiers != KeyModifiers.None) return;
            tabScroller.Offset = new Vector(tabScroller.Offset.X - e.Delta.Y * 96, 0);
            e.Handled = true;
        };

        tabList = TabAction("All tabs", "AllTabs", "", ListTabs);
        var caret = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M1 1L6 6L11 1"), StrokeThickness = 1.6, Width = 12, Height = 7,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, IsHitTestVisible = false
        }.Id("TabCaret");
        caret.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, tabList.GetObservable(Button.ForegroundProperty));
        tabList.Content = caret;
        var add = TabAction("New tab (Ctrl+Shift+T)", "NewTab", "+", () => app.NewTab(Group));
        var tools = Row(tabList, tabScroller, add);
        tools.Spacing = 2;
        tools.HorizontalAlignment = HorizontalAlignment.Left;
        tools.Margin = new Thickness(6, 5, CaptionSpace, 0);
        tabBar.Classes.Add("tabBar");
        tabBar.Child = tools;
        WindowDecorationProperties.SetElementRole(tabBar, WindowDecorationsElementRole.TitleBar);
        WindowDecorationProperties.SetElementRole(tools, WindowDecorationsElementRole.User);
    }

    private static Button TabAction(string name, string id, string glyph, Action action)
    {
        var button = new TerminalButton(name, id, action)
        {
            Content = glyph, FontSize = 20, Padding = new Thickness(0), Width = 32,
            Height = 32, MinHeight = 0, CornerRadius = new CornerRadius(16),
            VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("flat");
        ToolTip.SetTip(button, name);
        return button;
    }

    private TabHeader CreateTab(Session session)
    {
        var label = Label(session.Name, 13);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.Margin = new Thickness(6, 0, 0, 0);
        var icon = new Viewbox { Height = 20, Width = 20, IsHitTestVisible = false };

        var face = new DockPanel { IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left);
        face.Children.Add(icon);
        face.Children.Add(label);
        var button = new TerminalButton(session.Name, "Tab-" + session.Id, () => Select(session))
        {
            Content = face, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        button.Classes.Add("tab");
        ToolTip.SetTip(button, Describe(session));
        EnableDrag(button, session);

        var close = TabAction(Strings.Get("Close") + " " + session.Name, "CloseTab-" + session.Id, "×", () => _ = CloseSessions([session]));
        close.Width = close.Height = 24;
        close.FontSize = 16;
        close.Margin = new Thickness(0, 0, 4, 0);
        var row = Across(button, close);
        row.ColumnSpacing = 0;
        var root = new Border { Child = row, Classes = { "sessionTab" }, Margin = new Thickness(0, 0, 2, 0) };
        root.ContextRequested += (sender, e) =>
        {
            e.Handled = true;
            ShowTerminalMenu(session, !e.TryGetPosition(root, out _));
        };
        var header = new TabHeader(root, button, close, label, icon) { Artwork = ArtworkFor(session) };
        icon.AttachedToVisualTree += (_, _) => ShowTabIcon(header);
        return header;
    }

    private static string Describe(Session session)
    {
        string address = session.Destination;
        if (address == session.Name) return address;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Host.Trim('[', ']'), session.Name, StringComparison.OrdinalIgnoreCase)) return address;
        return $"{session.Name} · {address}";
    }

    private void ListTabs()
    {
        var menu = new ContextMenu { MaxHeight = Math.Min(460, Math.Max(160, Bounds.Height - TabBarHeight)),
            Placement = PlacementMode.Bottom };
        foreach (var session in tabs)
        {
            var description = Describe(session);
            var item = new MenuItem
            {
                Header = description, Icon = active == session ? "✓" : null,
                HeaderTemplate = new FuncDataTemplate<string>((caption, _) =>
                {
                    var label = Label(caption ?? "");
                    label.MaxWidth = 340;
                    label.FlowDirection = FlowDirection.LeftToRight;
                    return label;
                })
            };
            AutomationProperties.SetName(item, description);
            item.Click += (_, _) => Select(session);
            menu.Items.Add(item);
        }
        tabList.ContextMenu = menu;
        menu.Closed += (_, _) => tabList.ContextMenu = null;
        menu.Open(tabList);
    }

    internal void FitTabs()
    {
        bool show = tabs.Count > 1;
        if (show != tabBar.IsVisible)
        {
            // Keep the real window title for Alt+Tab and UI Automation. Only
            // the drawn caption is replaced with the interactive strip.
            WindowDrawnDecorations.SetTitleBarDecorations(this, show
                ? TitleBarDecorations.MinimizeButton | TitleBarDecorations.MaximizeButton | TitleBarDecorations.CloseButton
                : TitleBarDecorations.All);
            ExtendClientAreaTitleBarHeightHint = show ? TabBarHeight : -1;
            ExtendClientAreaToDecorationsHint = show;
        }
        tabBar.IsVisible = tabScroller.IsVisible = show;
        if (!show) return;

        // A labelled tab keeps its close target. Icon tabs can be middle-clicked
        // or selected first. The active tab always has a label and a close target.
        double available = Math.Max(208, (Bounds.Width > 0 ? Bounds.Width : Width) - CaptionSpace - 74);
        tabScroller.MaxWidth = available;
        double share = Math.Floor(available / tabs.Count);
        bool compact = app.Options.CompactTabs && share < 106;
        double activeWidth = Math.Clamp(available - 40 * (tabs.Count - 1), 166, 212);
        foreach (var (id, header) in headers)
        {
            bool selected = active?.Id == id;
            bool hasIcon = header.Artwork != null;
            header.Icon.IsVisible = hasIcon;
            header.Label.Margin = new Thickness(hasIcon ? 6 : 0, 0, 0, 0);
            bool collapsed = compact && !selected && hasIcon;
            header.Root.Width = (collapsed ? 40 : compact && selected ? activeWidth : Math.Clamp(share, 106, 212)) - 2;
            header.Root.Classes.Set("selected", selected);
            header.Button.Classes.Set("accent", selected);
            header.Label.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            header.Button.Padding = collapsed ? new Thickness(0) : new Thickness(8, 0, 2, 0);
            header.Button.HorizontalContentAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
            header.Label.IsVisible = header.Close.IsVisible = !collapsed;
        }
        if (revealPending) return;
        revealPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            revealPending = false;
            if (IsVisible && tabBar.IsVisible && active != null)
                strip.ScrollIntoView(tabs.IndexOf(active));
        }, DispatcherPriority.Loaded);
    }

    private bool ReorderTab(Session session, Point point)
    {
        foreach (var target in tabs)
        {
            var root = headers[target.Id].Root;
            if (target == session || root.TranslatePoint(default, this) is not Point origin ||
                !new Rect(origin, root.Bounds.Size).Contains(point)) continue;
            int from = tabs.IndexOf(session), to = tabs.IndexOf(target);
            tabs.RemoveAt(from);
            tabs.Insert(to, session);
            // Reusing the same item at the edge of the viewport on the same
            // pointer event can leave it in the virtualizing panel's recycle
            // queue. Move only the visual contents of the affected slots.
            int first = Math.Min(from, to), last = Math.Max(from, to);
            for (int i = first; i <= last; i++) ((Grid)strip.Items[i]!).Children.Clear();
            for (int i = first; i <= last; i++) ((Grid)strip.Items[i]!).Children.Add(headers[tabs[i].Id].Root);
            Select(session);
            return true;
        }
        return false;
    }
}
