using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using BoostSSH.Sync;
using static BoostSSH.Ui;
using StrokePath = Avalonia.Controls.Shapes.Path;

namespace BoostSSH;

internal sealed partial class Launcher
{
    // Measure the actual language and font, including the input hint. Keep the same
    // controls and tab order as the window grows or actions move onto a second line.
    private sealed class AdaptiveRow : Panel
    {
        private const double Gap = 10;
        private const double LineGap = 6;
        private bool stacked;

        public AdaptiveRow(Control leading, Control actions)
        {
            Children.Add(leading);
            Children.Add(actions);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var leading = Children[0];
            var actions = Children[1];
            actions.Measure(availableSize);
            leading.Measure(Size.Infinity);
            // Keep a small allowance for the text presenter inset and fractional pixel rounding.
            stacked = leading.DesiredSize.Width + Gap + actions.DesiredSize.Width + 4 > availableSize.Width;
            var width = stacked ? availableSize.Width : availableSize.Width - Gap - actions.DesiredSize.Width;
            leading.Measure(new Size(width, availableSize.Height));
            var left = leading.DesiredSize;
            var right = actions.DesiredSize;
            return stacked
                ? new Size(Math.Max(left.Width, right.Width), left.Height + LineGap + right.Height)
                : new Size(left.Width + Gap + right.Width, Math.Max(left.Height, right.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var leading = Children[0];
            var actions = Children[1];
            var x = Math.Max(0, finalSize.Width - actions.DesiredSize.Width);
            var y = stacked ? leading.DesiredSize.Height + LineGap : 0;
            leading.Arrange(new Rect(0, 0, stacked ? finalSize.Width : Math.Max(0, x - Gap),
                stacked ? leading.DesiredSize.Height : finalSize.Height));
            actions.Arrange(new Rect(x, y, finalSize.Width - x, Math.Max(0, finalSize.Height - y)));
            return finalSize;
        }
    }

    // An outer scroll viewer keeps the footer reachable when multiple rows wrap.
    // Give the list a finite initial viewport so saved profiles still scroll internally.
    private sealed class ConnectionArea : Panel
    {
        protected override Size MeasureOverride(Size availableSize) =>
            base.MeasureOverride(new Size(availableSize.Width, Children[0].MinHeight));
    }

    // Keep the same silhouette and fill colors as res/drawable/ic_launcher.xml.
    private static Border Brand() => new()
    {
        Width = 30, Height = 30, CornerRadius = new CornerRadius(6),
        FlowDirection = FlowDirection.LeftToRight,
        VerticalAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.Parse("#FFC107")),
        Child = new StrokePath
        {
            Data = Geometry.Parse("M23,29L48,54L23,79L16,72L34,54L16,36ZM49,70H89V80H49Z"),
            Stretch = Stretch.Uniform, Margin = new Thickness(4), Fill = new SolidColorBrush(Color.Parse("#263238"))
        }
    };

    private readonly Geometry SearchPath = Geometry.Parse("M15 9A6 6 0 1 1 3 9A6 6 0 1 1 15 9M13 13L20 20");

    private static StrokePath Glyph(Geometry data) => new()
    {
        Data = data, Width = 17, Height = 17, Stretch = Stretch.Uniform,
        StrokeThickness = 1.5, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        [!StrokePath.StrokeProperty] = new DynamicResourceExtension("Muted"),
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };

    private static Border Bar(Control child, bool top) => new()
    {
        Child = child, Padding = new Thickness(14, top ? 10 : 5),
        BorderThickness = top ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0),
        [!Border.BorderBrushProperty] = new DynamicResourceExtension("Rule"),
        [!Border.BackgroundProperty] = new DynamicResourceExtension(top ? "Paper" : "Surface")
    };

    private static Button Tool(string text, string id, Action command, string icon)
    {
        var button = Action(text, id, command);
        button.Classes.Add("flat");
        Decorate(button, icon);
        return button;
    }

    private ListBoxItem ConnectionRow(SyncedConnection p, string title, string endpoint, bool blocked,
        ListBox? owner = null, string? summary = null, string? group = null, KubeRow? cluster = null)
    {
        var name = Label(title, 14, true);
        var address = Label(endpoint, 13);
        address.FlowDirection = FlowDirection.LeftToRight;
        address.Classes.Add("muted");
        name.TextWrapping = address.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = address.TextTrimming = TextTrimming.CharacterEllipsis;
        var icon = ConnectionIconPicker.Preview(ConnectionIcon.Read(Account.State,
            cluster?.Profile.Id.ToString() ?? p.Id, cluster != null), cluster != null);
        var description = new StackPanel { Spacing = 1, Children = { name, address } };
        var item = new ListBoxItem
        {
            Tag = (object?)cluster ?? p, MinHeight = 54, HorizontalContentAlignment = HorizontalAlignment.Stretch
        }.Id((owner == null ? "Profile-" : "ManageProfile-") + p.Id);
        item.Classes.Add("profile");

        string label = group == null ? title : group + " / " + title;
        Control trailing;
        if (owner == null)
        {
            var button = Action(Strings.Get(cluster == null ? "Connect" : "Open"), "Connect-" + p.Id, () =>
            {
                list.SelectedItem = item;
                OpenSelected();
            });
            button.Classes.Add("rowConnect");
            button.Margin = new Thickness(0, 0, 16, 0);
            button.IsEnabled = !blocked;
            button.IsTabStop = false;
            button.GotFocus += (_, _) => list.SelectedItem = item;
            button.DoubleTapped += (_, e) => e.Handled = true;
            AutomationProperties.SetName(button, $"{button.Content} · {label}");
            rowButtons.Add(p.Id, button);
            trailing = button;
            if (blocked)
            {
                var warning = Label("Review", 13);
                warning.Classes.Add("danger");
                description.Children.Add(warning);
            }
            item.DoubleTapped += (_, _) => OpenSelected();
        }
        else
        {
            var note = Label(blocked ? "Review" : summary ?? p.Protocol.ToUpperInvariant(), 13);
            note.Classes.Add(blocked ? "danger" : "muted");
            summary = note.Text;
            trailing = note;
        }
        item.Content = Across(icon, Across(description, trailing), "Auto,*");
        if (blocked) summary = "Review";
        ToolTip.SetTip(item, label + "\n" + endpoint + (summary == null ? "" : "\n" + summary));
        AutomationProperties.SetName(item, $"{label}, {endpoint}" + (summary == null ? "" : ", " + summary));
        item.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsRightButtonPressed) (owner ?? list).SelectedItem = item;
        }, RoutingStrategies.Tunnel);
        return item;
    }

    private ListBoxItem GroupHeader(string id, string title, int count, bool folded)
    {
        // Center the ink in both orientations. Uniform stretching anchors
        // the short edge of the chevron to the top or left of the square.
        var arrow = Glyph(Geometry.Parse(folded ? "M3 1L7 5L3 9" : "M1 3L5 7L9 3"));
        arrow.Width = arrow.Height = 10;
        arrow.Stretch = Stretch.None;

        // Use the same 30 DIP icon column as the connections below. Keep
        // the original group name intact for search and accessibility.
        var leading = new Grid { ColumnDefinitions = new ColumnDefinitions("10,30"), Children = { arrow } };
        var prefix = StringInfo.GetNextTextElement(title);
        var caption = title;
        if (prefix.Length > 0 && ConnectionIcon.ValidEmoji(prefix))
        {
            var badge = new EmojiBadge(prefix, 18);
            Grid.SetColumn(badge, 1);
            leading.Children.Add(badge);
            caption = title[prefix.Length..].TrimStart();
        }
        var label = Label(caption, 14, true);
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        var total = Label(count.ToString());
        total.Classes.Add("muted");
        var header = Action(title, "Group-" + id, () => ToggleGroup(id));
        header.Classes.Add("groupHeader");
        header.Content = Across(leading, Across(label, total), "Auto,*");
        header.HorizontalAlignment = header.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        header.VerticalContentAlignment = VerticalAlignment.Stretch;
        // The bottom divider takes the last pixel of padding.
        header.Padding = new Thickness(4, 5, 26, 4);
        header.IsTabStop = false;
        string action = folded ? "Expand" : "Collapse";
        AutomationProperties.SetName(header, $"{action} {title} ({count})");
        ToolTip.SetTip(header, $"{action} {title}");
        var item = new ListBoxItem
        {
            Tag = id, Content = header, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        item.Classes.Add("group");
        item.ContextRequested += (_, e) => e.Handled = true;
        AutomationProperties.SetName(item, $"{title}, {count}, " + (folded ? "collapsed" : "expanded"));
        return item;
    }

    private static MenuItem Command(string text, string id, Action action)
    {
        var item = new MenuItem { Header = text }.Id(id);
        item.Click += (_, _) => action();
        return item;
    }

    private static Button MenuButton(string label, string id, Func<ContextMenu> create)
    {
        var button = new Button { Content = label, HorizontalContentAlignment = HorizontalAlignment.Center }.Id(id);
        button.Click += (_, _) => OpenMenu(button, create());
        return button;
    }

    private static void OpenMenu(Control anchor, ContextMenu menu)
    {
        if (anchor is Button) menu.Placement = PlacementMode.Bottom;
        anchor.ContextMenu = menu;
        menu.Closed += (_, _) => anchor.ContextMenu = null;
        menu.Open(anchor);
    }

    private ContextMenu ManageMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Command(Strings.Get("Identities…"), "Identities", () => Editors.Identities(this, Account)));
        menu.Items.Add(Command(Strings.Get("Groups…"), "Groups", () => ManageProfiles(ProfileSection.Group)));
        menu.Items.Add(Command(Strings.Get("Snippets…"), "Snippets", () => Editors.Snippets(this, app)));
        menu.Items.Add(Command(Strings.Get("Port forwards…"), "PortForwards", () => ManageProfiles(ProfileSection.LocalForwards)));
        menu.Items.Add(Command(Strings.Get("Shared connections…"), "Teams", Teams));
        menu.Items.Add(new Separator());
        menu.Items.Add(Command("Kubernetes…", "Kubernetes", async () => await OpenKubernetes()));
        return menu;
    }

    private ContextMenu ConnectionMenu()
    {
        if (SelectedCluster is { } cluster)
        {
            var actions = new ContextMenu();
            actions.Items.Add(Command("Edit…", "RowEdit", async () => await OpenKubernetes(cluster.Profile.Id)));
            actions.Items.Add(Command("Connection icon…", "ConnectionIcon", async () =>
                await EditIcon(this, cluster.Profile.Id.ToString(), cluster.Profile.Name, cluster.Profile.Selected.Server, true)));
            actions.Items.Add(Command(Strings.Get("Duplicate…"), "DuplicateProfile", async () =>
                await OpenKubernetes(cluster.Profile.Id, duplicate: true)));
            actions.Items.Add(new Separator());
            actions.Items.Add(Command("Delete…", "Delete", async () =>
            {
                if (await Choose(this, "Delete connection", cluster.Profile.RemovalPrompt, "Delete", "Cancel") != "Delete") return;
                try
                {
                    clusterStore!.Remove(cluster.Profile.Id);
                    if (useCounts.Remove(cluster.Profile.Id.ToString())) app.Store.Set("localOpenCounts", useCounts);
                    ReloadAddressBook();
                }
                catch (Exception e) { await Warn(this, e.Message); }
            }));
            return actions;
        }
        // A reload may change the selected row while a menu is open.
        var profile = Selected!;
        var menu = new ContextMenu();
        menu.Items.Add(Command(Strings.Get("Edit…"), "RowEdit", () => Edit(profile)));
        menu.Items.Add(Command(Strings.Get("Connection icon…"), "ConnectionIcon", async () =>
            await EditIcon(this, profile.Id, profile.DisplayName(), profile.Host)));
        menu.Items.Add(Command(Strings.Get("Duplicate…"), "DuplicateProfile", () => Edit(profile, true)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Command(Strings.Get("Delete…"), "Delete", () => Delete(profile)));
        return menu;
    }

    internal async Task EditIcon(Window owner, string id, string title, string detail, bool cluster = false)
    {
        try
        {
            var source = Account.State;
            var initial = ConnectionIcon.Read(source, id, cluster);
            var choice = await ConnectionIconPicker.Open(owner, title, detail, initial, cluster);
            if (choice == null || choice == initial) return;
            Account.Edit(state =>
            {
                if (!cluster && !state.Connections.Any(c => c.Id == id))
                    throw new InvalidOperationException("This connection was removed while you were editing its icon.");
                new EditGuard(source, state).Icon(id, choice, cluster);
            });
        }
        catch (Exception e) { await Warn(owner, e.Message); }
    }
}
