using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using static BoostSSH.Tests.WindowTests;

namespace BoostSSH.Tests;

public sealed class ConnectionEditTests
{
    private static string Id() => Guid.NewGuid().ToString();
    private static SyncedConnection Server() => new(Id(), "API", "api.invalid");

    [Fact]
    public void TestingADraftDoesNotRunOrDependOnTheSavedStartupContents()
    {
        var source = SyncState.CreateLocal();
        var startup = new SyncedSnippet(Id(), "Login", "pwd");
        var target = Server() with { SnippetId = startup.Id };
        source.Upsert(startup);
        source.Upsert(target);
        var changed = source.Copy();
        changed.Upsert(startup with { Content = "ls" });
        var guard = new EditGuard(source, changed);
        Assert.Throws<InvalidOperationException>(() => guard.Launch(target, testingDraft: false));
        guard.Launch(target, testingDraft: true);
    }

    [Fact]
    public void LaunchGuardChecksOnlyReviewedForwardsAndDetectsARemovedTarget()
    {
        var source = SyncState.CreateLocal();
        var target = Server();
        var rule = new SyncedForward(Id(), "Web", target.Id, "localhost", 12345, 8080);
        source.Upsert(target);
        source.Upsert(rule);
        var changed = source.Copy();
        var guard = new EditGuard(source, changed);
        guard.Launch(target, testingDraft: false);
        changed.Upsert(rule with { LocalPort = 11111 });
        Assert.Throws<InvalidOperationException>(() => guard.Launch(target, testingDraft: false));
        guard.Launch(target, testingDraft: true);
        changed.DeleteConnection(target.Id);
        Assert.Throws<InvalidOperationException>(() => guard.Launch(target, testingDraft: true));
        Assert.Throws<InvalidOperationException>(() => new EditGuard(changed, changed).Launch(target, testingDraft: false));
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, string id)
    {
        var button = Find<Button>(window, id);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static Window Edit(Desktop d, SyncedConnection profile)
    {
        Pump();
        Find<ListBox>(d.Main, "Connections").SelectedItem = Find<ListBoxItem>(d.Main, "Profile-" + profile.Id);
        Click(d.Main, "Edit");
        return Assert.Single(d.Main.OwnedWindows);
    }

    private static void ExpectConflict(Window editor, string subject, string reason = "changed")
    {
        Click(editor, "SaveProfile");
        DismissWarning(editor, subject, reason);
    }

    private static void DismissWarning(Window owner, string subject, string reason)
    {
        var warning = Assert.Single(owner.OwnedWindows);
        var message = string.Join(" ", warning.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Contains(subject, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(reason, message, StringComparison.OrdinalIgnoreCase);
        Click(warning, "OK");
        Assert.True(owner.IsVisible);
        Assert.Empty(owner.OwnedWindows);
    }

    [AvaloniaFact]
    public void IdenticalRefreshDoesNotInvalidateAnOpenEditor()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileHost").Text = "new.invalid";
        var before = d.Account.State;
        d.Account.Edit(_ => { });
        Assert.NotSame(before, d.Account.State);
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal(profile with { Host = "new.invalid" }, Assert.Single(d.Account.State.Connections));
    }

    [AvaloniaFact]
    public void SavingOneConnectionRetainsOtherEditsAndNewHostTrust()
    {
        using var d = new Desktop();
        var profile = Server();
        var other = new SyncedConnection(Id(), "Gateway", "old.invalid");
        var startup = new SyncedSnippet(Id(), "Status", "uptime");
        var trust = new SyncedHost(Id(), profile.Host, "ssh-ed25519", "fixture", "Yg==");
        d.Account.Edit(s => { s.Upsert(profile); s.Upsert(other); s.Upsert(startup); });
        var editor = Edit(d, profile);
        Find<ComboBox>(editor, "ProfileSnippet").SelectedIndex = 1;
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        var moved = other with { Host = "gateway.invalid" };
        d.Account.Edit(s =>
        {
            s.SetPreference("terminal:type", "linux");
            s.Upsert(trust);
            s.Upsert(moved);
            s.Upsert(startup with { Count = 1 });
        });
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        var state = d.Account.State;
        Assert.Equal("linux", state.GetPreference("terminal:type"));
        Assert.Equal(trust, Assert.Single(state.Hosts));
        Assert.Equal(2, state.Connections.Count);
        Assert.Contains(moved, state.Connections);
        Assert.Contains(profile with { Name = "Staging", SnippetId = startup.Id }, state.Connections);
        Assert.Equal(startup with { Count = 1 }, Assert.Single(state.Snippets));
    }

    [AvaloniaFact]
    public void NewConnectionUsesMatchingGroupCreatedWhileTyping()
    {
        using var d = new Desktop();
        Click(d.Main, "NewProfile");
        var editor = Assert.Single(d.Main.OwnedWindows);
        Find<TextBox>(editor, "ProfileHost").Text = "new.invalid";
        Find<TextBox>(editor, "Group").Text = "operations";
        var group = new SyncedGroup(Id(), "Operations");
        d.Account.Edit(s => s.Upsert(group));
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal(group, Assert.Single(d.Account.State.Groups));
        var saved = Assert.Single(d.Account.State.Connections);
        Assert.Equal("new.invalid", saved.Host);
        Assert.Equal(group.Id, saved.GroupId);
    }

    [AvaloniaFact]
    public async Task EditorLoadsLatestSavedDetailsEvenIfTheLauncherRowIsStale()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        var latest = profile with { Host = "latest.invalid" };
        d.Account.Edit(s => s.Upsert(latest));
        var task = Editors.Profile(d.Main, d.Account, profile);
        Pump();
        var dialog = Assert.Single(d.Main.OwnedWindows);
        Assert.Equal(latest.Host, Find<TextBox>(dialog, "ProfileHost").Text);
        Click(dialog, "SaveProfile");
        await task;
        Assert.Equal(latest, Assert.Single(d.Account.State.Connections));

        d.Account.Edit(s => s.DeleteConnection(profile.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Editors.Profile(d.Main, d.Account, profile));
        Assert.Empty(d.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public void IdenticallyNamedGroupsDoNotSilentlyReassignConnections()
    {
        using var d = new Desktop();
        var a = new SyncedGroup(Id(), "Ops");
        var b = new SyncedGroup(Id(), "Ops");
        d.Account.Edit(s => { s.Upsert(a); s.Upsert(b); });
        var profile = Server() with { GroupId = d.Account.State.Groups.Last().Id };
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal(profile with { Name = "Staging" }, Assert.Single(d.Account.State.Connections));

        Click(d.Main, "NewProfile");
        editor = Assert.Single(d.Main.OwnedWindows);
        Find<TextBox>(editor, "ProfileHost").Text = "new.invalid";
        Find<TextBox>(editor, "Group").Text = "Ops";
        ExpectConflict(editor, "group", "more than one");
        Click(editor, "Cancel");
    }

    [AvaloniaFact]
    public void SaveQuickStillCreatesAConnectionAfterARefresh()
    {
        using var d = new Desktop();
        Find<TextBox>(d.Main, "Host").Text = "sam@quick.invalid:2222";
        Pump();
        Click(d.Main, "SaveQuick");
        var editor = Assert.Single(d.Main.OwnedWindows);
        d.Account.Edit(s => s.SetPreference("terminal:type", "linux"));
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        var saved = Assert.Single(d.Account.State.Connections);
        Assert.Equal("quick.invalid", saved.Host);
        Assert.Equal("sam", saved.Username);
        Assert.Equal(2222, saved.Port);
        Assert.Equal("linux", d.Account.State.GetPreference("terminal:type"));
    }

    [AvaloniaFact]
    public void ConcurrentHostEditProtectsTheOriginalAndLetsTheUserSaveTheirDraftAsACopy()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileHost").Text = "draft.invalid";
        Find<TextBox>(editor, "ProfileName").Text = "My draft";
        var moved = profile with { Host = "moved.invalid" };
        d.Account.Edit(s => s.Upsert(moved));
        ExpectConflict(editor, "connection");
        Assert.Equal(moved, Assert.Single(d.Account.State.Connections));
        Assert.Equal("draft.invalid", Find<TextBox>(editor, "ProfileHost").Text);
        Assert.Equal("My draft", Find<TextBox>(editor, "ProfileName").Text);

        Click(editor, "Duplicate");
        Assert.Empty(d.Main.OwnedWindows);
        var saved = d.Account.State.Connections;
        Assert.Contains(moved, saved);
        var copy = Assert.Single(saved, c => c.Id != profile.Id);
        Assert.Equal("draft.invalid", copy.Host);
        Assert.Equal("My draft", copy.Name);
    }

    [AvaloniaFact]
    public void SavingDoesNotResurrectADeletedConnection()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "My draft";
        Find<TextBox>(editor, "Group").Text = "Draft group";
        d.Account.Edit(s => s.DeleteConnection(profile.Id));
        ExpectConflict(editor, "connection", "removed");
        Assert.Empty(d.Account.State.Connections);
        Assert.Empty(d.Account.State.Groups);
        Assert.Equal("My draft", Find<TextBox>(editor, "ProfileName").Text);
        Assert.Equal("Draft group", Find<TextBox>(editor, "Group").Text);
        Click(editor, "Cancel");
    }

    [AvaloniaFact]
    public void SelectedIdentityWithChangedCredentialsRequiresReviewEvenWhenUsernameMatches()
    {
        using var d = new Desktop();
        var identity = new SyncedIdentity(Id(), "Developer", "sam", "fixture");
        var profile = Server();
        d.Account.Edit(s => { s.Upsert(identity); s.Upsert(profile); });
        var editor = Edit(d, profile);
        Find<ComboBox>(editor, "ProfileIdentity").SelectedIndex = 1;
        var updated = identity with { Password = "replacement" };
        d.Account.Edit(s => s.Upsert(updated));
        ExpectConflict(editor, "identity");
        Assert.Equal(profile, Assert.Single(d.Account.State.Connections));
        Assert.Equal(updated, Assert.Single(d.Account.State.Identities));
        Assert.Equal(1, Find<ComboBox>(editor, "ProfileIdentity").SelectedIndex);
        Click(editor, "Cancel");
    }

    [Fact]
    public void ChangingVaultOrClearingANewSecondaryLoginNeedsReview()
    {
        var original = SyncState.CreateLocal();
        var primary = new SyncedIdentity(Id(), "Primary", "sam");
        var secondary = new SyncedIdentity(Id(), "Secondary", "alex");
        original.Upsert(primary);
        original.Upsert(secondary);
        var profile = Server() with { IdentityId = primary.Id, Username = primary.Username };
        original.Upsert(profile);
        var latest = original.Copy();
        var link = Id();
        latest.Snapshot.Write("ConnectionIdentity:" + link,
            new(link, 1, new() { ["connection"] = profile.Id, ["identity"] = secondary.Id }), latest.Data.Device);
        Assert.Equal(profile, Assert.Single(latest.Connections));
        var guard = new EditGuard(original, latest);
        guard.Connection(profile with { Name = "Renamed" }, false);
        var cleared = profile with { IdentityId = null, Username = "" };
        Assert.Throws<InvalidOperationException>(() => guard.Connection(cleared, false));
        Assert.Throws<InvalidOperationException>(() =>
            new EditGuard(original, SyncState.CreateLocal()).Connection(cleared, true));
    }

    [Fact]
    public void InheritedStartupOnlyConflictsWhenTheCommandsChange()
    {
        var original = SyncState.CreateLocal();
        var startup = new SyncedSnippet(Id(), "Status", "uptime");
        original.Upsert(startup);
        var login = new SyncedIdentity(Id(), "Developer", "sam", SnippetId: startup.Id);
        original.Upsert(login);
        var draft = Server() with { IdentityId = login.Id, Username = login.Username };
        var latest = original.Copy();
        latest.Upsert(startup with { Count = 12 });
        var guard = new EditGuard(original, latest);
        guard.Connection(draft, false);
        latest.Upsert(startup with { Content = "hostname" });
        Assert.Throws<InvalidOperationException>(() => guard.Connection(draft, false));
    }

    [AvaloniaFact]
    public void ChangedGroupSnippetAndJumpHostOnlyBlockSaveWhileSelected()
    {
        using var d = new Desktop();
        var profile = Server();
        var group = new SyncedGroup(Id(), "Operations");
        var snippet = new SyncedSnippet(Id(), "Status", "uptime");
        var jump = new SyncedConnection(Id(), "Gateway", "gateway.invalid");
        d.Account.Edit(s => { s.Upsert(group); s.Upsert(snippet); s.Upsert(jump); s.Upsert(profile); });
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        Find<TextBox>(editor, "Group").Text = group.Name;
        d.Account.Edit(s => s.Upsert(group with { Name = "Operations East" }));
        ExpectConflict(editor, "group");
        Find<TextBox>(editor, "Group").Text = "";

        Find<ComboBox>(editor, "ProfileSnippet").SelectedIndex = 1;
        d.Account.Edit(s => s.Upsert(snippet with { Content = "hostname" }));
        ExpectConflict(editor, "snippet");
        Find<ComboBox>(editor, "ProfileSnippet").SelectedIndex = 0;

        Find<ComboBox>(editor, "Jump").SelectedIndex = 1;
        var moved = jump with { Host = "new.invalid" };
        d.Account.Edit(s => s.Upsert(moved));
        ExpectConflict(editor, "jump host");
        Assert.Contains(profile, d.Account.State.Connections);
        Find<ComboBox>(editor, "Jump").SelectedIndex = 0;
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Contains(profile with { Name = "Staging" }, d.Account.State.Connections);
        Assert.Contains(moved, d.Account.State.Connections);
    }

    [AvaloniaFact]
    public void ConflictingForwardEditsKeepTheLocalDraftAndLatestSavedRuleSeparate()
    {
        using var d = new Desktop();
        var profile = Server();
        var rule = new SyncedForward(Id(), "Metrics", profile.Id, "metrics.invalid", 8080, 9000);
        d.Account.Edit(s => { s.Upsert(profile); s.Upsert(rule); });
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        Window SelectRule()
        {
            Click(editor, "SavedPorts");
            var dialog = Assert.Single(editor.OwnedWindows);
            Find<ListBox>(dialog, "PortRules").SelectedIndex = 0;
            return dialog;
        }
        var ports = SelectRule();
        Find<TextBox>(ports, "PortNumber").Text = "8081";
        Click(ports, "ApplyPort");
        Click(ports, "Done");
        var updated = rule with { LocalPort = 8082 };
        d.Account.Edit(s => s.Upsert(updated));
        ExpectConflict(editor, "local forwards");
        Assert.Equal(updated, Assert.Single(d.Account.State.Forwards));
        Assert.Equal(profile, Assert.Single(d.Account.State.Connections));
        ports = SelectRule();
        Assert.Equal("8081", Find<TextBox>(ports, "PortNumber").Text);
        Click(ports, "Done");
        Click(editor, "Cancel");
    }

    [AvaloniaFact]
    public void RenamingDoesNotOverwriteAnExternallyChangedIconOrLocalForward()
    {
        using var d = new Desktop();
        var profile = Server();
        var forward = new SyncedForward(Id(), "Metrics", profile.Id, "metrics.invalid", 8080, 9000);
        d.Account.Edit(s => { s.Upsert(profile); s.Upsert(forward); });
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        var updated = forward with { RemotePort = 9001, AutoStart = true };
        var icon = new ConnectionIcon("cloud");
        d.Account.Edit(s => { s.Upsert(updated); icon.Save(s, profile.Id); });
        Click(editor, "SaveProfile");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal(profile with { Name = "Staging" }, Assert.Single(d.Account.State.Connections));
        Assert.Equal(updated, Assert.Single(d.Account.State.Forwards));
        Assert.Equal(icon, ConnectionIcon.Read(d.Account.State, profile.Id));
    }

    [AvaloniaFact]
    public void DivergentIconEditsKeepTheDraftAndRejectTheWholeSave()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Staging";
        Click(editor, "EditConnectionIcon");
        var picker = Assert.Single(editor.OwnedWindows);
        Click(picker, "IconDatabase");
        Click(picker, "SaveIcon");
        var icon = new ConnectionIcon("cloud");
        d.Account.Edit(s => icon.Save(s, profile.Id));
        ExpectConflict(editor, "icon");
        Assert.Equal(icon, ConnectionIcon.Read(d.Account.State, profile.Id));
        Assert.Equal(profile, Assert.Single(d.Account.State.Connections));
        Assert.Equal("Staging", Find<TextBox>(editor, "ProfileName").Text);
        Assert.Equal("Database", AutomationProperties.GetName(Find<Grid>(editor, "ConnectionIconPreview")));
        Click(editor, "Cancel");
    }

    [AvaloniaFact]
    public void StandaloneIconPickerAcceptsUnrelatedEditsButProtectsChangedOrRemovedIcons()
    {
        using var d = new Desktop();
        var profile = Server();
        d.Account.Edit(s => s.Upsert(profile));
        Window ChooseIcon(string button)
        {
            Find<ListBox>(d.Main, "Connections").SelectedIndex = 0;
            Pump();
            LauncherMenuTests.Choose(d.Main, "More", "ConnectionIcon");
            var picker = Assert.Single(d.Main.OwnedWindows);
            Click(picker, button);
            return picker;
        }

        var picker = ChooseIcon("IconCloud");
        d.Account.Edit(s => s.Upsert(profile with { Name = "Staging" }));
        Click(picker, "SaveIcon");
        Assert.Empty(d.Main.OwnedWindows);
        Assert.Equal("Staging", Assert.Single(d.Account.State.Connections).Name);
        Assert.Equal(new ConnectionIcon("cloud"), ConnectionIcon.Read(d.Account.State, profile.Id));

        picker = ChooseIcon("IconDatabase");
        var latest = new ConnectionIcon("folder");
        d.Account.Edit(s => latest.Save(s, profile.Id));
        Click(picker, "SaveIcon");
        DismissWarning(d.Main, "icon", "changed");
        Assert.Equal(latest, ConnectionIcon.Read(d.Account.State, profile.Id));

        picker = ChooseIcon("IconDatabase");
        d.Account.Edit(s => s.DeleteConnection(profile.Id));
        Click(picker, "SaveIcon");
        DismissWarning(d.Main, "connection", "removed");
        Assert.Null(d.Account.State.GetPreference(SyncState.ConnectionIconKey(profile.Id)));
    }

    [AvaloniaFact]
    public void SwitchingProtocolsPreservesCustomPortsForEachTransport()
    {
        using var d = new Desktop();
        var profile = Server() with { Port = 2200 };
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        var protocol = Find<ComboBox>(editor, "ProfileProtocol");
        var port = Find<TextBox>(editor, "Port");
        protocol.SelectedIndex = 3;
        Assert.Equal("2200", port.Text);
        port.Text = "2201";
        protocol.SelectedIndex = 1;
        Assert.Equal("23", port.Text);
        port.Text = "2323";
        protocol.SelectedIndex = 2;
        protocol.SelectedIndex = 1;
        Assert.Equal("2323", port.Text);
        protocol.SelectedIndex = 0;
        Assert.Equal("2201", port.Text);
        Click(editor, "SaveProfile");
        Assert.Equal(profile with { Port = 2201 }, Assert.Single(d.Account.State.Connections));
    }

    [AvaloniaFact]
    public void SavingAQuickTelnetEndpointPreservesItsUsername()
    {
        using var d = new Desktop();
        Find<ComboBox>(d.Main, "Protocol").SelectedIndex = 1;
        Find<TextBox>(d.Main, "Host").Text = "sam@console.invalid:2323";
        Pump();
        Click(d.Main, "SaveQuick");
        Click(Assert.Single(d.Main.OwnedWindows), "SaveProfile");
        var saved = Assert.Single(d.Account.State.Connections);
        Assert.Equal("sam", saved.Username);
        Assert.Equal(2323, saved.Port);
        Assert.Equal("telnet", saved.Protocol);
    }

    [AvaloniaFact]
    public void RenamingTelnetPreservesItsLinkedIdentityButAnExplicitNewUserReplacesIt()
    {
        using var d = new Desktop();
        var login = new SyncedIdentity(Id(), "Console", "sam");
        var profile = new SyncedConnection(Id(), "Serial", "console.invalid", 23, "sam", "telnet", login.Id);
        d.Account.Edit(s => { s.Upsert(login); s.Upsert(profile); });
        var editor = Edit(d, profile);
        Find<TextBox>(editor, "ProfileName").Text = "Switch";
        Click(editor, "SaveProfile");
        var saved = Assert.Single(d.Account.State.Connections);
        Assert.Equal(profile with { Name = "Switch" }, saved);
        Assert.Single(d.Account.State.Identities);
        editor = Edit(d, saved);
        Find<TextBox>(editor, "ProfileHost").Text = "alex@console.invalid";
        Click(editor, "SaveProfile");
        var changed = Assert.Single(d.Account.State.Connections);
        Assert.Equal("alex", changed.Username);
        Assert.NotEqual(login.Id, changed.IdentityId);

        editor = Edit(d, changed);
        Find<TextBox>(editor, "ProfileHost").Text = "other.invalid";
        Click(editor, "SaveProfile");
        var moved = Assert.Single(d.Account.State.Connections);
        Assert.Empty(moved.Username);
        Assert.Null(moved.IdentityId);
    }

    [AvaloniaFact]
    public void SwitchingAnImportedLocalShellToSshUsesTheNetworkDefault()
    {
        using var d = new Desktop();
        var profile = new SyncedConnection(Id(), "Shell", "bash", 0, Protocol: "local");
        d.Account.Edit(s => s.Upsert(profile));
        var editor = Edit(d, profile);
        Find<ComboBox>(editor, "ProfileProtocol").SelectedIndex = 0;
        Assert.Equal("22", Find<TextBox>(editor, "Port").Text);
        Click(editor, "Cancel");
    }
}
