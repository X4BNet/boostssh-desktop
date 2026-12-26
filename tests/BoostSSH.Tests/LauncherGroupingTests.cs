using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using SkiaSharp;

namespace BoostSSH.Tests;

public sealed class LauncherGroupingTests
{
    private static string Id() => Guid.NewGuid().ToString();

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, string id)
    {
        Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Press(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
    }

    [AvaloniaFact]
    public async Task BlankNicknameStaysBlankThroughSaveAndEditWhileDisplayTracksHost()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        Find<TextBox>(main, "Host").Text = "dev@api.example:2222";
        Pump();
        Click(main, "Connect");
        Assert.Equal("api.example", (await d.Read(Op.Open)).Text);
        Click(main, "SaveQuick");
        var editor = Assert.Single(main.OwnedWindows);
        Find<TextBox>(editor, "ProfileName").Text = "   ";
        Click(editor, "SaveProfile");
        var profile = Assert.Single(d.Account.State.Connections);
        Assert.Empty(profile.Name);
        var row = Find<ListBoxItem>(main, "Profile-" + profile.Id);
        Assert.Equal("api.example, ssh://dev@api.example:2222", AutomationProperties.GetName(row));
        Find<ListBox>(main, "Connections").SelectedItem = row;
        Click(main, "Edit");
        editor = Assert.Single(main.OwnedWindows);
        Assert.True(string.IsNullOrEmpty(Find<TextBox>(editor, "ProfileName").Text));
        Find<TextBox>(editor, "ProfileHost").Text = "renamed.example";
        Click(editor, "SaveProfile");
        Assert.Empty(Assert.Single(d.Account.State.Connections).Name);
        Click(main, "Connect-" + profile.Id);
        var saved = await d.Read(Op.Open);
        Assert.Equal("renamed.example", saved.Text);
        Assert.Equal("dev", saved.Start!.User);
        Assert.Equal(2222, saved.Start.Port);
    }

    [AvaloniaFact]
    public void GroupHeaderAlignsCaretTitleAndCount()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        var team = new SyncedGroup(Id(), "👀 Monitoring");
        var profile = new SyncedConnection(Id(), "", "edge.example.test", GroupId: team.Id);
        var second = new SyncedGroup(Id(), "Operations");
        d.Account.Edit(s =>
        {
            s.Upsert(team);
            s.Upsert(profile);
            s.Upsert(second);
            s.Upsert(new SyncedConnection(Id(), "Build host", "build.example.test", GroupId: second.Id));
        });
        Pump();

        static TextBlock Heading(Button header, string text) =>
            header.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == text);
        double Left(Control control) => control.TranslatePoint(default, main)!.Value.X;
        double Right(Control control) => Left(control) + control.Bounds.Width;
        double Middle(Control control) => Left(control) + control.Bounds.Width / 2;
        var row = Find<ListBoxItem>(main, "Profile-" + profile.Id);
        var host = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == profile.Host);
        var symbol = row.GetVisualDescendants().OfType<Grid>().Single(g => AutomationProperties.GetAutomationId(g) == "ConnectionIconPreview");
        var textLeft = Left(host);
        var iconCenter = Middle(symbol);
        var countRight = Right(Find<Button>(main, "Connect-" + profile.Id));
        bool review = Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") == "1";
        if (review)
        {
            using var frame = main.CaptureRenderedFrame()!;
            frame.Save(Path.Combine(AppContext.BaseDirectory, "group-list.png"), PngBitmapEncoderOptions.Default);
        }

        foreach (var state in new[] { "expanded", "collapsed" })
        {
            var header = Find<Button>(main, "Group-" + team.Id);
            var plain = Find<Button>(main, "Group-" + second.Id);
            var badge = Assert.Single(header.GetVisualDescendants().OfType<EmojiBadge>());
            Assert.Equal("👀", badge.Text);
            Assert.Contains(team.Name, AutomationProperties.GetName(header));
            Assert.Equal(iconCenter, Middle(badge), 1);
            var text = Heading(header, "Monitoring");
            var count = Heading(header, "1");
            Assert.Equal(textLeft, Left(text), 1);
            Assert.Equal(textLeft, Left(Heading(plain, second.Name)), 1);
            Assert.Equal(countRight, Right(count), 1);
            Assert.Equal(text.TranslatePoint(default, header)!.Value.Y, count.TranslatePoint(default, header)!.Value.Y, 1);
            Assert.Equal(text.FontSize, count.FontSize);

            CheckCaret(header, state, review);
            Click(main, "Group-" + team.Id);
        }
    }

    private static void CheckCaret(Button header, string state, bool review)
    {
        // A centered Path can still paint its chevron against one edge.
        // Measure the visible stroke at common display scales.
        var arrow = Assert.Single(header.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
        var center = arrow.TranslatePoint(new Rect(arrow.Bounds.Size).Center, header)!.Value;
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        {
            var size = PixelSize.FromSize(header.Bounds.Size, scale);
            using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
            bitmap.Render(header);
            using var buffer = new MemoryStream();
            bitmap.Save(buffer, PngBitmapEncoderOptions.Default);
            var png = buffer.ToArray();
            if (review)
                File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, $"group-{state}-{scale * 100}.png"), png);
            using var pixels = SKBitmap.Decode(png);
            var ink = new List<PixelPoint>();
            for (int x = 0; x < (center.X + 7) * scale; x++)
            for (int y = 3; y < pixels.Height - 3; y++)
                if (pixels.GetPixel(x, y) is { Alpha: > 100, Red: < 175 }) ink.Add(new PixelPoint(x, y));
            Assert.NotEmpty(ink);
            var xCenter = (ink.Min(p => p.X) + ink.Max(p => p.X) + 1) / (2 * scale);
            var yCenter = (ink.Min(p => p.Y) + ink.Max(p => p.Y) + 1) / (2 * scale);
            Assert.InRange(Math.Abs(xCenter - center.X), 0, 1);
            Assert.InRange(Math.Abs(yCenter - header.Bounds.Height / 2), 0, 1);
        }
    }

    [AvaloniaFact]
    public async Task FoldedGroupsRememberTheirStateAndSearchOpensOnlyMatchingProfiles()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        main.Height = 740;
        var team = new SyncedGroup(Id(), "Development");
        var first = new SyncedConnection(Id(), "API", "api.example", Username: "alice", GroupId: team.Id);
        var last = new SyncedConnection(Id(), "Web", "web.example", Username: "bob", GroupId: team.Id);
        var local = new SyncedConnection(Id(), "Console", "cmd", Protocol: "local");
        d.Account.Edit(state =>
        {
            state.Upsert(team);
            state.Upsert(last);
            state.Upsert(local);
            state.Upsert(first);
        });
        Pump();
        var list = Find<ListBox>(main, "Connections");
        string[] Rows() => list.Items.OfType<ListBoxItem>().Select(item => item.Tag)
            .OfType<SyncedConnection>().Select(p => p.Id).ToArray();
        Assert.Equal(new[] { first.Id, last.Id, local.Id }, Rows());
        Assert.Contains("Collapse Development (2)", AutomationProperties.GetName(Find<Button>(main, "Group-" + team.Id)));
        Assert.Contains("Ungrouped", AutomationProperties.GetName(Find<Button>(main, "Group-ungrouped")));
        var web = Find<ListBoxItem>(main, "Profile-" + last.Id);
        Assert.Equal("Development / Web, ssh://bob@web.example", AutomationProperties.GetName(web));
        Assert.DoesNotContain(web.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Development / Web");
        list.SelectedItem = web;
        Click(main, "Group-" + team.Id);
        Assert.Equal(new[] { local.Id }, Rows());
        Assert.False(Find<Button>(main, "Edit").IsEnabled);
        Assert.Contains(team.Id, d.Store.Get<HashSet<string>>("collapsedGroups")!);
        Assert.Contains("Expand Development", AutomationProperties.GetName(Find<Button>(main, "Group-" + team.Id)));

        var search = Find<TextBox>(main, "Search");
        search.Focus();
        search.Text = "BOB dev";
        Pump();
        Assert.Equal(new[] { last.Id }, Rows());
        Press(main, Key.Enter);
        Assert.Equal(last.Host, (await d.Read(Op.Open)).Start!.Host);
        Press(main, Key.Down);
        Assert.Equal(last.Id, Assert.IsType<SyncedConnection>(Assert.IsType<ListBoxItem>(list.SelectedItem).Tag).Id);
        Click(main, "ClearSearch");
        Assert.Equal(new[] { local.Id }, Rows());
        var header = Assert.IsType<ListBoxItem>(list.Items[0]);
        list.SelectedItem = header;
        Assert.True(header.Focus());
        Press(main, Key.Right);
        Assert.Equal(new[] { first.Id, last.Id, local.Id }, Rows());
        Assert.Empty(d.Store.Get<HashSet<string>>("collapsedGroups")!);
        Press(main, Key.Left);
        Assert.Equal(new[] { local.Id }, Rows());
        Press(main, Key.Space);
        Assert.Equal(new[] { first.Id, last.Id, local.Id }, Rows());
    }

    [AvaloniaFact]
    public void SyncedShellFromAnotherOsShowsAvailableChoicesAndPreservesTheProfile()
    {
        using var d = new WindowTests.Desktop();
        string shell = OperatingSystem.IsLinux() ? "cmd" : "sh";
        var saved = new SyncedConnection(Id(), "Console", shell, Protocol: "local");
        d.Account.Edit(state => state.Upsert(saved));
        Pump();
        Click(d.Main, "Connect-" + saved.Id);
        var warning = Assert.Single(d.Main.OwnedWindows);
        Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(),
            label => label.Text?.Contains(Launcher.ShellHint) == true);
        Click(warning, "OK");
        Assert.Equal(shell, Assert.Single(d.Account.State.Connections).Host);
        Assert.Null(d.Store.Get<Dictionary<string, int>>("localOpenCounts"));
    }

    [AvaloniaFact]
    public async Task RowConnectUsesItsOwnProfileAndStaysClearOfTheScrollBar()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        main.Width = main.MinWidth;
        var first = new SyncedConnection(Id(), "Alpha", "alpha.test", Username: "alice");
        var second = new SyncedConnection(Id(), "Beta", "beta.test", Username: "bob");
        d.Account.Edit(state =>
        {
            state.Upsert(first);
            state.Upsert(second);
            for (int i = 0; i < 14; i++) state.Upsert(new SyncedConnection(Id(), "Staging " + i, "old.test"));
        });
        Pump();
        var list = Find<ListBox>(main, "Connections");
        list.SelectedIndex = 0;
        var button = Find<Button>(main, "Connect-" + second.Id);
        Assert.Equal("Connect", button.Content);
        double right = button.TranslatePoint(new Point(), list)!.Value.X + button.Bounds.Width;
        Assert.InRange(list.Bounds.Width - right, 16, 60);
        Click(main, "Connect-" + second.Id);
        Assert.Equal(second.Host, (await d.Read(Op.Open)).Start!.Host);
        Assert.Equal(1, list.SelectedIndex);
        Assert.True(Find<Button>(main, "Edit").IsEnabled);
        Assert.True(Find<Button>(main, "More").IsEnabled);
    }

    [AvaloniaFact]
    public void FilteringAndFoldingOtherGroupsPreservesSelectionAndStoredState()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        main.Height = 740;
        var north = new SyncedGroup(Id(), "North");
        var south = new SyncedGroup(Id(), "South");
        var primary = new SyncedConnection(Id(), "North", "node1.test", GroupId: north.Id);
        var secondary = new SyncedConnection(Id(), "South", "node2.test", GroupId: south.Id);
        d.Account.Edit(s =>
        {
            s.Upsert(south);
            s.Upsert(north);
            s.Upsert(primary);
            s.Upsert(secondary);
        });
        Pump();
        var list = Find<ListBox>(main, "Connections");
        var row = Find<ListBoxItem>(main, "Profile-" + primary.Id);
        list.SelectedItem = row;
        Assert.True(row.Focus());
        Click(main, "Group-" + south.Id);
        Assert.Same(Find<ListBoxItem>(main, "Profile-" + primary.Id), list.SelectedItem);
        Assert.True(Find<Button>(main, "Edit").IsEnabled);
        var search = Find<TextBox>(main, "Search");
        search.Text = "ssh://node";
        Pump();
        var header = Assert.IsType<ListBoxItem>(list.Items[0]);
        list.SelectedItem = header;
        Assert.True(header.Focus());
        Press(main, Key.Right); // already expanded
        Assert.Equal(4, list.ItemCount);
        Press(main, Key.Enter);
        Assert.Equal(3, list.ItemCount);
        Press(main, Key.Left); // already folded
        Assert.Equal(3, list.ItemCount);
        Press(main, Key.Down);
        Assert.Equal(3, list.ItemCount);
        Assert.Equal(south.Id, Assert.Single(d.Store.Get<HashSet<string>>("collapsedGroups")!));
        search.Text = "";
        Pump();
        Assert.Equal(3, list.ItemCount);
        Assert.NotNull(Find<Button>(main, "Connect-" + primary.Id));
        Assert.Contains("Expand South", AutomationProperties.GetName(Find<Button>(main, "Group-" + south.Id)));
        var reopened = new Launcher(d.App);
        reopened.Show();
        try
        {
            Pump();
            Assert.Contains("Expand South", AutomationProperties.GetName(Find<Button>(reopened, "Group-" + south.Id)));
            Assert.Equal(3, Find<ListBox>(reopened, "Connections").ItemCount);
        }
        finally { reopened.Close(); }
    }

}
