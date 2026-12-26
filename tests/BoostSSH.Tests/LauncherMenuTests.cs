using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;

namespace BoostSSH.Tests;

public sealed class LauncherMenuTests
{
    private static T Find<T>(Window owner, string name) where T : Control =>
        owner.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == name);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, string name)
    {
        Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    internal static void Choose(Window owner, string anchor, string name)
    {
        Click(owner, anchor);
        var menu = Find<Button>(owner, anchor).ContextMenu!;
        Assert.True(menu.IsOpen);
        Select(menu, name);
    }

    private static void Select(ContextMenu menu, string name)
    {
        var action = menu.Items.OfType<MenuItem>().Single(x => AutomationProperties.GetAutomationId(x) == name);
        action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        Pump();
    }

    [AvaloniaFact]
    public void ManageKeepsSharedToolsReachableFromOneMenu()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        Assert.True(Find<Button>(main, "Logs").IsEffectivelyVisible);
        Assert.False(Find<Button>(main, "More").IsEnabled);
        Click(main, "Manage");
        var menu = Find<Button>(main, "Manage").ContextMenu!;
        Assert.Equal(new[] { "Identities", "Groups", "Snippets", "PortForwards", "Teams", "Kubernetes" },
            menu.Items.OfType<MenuItem>().Select(AutomationProperties.GetAutomationId));
        menu.Close();
        Pump();
        Assert.Null(Find<Button>(main, "Manage").ContextMenu);
    }

    [AvaloniaFact]
    public void GroupShortcutOpensTheExistingEditorAndTracksSavedChanges()
    {
        using var d = new WindowTests.Desktop();
        Choose(d.Main, "Manage", "Groups");
        var groups = Assert.Single(d.Main.OwnedWindows);
        Assert.False(groups.CanResize);
        Assert.False(Find<Button>(groups, "ManageEdit").IsEffectivelyVisible);
        Assert.Contains("Save a connection", Find<TextBlock>(groups, "ManageHint").Text);
        Click(groups, "ManageNew");
        var editor = Assert.Single(groups.OwnedWindows);
        Find<TextBox>(editor, "ProfileName").Text = "API";
        Find<TextBox>(editor, "ProfileHost").Text = "api.test";
        Click(editor, "SaveProfile");
        Assert.False(Find<Button>(groups, "ManageNew").IsEffectivelyVisible);
        var profiles = Find<ListBox>(groups, "ManageProfiles");
        string SelectedName() => AutomationProperties.GetName(Assert.IsType<ListBoxItem>(profiles.SelectedItem))!;
        Assert.Contains("Ungrouped / API", SelectedName());
        Click(groups, "ManageEdit");
        editor = Assert.Single(groups.OwnedWindows);
        var field = Find<TextBox>(editor, "Group");
        Assert.True(field.IsFocused);
        field.Text = "Development";
        Click(editor, "SaveProfile");
        Assert.Contains("Development / API", SelectedName());
        Assert.Equal(Assert.Single(d.Account.State.Groups).Id, Assert.Single(d.Account.State.Connections).GroupId);
        Assert.IsType<ListBoxItem>(profiles.SelectedItem).Focus();
        groups.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
        editor = Assert.Single(groups.OwnedWindows);
        Assert.Equal("Development", Find<TextBox>(editor, "Group").Text);
        Find<TextBox>(editor, "Group").Text = "";
        Click(editor, "SaveProfile");
        Assert.Null(Assert.Single(d.Account.State.Connections).GroupId);
        Click(groups, "Close");
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public void ForwardShortcutOnlyCountsLocalSshRulesAndUsesTheConnectionDraft()
    {
        using var d = new WindowTests.Desktop();
        string Id() => Guid.NewGuid().ToString();
        d.Account.Edit(state => state.Upsert(new SyncedConnection(Id(), "Shell", "cmd", Protocol: "local")));
        Choose(d.Main, "Manage", "PortForwards");
        var manager = Assert.Single(d.Main.OwnedWindows);
        Assert.True(Find<Button>(manager, "ManageNew").IsEffectivelyVisible);
        Assert.Contains("SSH connection", Find<TextBlock>(manager, "ManageHint").Text);
        var server = new SyncedConnection(Id(), "Service", "host.test");
        var rule = new SyncedForward(Id(), "Admin", server.Id, "localhost", 8080, 80);
        d.Account.Edit(state =>
        {
            state.Upsert(server);
            state.Upsert(new SyncedConnection(Id(), "Another", "other.test"));
            state.Upsert(rule);
            state.Upsert(rule with { Id = Id(), Mode = 1 });
        });
        Pump();
        var profiles = Find<ListBox>(manager, "ManageProfiles");
        Assert.Equal(2, profiles.ItemCount);
        Assert.Contains("1 forward", AutomationProperties.GetName(Assert.IsType<ListBoxItem>(profiles.SelectedItem)));
        Click(manager, "ManageEdit");
        var editor = Assert.Single(manager.OwnedWindows);
        Assert.Equal("Service", Find<TextBox>(editor, "ProfileName").Text);
        var ports = Assert.Single(editor.OwnedWindows);
        var rules = Find<ListBox>(ports, "PortRules");
        Assert.Equal(1, rules.ItemCount);
        rules.SelectedIndex = 0;
        Find<TextBox>(ports, "PortNumber").Text = "8081";
        Click(ports, "ApplyPort");
        Click(ports, "Done");
        Assert.Equal(8080, d.Account.State.Forwards.Single(f => f.Id == rule.Id).LocalPort);
        Click(editor, "SaveProfile");
        Assert.Equal(8081, d.Account.State.Forwards.Single(f => f.Id == rule.Id).LocalPort);
        Assert.Equal(8080, d.Account.State.Forwards.Single(f => f.Mode == 1).LocalPort);
        Click(manager, "Close");
    }

    [AvaloniaFact]
    public void JumpRouteDistinguishesMatchingHostsInSearchTooltipAndAccessibleName()
    {
        using var d = new WindowTests.Desktop();
        string Id() => Guid.NewGuid().ToString();
        var gateway = new SyncedConnection(Id(), "Gateway", "jump.test", 2200, "ops");
        var hop = new SyncedConnection(Id(), "Internal", "internal.test", ViaId: gateway.Id);
        var target = new SyncedConnection(Id(), "Service", "host.test", ViaId: hop.Id);
        d.Account.Edit(state =>
        {
            state.Upsert(gateway);
            state.Upsert(hop);
            state.Upsert(target);
            state.Upsert(target with { Id = Id(), ViaId = null });
        });
        const string detail = "ssh://host.test · via Gateway (ssh://ops@jump.test:2200) → Internal (ssh://internal.test)";
        Find<TextBox>(d.Main, "Search").Text = "via Gateway (ssh://ops@jump.test:2200) → Internal";
        Pump();
        var list = Find<ListBox>(d.Main, "Connections");
        var item = Assert.Single(list.Items.OfType<ListBoxItem>());
        Assert.Equal("Profile-" + target.Id, AutomationProperties.GetAutomationId(item));
        Assert.Contains(detail, AutomationProperties.GetName(item));
        Assert.Contains(detail, Assert.IsType<string>(ToolTip.GetTip(item)));
        Assert.Contains(item.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == detail);
    }

    [AvaloniaFact]
    public void SelectingAConnectionMovesThePrimaryActionAndDuplicatePreservesTheOriginal()
    {
        using var d = new WindowTests.Desktop();
        var main = d.Main;
        var profile = new SyncedConnection(Guid.NewGuid().ToString(), "Staging", "stage.test");
        d.Account.Edit(state =>
        {
            state.Upsert(profile);
            state.Upsert(new SyncedForward(Guid.NewGuid().ToString(), "Database", profile.Id, "db.test", 5432, 5432));
        });
        var list = Find<ListBox>(main, "Connections");
        list.SelectedIndex = 0;
        var item = Assert.IsType<ListBoxItem>(list.SelectedItem);
        Pump();
        Assert.True(item.Focus());
        Pump();
        Assert.Contains("profile", item.Classes);
        Assert.Contains("accent", Find<Button>(main, "Connect-" + profile.Id).Classes);
        Assert.DoesNotContain("accent", Find<Button>(main, "Connect").Classes);
        main.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.None, null);
        Pump();
        var menu = Find<Button>(main, "More").ContextMenu!;
        Assert.True(menu.IsOpen);
        Assert.Equal("Delete", AutomationProperties.GetAutomationId(menu.Items.OfType<MenuItem>().Last()));
        Select(menu, "DuplicateProfile");
        var editor = Assert.Single(main.OwnedWindows);
        Assert.Equal("Staging copy", Find<TextBox>(editor, "ProfileName").Text);
        Click(editor, "SaveProfile");
        Assert.Equal(2, d.Account.State.Forwards.Count);
        Assert.Contains(d.Account.State.Connections, p => p.Id == profile.Id && p.Name == "Staging");
        Assert.Contains(d.Account.State.Connections, p => p.Id != profile.Id && p.Name == "Staging copy");
        Find<TextBox>(main, "Host").Focus();
        Pump();
        Assert.Contains("accent", Find<Button>(main, "Connect").Classes);
        Assert.DoesNotContain("accent", Find<Button>(main, "Connect-" + profile.Id).Classes);
    }
}
