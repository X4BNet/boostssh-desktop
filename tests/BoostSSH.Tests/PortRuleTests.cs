using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using static BoostSSH.Tests.WindowTests;

namespace BoostSSH.Tests;

public sealed class PortRuleTests
{
    private static T Get<T>(Window w, string name) where T : Control =>
        w.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == name);

    private static void Press(Window w, string id)
    {
        Get<Button>(w,id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static string Id() => Guid.NewGuid().ToString();

    private static (Window Editor, Window Rules) EditForwards(Desktop d, SyncedConnection profile, params SyncedForward[] rules)
    {
        d.Account.Edit(state =>
        {
            state.Upsert(profile);
            foreach (var rule in rules) state.Upsert(rule);
        });
        Get<ListBox>(d.Main, "Connections").SelectedIndex = 0;
        Press(d.Main, "Edit");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Press(editor, "SavedPorts");
        return (editor, Assert.Single(editor.OwnedWindows));
    }

    [AvaloniaFact]
    public void EditingOneRulePreservesConcurrentChangesToOtherRules()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "App", "app.test");
        var metrics = new SyncedForward(Id(), "Metrics", profile.Id, "metrics.test", 8080, 9000);
        var admin = new SyncedForward(Id(), "Admin", profile.Id, "admin.test", 8081, 9001);
        var retired = new SyncedForward(Id(), "Old", profile.Id, "old.test", 8082, 9002);
        var (editor, rules) = EditForwards(d, profile, metrics, admin, retired);
        Get<ListBox>(rules, "PortRules").SelectedIndex = d.Account.State.Forwards.ToList().IndexOf(metrics);
        Get<TextBox>(rules, "PortNumber").Text = "8083";
        Press(rules, "ApplyPort");
        Press(rules, "Done");

        var changed = admin with { Host = "new-admin.test", AutoStart = true };
        var added = new SyncedForward(Id(), "New", profile.Id, "new.test", 8084, 9004);
        var other = new SyncedConnection(Id(), "Other", "other.test");
        var separate = metrics with { Id = Id(), ConnectionId = other.Id, LocalPort = 8083 };
        var nonLocal = metrics with { Id = Id(), Mode = 1, LocalPort = 8083 };
        d.Account.Edit(s =>
        {
            s.Upsert(changed);
            s.DeleteForward(retired.Id);
            s.Upsert(added);
            s.Upsert(other);
            s.Upsert(separate);
            s.Upsert(nonLocal);
        });
        Press(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        var expected = new[] { metrics with { LocalPort = 8083 }, changed, added, separate, nonLocal };
        Assert.Equal(expected.OrderBy(f => f.Id), d.Account.State.Forwards.OrderBy(f => f.Id));
    }

    [AvaloniaFact]
    public void ConcurrentPortClaimRejectsWholeSaveAndDraftCanReuseItsOwnReleasedPort()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "App", "app.test");
        var old = new SyncedForward(Id(), "Old", profile.Id, "old.test", 8080, 9000);
        var (editor, rules) = EditForwards(d, profile, old);
        Get<ListBox>(rules, "PortRules").SelectedIndex = 0;
        Press(rules, "DeletePort");
        Get<TextBox>(rules, "PortLabel").Text = "Replacement";
        Get<TextBox>(rules, "PortNumber").Text = "8081";
        Get<TextBox>(rules, "PortDestination").Text = "replacement.test:9001";
        Press(rules, "ApplyPort");
        Press(rules, "Done");
        Get<TextBox>(editor, "ProfileName").Text = "Renamed";
        var claimed = new SyncedForward(Id(), "Admin", profile.Id, "admin.test", 8081, 9002);
        d.Account.Edit(s => s.Upsert(claimed));
        Press(editor, "SaveProfile");
        var warning = Assert.Single(editor.OwnedWindows);
        Assert.Contains(warning.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("8081") == true);
        Press(warning, "OK");
        Assert.Equal(profile, Assert.Single(d.Account.State.Connections));
        Assert.Contains(old, d.Account.State.Forwards);
        Assert.Contains(claimed, d.Account.State.Forwards);

        Press(editor, "SavedPorts");
        rules = Assert.Single(editor.OwnedWindows);
        Get<ListBox>(rules, "PortRules").SelectedIndex = 0;
        Assert.Equal("Replacement", Get<TextBox>(rules, "PortLabel").Text);
        Get<TextBox>(rules, "PortNumber").Text = "8080";
        Press(rules, "ApplyPort");
        Press(rules, "Done");
        Press(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal("Renamed", Assert.Single(d.Account.State.Connections).Name);
        Assert.Equal(2, d.Account.State.Forwards.Count);
        Assert.Contains(claimed, d.Account.State.Forwards);
        Assert.Contains(d.Account.State.Forwards, f => f.Id != old.Id && f.LocalPort == 8080 && f.Host == "replacement.test");
    }

    [AvaloniaFact]
    public void RemovingARuleCannotDeleteItsNewerVersion()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "App", "app.test");
        var original = new SyncedForward(Id(), "Metrics", profile.Id, "metrics.test", 8080, 9000);
        var (editor, rules) = EditForwards(d, profile, original);
        Get<ListBox>(rules, "PortRules").SelectedIndex = 0;
        Press(rules, "DeletePort");
        Press(rules, "Done");
        var changed = original with { RemotePort = 9001 };
        d.Account.Edit(s => s.Upsert(changed));
        Press(editor, "SaveProfile");
        Press(Assert.Single(editor.OwnedWindows), "OK");
        Assert.True(editor.IsVisible);
        Assert.Equal(changed, Assert.Single(d.Account.State.Forwards));
        Press(editor, "Cancel");
    }

    [AvaloniaFact]
    public async Task DraftEditsAreAtomicAndOnlyReviewedPortsReachTheWorker()
    {
        using var d = new Desktop();
        Press(d.Main,"NewProfile");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Get<TextBox>(editor,"ProfileName").Text = "App";
        Get<TextBox>(editor,"ProfileHost").Text = "alice@server.test";
        Press(editor,"SavedPorts");
        var ports = Assert.Single(editor.OwnedWindows);
        var error = Get<TextBlock>(ports,"PortError");
        Assert.Contains("danger", error.Classes);
        Assert.Contains("danger", Get<Button>(ports,"DeletePort").Classes);
        Assert.True(Get<Button>(ports,"Done").IsCancel);
        foreach (var (id, label) in new[] { ("PortLabel", "Name"), ("PortNumber", "Local port"), ("PortDestination", "Destination") })
            Assert.Equal(label, Assert.IsType<TextBlock>(AutomationProperties.GetLabeledBy(Get<TextBox>(ports,id))).Text);
        void Invalid(string contains)
        {
            Press(ports,"ApplyPort");
            Assert.True(error.IsVisible);
            Assert.Contains(contains,error.Text);
        }
        Invalid("name");
        Get<TextBox>(ports,"PortLabel").Text = "Metrics";
        Invalid("local port");
        Get<TextBox>(ports,"PortNumber").Text = "8080";
        Get<TextBox>(ports,"PortDestination").Text = "user@server:123";
        Invalid("only a host");
        Get<TextBox>(ports,"PortDestination").Text = "[::1]:9000";
        Get<CheckBox>(ports,"AutoStart").IsChecked = true;
        Press(ports,"ApplyPort");
        Assert.False(error.IsVisible);
        Get<TextBox>(ports,"PortLabel").Text = "Admin";
        Get<TextBox>(ports,"PortNumber").Text = "8080";
        Invalid("already uses");
        Get<TextBox>(ports,"PortNumber").Text = "8081";
        Get<TextBox>(ports,"PortDestination").Text = "localhost:1000";
        Press(ports,"ApplyPort");
        Get<ListBox>(ports,"PortRules").SelectedIndex = 0;
        Assert.Equal("[::1]:9000", Get<TextBox>(ports,"PortDestination").Text);
        Get<TextBox>(ports,"PortDestination").Text = "metrics:9000";
        Press(ports,"ApplyPort");
        Press(ports,"Done");
        Assert.Empty(d.Account.State.Forwards);
        Press(editor,"SaveProfile");
        var saved = d.Account.State.Forwards;
        Assert.Equal(2, saved.Count);
        var chosen = saved.Single(f => f.AutoStart);
        Assert.Equal("metrics",chosen.Host);
        Get<ListBox>(d.Main,"Connections").SelectedIndex = 0;
        Press(d.Main,"Connect-" + chosen.ConnectionId);
        var review = Assert.Single(d.Main.OwnedWindows);
        Assert.True(Get<CheckBox>(review,"Use-"+chosen.Id).IsChecked);
        Assert.True(Get<Button>(review,"Cancel").IsCancel);
        Press(review,"Cancel");
        Press(d.Main,"Connect-" + chosen.ConnectionId);
        Press(Assert.Single(d.Main.OwnedWindows),"OpenPorts");
        var request = await d.Read(Op.Open);
        Assert.Equal(new ForwardTarget(8080,"metrics",9000), Assert.Single(request.Start!.Forwards!));

        Press(d.Main,"Edit");
        editor = Assert.Single(d.Main.OwnedWindows);
        Press(editor,"SavedPorts");
        ports = Assert.Single(editor.OwnedWindows);
        Get<ListBox>(ports,"PortRules").SelectedIndex = 0;
        Press(ports,"NewPort");
        Get<ListBox>(ports,"PortRules").SelectedIndex = 1;
        Press(ports,"DeletePort");
        Press(ports,"Done");
        Press(editor,"SaveProfile");
        var remaining = Assert.Single(d.Account.State.Forwards);

        Get<ListBox>(d.Main,"Connections").SelectedIndex = 0;
        Press(d.Main,"Edit");
        Press(Assert.Single(d.Main.OwnedWindows),"Duplicate");
        Assert.Equal(2,d.Account.State.Forwards.Count);
        Assert.Single(d.Account.State.Forwards, f => f.ConnectionId != remaining.ConnectionId && f.Id != remaining.Id);
    }

    [AvaloniaFact]
    public void ClosingWithUnappliedEditsOffersApplyDiscardOrCancelAndValidatesBeforeClosing()
    {
        using var d = new Desktop();
        Press(d.Main, "NewProfile");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Get<TextBox>(editor, "ProfileName").Text = "Example";
        Get<TextBox>(editor, "ProfileHost").Text = "example.test";
        Window EditRules()
        {
            Press(editor, "SavedPorts");
            return Assert.Single(editor.OwnedWindows);
        }

        var ports = EditRules();
        Get<TextBox>(ports, "PortLabel").Text = "Metrics";
        Press(ports, "Done");
        Press(Assert.Single(ports.OwnedWindows), "Cancel");
        Assert.Equal("Metrics", Get<TextBox>(ports, "PortLabel").Text);
        Press(ports, "Done");
        Press(Assert.Single(ports.OwnedWindows), "Add");
        Assert.True(Get<TextBlock>(ports, "PortError").IsVisible);
        Get<TextBox>(ports, "PortNumber").Text = "8080";
        Get<TextBox>(ports, "PortDestination").Text = "metrics.test:9000";
        Press(ports, "Done");
        Press(Assert.Single(ports.OwnedWindows), "Add");
        Assert.Empty(editor.OwnedWindows);
        Assert.Empty(d.Account.State.Forwards);

        ports = EditRules();
        Get<ListBox>(ports, "PortRules").SelectedIndex = 0;
        Get<TextBox>(ports, "PortDestination").Text = "ignored.test:9000";
        ports.Close();
        Dispatcher.UIThread.RunJobs();
        Press(Assert.Single(ports.OwnedWindows), "Discard");
        Assert.Empty(editor.OwnedWindows);

        ports = EditRules();
        Get<ListBox>(ports, "PortRules").SelectedIndex = 0;
        Assert.Equal("metrics.test:9000", Get<TextBox>(ports, "PortDestination").Text);
        Get<CheckBox>(ports, "AutoStart").IsChecked = true;
        Press(ports, "Done");
        Press(Assert.Single(ports.OwnedWindows), "Update");
        Assert.Empty(editor.OwnedWindows);
        Assert.Empty(d.Account.State.Forwards);
        Press(editor, "SaveProfile");
        var rule = Assert.Single(d.Account.State.Forwards);
        Assert.True(rule.AutoStart);
        Assert.Equal("metrics.test", rule.Host);
    }

    [AvaloniaFact]
    public async Task UnsupportedAndUnrelatedRulesStayOutOfReview()
    {
        using var d = new Desktop();
        string id = Guid.NewGuid().ToString();
        var p = new SyncedConnection(id,"app","app.test");
        d.Account.Edit(s =>
        {
            s.Upsert(p);
            s.Upsert(new SyncedForward(Guid.NewGuid().ToString(),"other",id,"db",1200,1200,1));
        });
        Assert.Empty((await SavedForwards.Review(d.Main,p,d.Account.State))!);
        d.Account.Edit(s => s.Upsert(new SyncedForward(Guid.NewGuid().ToString(),"local",id,"db",1500,1400)));
        Assert.Empty((await SavedForwards.Review(d.Main,p with { Protocol = "mosh" },d.Account.State))!);
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public void SwitchingRulesProtectsUnappliedChangesAndKeepsTheOriginalTarget()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "App", "app.test");
        var first = new SyncedForward(Id(), "Metrics", profile.Id, "metrics.test", 8080, 9000);
        var second = new SyncedForward(Id(), "Admin", profile.Id, "admin.test", 8081, 9001);
        var (editor, rules) = EditForwards(d, profile, first, second);
        var list = Get<ListBox>(rules, "PortRules");
        var label = Get<TextBox>(rules, "PortLabel");
        var port = Get<TextBox>(rules, "PortNumber");
        int original = d.Account.State.Forwards.ToList().IndexOf(first);
        int next = 1 - original;
        void Choose(string action)
        {
            Dispatcher.UIThread.RunJobs();
            Press(Assert.Single(rules.OwnedWindows), action);
        }

        list.SelectedIndex = original;
        label.Text = "Changed";
        list.SelectedIndex = next;
        Choose("Cancel");
        Assert.Equal(original, list.SelectedIndex);
        Assert.Equal("Changed", label.Text);
        port.Text = "8081";
        Press(rules, "NewPort");
        Choose("Update");
        Assert.True(Get<TextBlock>(rules, "PortError").IsVisible);
        Assert.Equal(original, list.SelectedIndex);
        port.Text = "8082";
        list.SelectedIndex = next;
        Choose("Update");
        Assert.Equal(next, list.SelectedIndex);
        Assert.Equal("Admin", label.Text);
        label.Text = "Discard me";
        Press(rules, "NewPort");
        Choose("Discard");
        Assert.Equal(-1, list.SelectedIndex);
        Assert.True(string.IsNullOrEmpty(label.Text));

        label.Text = "New";
        port.Text = "8083";
        Get<TextBox>(rules, "PortDestination").Text = "new.test:9003";
        list.SelectedIndex = original;
        Choose("Add");
        Assert.Equal("Changed", label.Text);
        Assert.Equal(3, list.ItemCount);
        Press(rules, "Done");
        Assert.Contains(first, d.Account.State.Forwards);
        Press(editor, "SaveProfile");
        Assert.Contains(first with { Name = "Changed", LocalPort = 8082 }, d.Account.State.Forwards);
        Assert.Contains(second, d.Account.State.Forwards);
        Assert.Contains(d.Account.State.Forwards, f => f.Name == "New" && f.LocalPort == 8083);
    }
}
