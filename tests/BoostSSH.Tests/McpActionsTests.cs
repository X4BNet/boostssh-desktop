using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;

namespace BoostSSH.Tests;

public sealed class McpActionsTests
{
    private sealed class Fixture : IDisposable
    {
        internal readonly WindowTests.Desktop Desktop = new();
        internal readonly McpClientSession Client = new("Approved app");
        internal readonly SyncedConnection Target = new(Guid.NewGuid().ToString(), "Internal", "secret.invalid", Username: "admin");
        internal McpAssistant Assistant => Desktop.App.Assistant;
        internal Launcher Main => Desktop.Main;

        internal Fixture()
        {
            Desktop.Account.Edit(s => s.Upsert(Target));
            Target = Desktop.Account.State.Connections.Single();
            Assistant.Apply(new(true, McpAccess.Prompt, [], [new(Target.Id, "Staging")]));
            Assistant.Add(Client);
        }

        public void Dispose()
        {
            Assistant.Dispose();
            Desktop.Dispose();
        }

        internal Task<McpReply> Call(McpRequest request) => Assistant.Actions.Execute(Client, request, Client.Closed);
        internal async Task<McpItem> Find() => Assert.Single((await Call(new("boostssh_find"))).Items!);
        internal async Task<McpItem> Status() => Assert.Single((await Call(new("boostssh_status"))).Items!);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Dialog(Window owner)
    {
        Pump();
        return Assert.Single(owner.OwnedWindows);
    }

    private static T Get<T>(Window w, string id) where T : Control =>
        w.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static void Click(Window w, string id)
    {
        var button = Get<Button>(w, id);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    [AvaloniaFact]
    public async Task DiscoveryFiltersCurrentSshAliasesAndNeverReturnsVaultDetails()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var shell = Guid.NewGuid().ToString();
        d.Account.Edit(s =>
        {
            s.Upsert(new SyncedConnection(Guid.NewGuid().ToString(), "Production", "internal.invalid"));
            s.Upsert(new SyncedConnection(shell, "Secret", "pwsh", Protocol: "local"));
        });
        f.Assistant.Apply(new(true, McpAccess.Prompt, [],
            [new(f.Target.Id, "Staging"), new(Guid.NewGuid().ToString(), "Deleted"), new(shell, "Local")]));
        using var a = new McpClientSession("A");
        using var b = new McpClientSession("B");
        Task<McpReply> Ask(McpClientSession client, McpRequest request) =>
            f.Assistant.Actions.Execute(client, request, client.Closed);
        var item = Assert.Single((await Ask(a, new("boostssh_find", Query: "TAG"))).Items!);
        Assert.Equal(new(item.Id, "Staging", "connection"), item);
        Assert.NotEqual(f.Target.Id, item.Id);
        Assert.Empty((await Ask(a, new("boostssh_find", Query: "secret"))).Items!);
        Assert.NotEqual(item.Id, Assert.Single((await Ask(b, new("boostssh_find"))).Items!).Id);
        Assert.Equal("unavailable", (await Ask(b, new("boostssh_open", item.Id))).State);
        Assert.Equal("unavailable", (await Ask(a, new("boostssh_open", f.Target.Id))).State);
        Assert.Equal("invalid_arguments", (await Ask(a, new("boostssh_open", Text: "other"))).State);
        Assert.Equal("invalid_arguments", (await Ask(a, new("boostssh_propose", Kind: "snippet", Name: "A"))).State);
        d.Account.Edit(s => s.DeleteConnection(f.Target.Id));
        Assert.Equal("unavailable", (await Ask(a, new("boostssh_open", item.Id))).State);
        Assert.Empty(f.Main.OwnedWindows);
        f.Assistant.Apply(McpSettings.Off);
        Assert.Equal("unavailable", (await Ask(a, new("boostssh_status"))).State);
    }

    [AvaloniaFact]
    public async Task OpeningRequiresReviewOfTheDestinationAndExistingStartupActions()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        d.Account.Edit(s =>
        {
            var snippet = Guid.NewGuid().ToString();
            s.Upsert(new SyncedSnippet(snippet, "Login", "example"));
            s.Upsert(f.Target with { SnippetId = snippet });
            s.Upsert(new SyncedForward(Guid.NewGuid().ToString(), "Web", f.Target.Id, "app.invalid", 8080, 80));
        });
        var request = new McpRequest("boostssh_open", (await f.Find()).Id);
        var rejected = f.Call(request);
        var prompt = Dialog(f.Main);
        Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(),
            t => t.Text?.Contains("ssh://admin@secret.invalid") == true);
        Assert.Equal("busy", (await f.Call(request)).State);
        Click(prompt, "Cancel");
        Assert.Equal("declined", (await rejected).State);
        Assert.Empty(d.App.PendingSessions);
        var opening = f.Call(request);
        Click(Dialog(f.Main), "Connect");
        Click(Dialog(f.Main), "Run");
        Click(Dialog(f.Main), "OpenPorts");
        var sent = await d.Read(Op.Open);
        Assert.Equal("secret.invalid", sent.Start!.Host);
        Assert.Equal("example", sent.Start.Startup);
        var result = await opening;
        Assert.Equal("connecting", result.State);
        var waiting = await f.Status();
        Assert.Equal(waiting, Assert.Single(result.Items!));
        Assert.Equal("connecting", waiting.State);
        Assert.Equal("unavailable", (await f.Call(new("boostssh_focus", waiting.Id))).State);
        d.App.Dispatch(Supervisor.SessionHeader(sent));
        var terminal = Assert.Single(d.App.Windows.Values.Single().LiveSessions);
        Assert.Equal(waiting, await f.Status());
        d.App.Dispatch(new(Op.Ready, sent.Id));
        Assert.Equal(waiting with { State = "connected" }, await f.Status());
        d.App.Dispatch(new(Op.Fail, sent.Id, "do not expose"));
        Assert.Equal(waiting with { State = "failed" }, await f.Status());
        d.App.Dispatch(new(Op.Ended, sent.Id));
        Assert.Empty((await f.Call(new("boostssh_status"))).Items!);
        terminal.Window.Remove(terminal);
    }

    [AvaloniaFact]
    public async Task AChangedOrRevokedConnectionCannotBeOpenedThroughAnOldDialog()
    {
        using var f = new Fixture();
        var request = new McpRequest("boostssh_open", (await f.Find()).Id);
        var attempt = f.Call(request);
        f.Desktop.Account.Edit(s => s.Upsert(f.Target with { Host = "different.invalid", Username = "", IdentityId = null }));
        Click(Dialog(f.Main), "Connect");
        Click(Dialog(f.Main), "OK");
        Assert.Equal("declined", (await attempt).State);
        var again = f.Call(request);
        Click(Dialog(f.Main), "Connect");
        Assert.Equal("SSH login", Dialog(f.Main).Title);
        f.Assistant.Suspend();
        Pump();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again);
        Assert.Empty(f.Main.OwnedWindows);
        Assert.Empty(f.Desktop.App.PendingSessions);
    }

    [AvaloniaFact]
    public async Task FocusAndPreviewFollowTheChosenSessionAcrossTabs()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var target = d.Add(address: new("SSH", "owner@secret.invalid", Guid.Parse(f.Target.Id)));
        var second = d.Add("Secret", address: new("SSH", "other.invalid", Guid.NewGuid()));
        var item = await f.Status();
        Assert.Equal(new(item.Id, "Staging", "session", "connecting"), item);
        Assert.NotEqual(item.Id, (await f.Find()).Id);
        d.App.Move(target, second.Window.Group);
        second.Window.Resume(second);
        Assert.Equal("focused", (await f.Call(new("boostssh_focus", item.Id))).State);
        Assert.True(target.LastPlacement!.Active);
        Assert.Equal("unavailable", (await f.Call(new("boostssh_suggest", "none", Text: "tip"))).State);
        var preview = f.Call(new("boostssh_suggest", item.Id, Text: "example"));
        var modal = Dialog(target.Window);
        var text = Get<TextBox>(modal, "McpPreview");
        Assert.Equal("example", text.Text);
        Assert.True(text.IsReadOnly);
        Assert.Equal("busy", (await f.Call(new("boostssh_focus", item.Id))).State);
        Click(modal, "McpDismiss");
        Assert.Equal("previewed", (await preview).State);
        target.Closing = true;
        Assert.Equal("unavailable", (await f.Call(new("boostssh_focus", item.Id))).State);
        d.Main.Close();
        var tip = f.Call(new("boostssh_suggest", Text: "try again"));
        Click(Dialog(f.Main), "McpDismiss");
        Assert.Equal("previewed", (await tip).State);
    }

    [AvaloniaFact]
    public async Task TerminalSharesOnlyTheEditedSelectionWithOneClientOnce()
    {
        using var f = new Fixture();
        var terminal = f.Desktop.Add();
        var owner = terminal.Window;
        var read = new McpRequest("boostssh_read_share");
        Assert.False(TerminalMenu.Item(owner, "McpShare").IsEnabled);
        using var engine = new TerminalEngine();
        engine.Feed("private output"u8);
        terminal.View.Snapshot = engine.Snapshot();
        TerminalMenu.Invoke(owner, "SelectAll");
        TerminalMenu.Invoke(owner, "McpShare");
        var dialog = Dialog(owner);
        var preview = Get<TextBox>(dialog, "McpPreview");
        Assert.Contains("private output", preview.Text);
        preview.Text = new string('é', 4097);
        Pump();
        Assert.False(Get<Button>(dialog, "McpShareOnce").IsEnabled);
        Assert.Equal("nothing_shared", (await f.Call(read)).State);
        preview.Text = "public excerpt";
        Pump();
        Click(dialog, "McpShareOnce");
        using var other = new McpClientSession("Other");
        f.Assistant.Add(other);
        Assert.Equal("nothing_shared", (await f.Assistant.Actions.Execute(other, read, other.Closed)).State);
        Assert.Equal(new("shared", Text: "public excerpt"), await f.Call(read));
        Assert.Equal("nothing_shared", (await f.Call(read)).State);
        var menu = TerminalMenu.Item(owner, "McpShare");
        Assert.Equal(2, menu.Items.Count);
        var share = f.Assistant.Actions.Share(owner, other, "second");
        Click(Dialog(owner), "Cancel");
        await share;
        Assert.Null(other.Take());
        var large = f.Assistant.Actions.Share(owner, other, new string('x', 8193));
        Click(Dialog(owner), "OK");
        await large;
        var stale = f.Assistant.Actions.Share(owner, other, "now stale");
        Assert.True(Dialog(owner).IsVisible);
        f.Assistant.Suspend();
        Pump();
        await stale;
        Assert.Null(other.Take());
        await f.Assistant.Actions.Share(owner, other, "stale");
        Assert.Empty(owner.OwnedWindows);
    }

    [Fact]
    public async Task UnreadSelectionsExpireAndAreDiscardedOnDisconnect()
    {
        using var client = new McpClientSession("A");
        client.Offer("old", TimeSpan.FromMinutes(1));
        client.Offer("new", TimeSpan.FromMinutes(1));
        Assert.Equal("new", client.Take());
        client.Offer("timeout", TimeSpan.Zero);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.Null(client.Take());
        client.Offer("discard", TimeSpan.FromMinutes(1));
        client.Dispose();
        Assert.Null(client.Take());
    }

    [AvaloniaFact]
    public async Task ConnectionProposalsUseTheEditorAndPreserveUnrelatedFields()
    {
        using var f = new Fixture();
        var account = f.Desktop.Account;
        var edit = new McpRequest("boostssh_propose", (await f.Find()).Id,
            Kind: "connection", Name: "New name", Group: "New group");
        var cancel = f.Call(edit);
        var dialog = Dialog(f.Main);
        Assert.Equal("New name", Get<TextBox>(dialog, "ProfileName").Text);
        Assert.Equal("New group", Get<TextBox>(dialog, "Group").Text);
        Assert.False(Get<Button>(dialog, "SaveProfile").IsDefault);
        Click(dialog, "Cancel");
        Assert.Equal("declined", (await cancel).State);
        Assert.Equal(f.Target, Assert.Single(account.State.Connections));
        Assert.Empty(account.State.Groups);

        var approve = f.Call(edit);
        Click(Dialog(f.Main), "SaveProfile");
        Assert.Equal("saved", (await approve).State);
        var group = Assert.Single(account.State.Groups);
        Assert.Equal(f.Target with { Name = "New name", GroupId = group.Id }, Assert.Single(account.State.Connections));
        var create = f.Call(edit with { Id = null, Group = null, Name = "Another" });
        var newProfile = Dialog(f.Main);
        Assert.True(string.IsNullOrEmpty(Get<TextBox>(newProfile, "ProfileHost").Text));
        Get<TextBox>(newProfile, "ProfileHost").Text = "test.invalid";
        Click(newProfile, "SaveProfile");
        Assert.Equal("saved", (await create).State);
        Assert.Equal(2, account.State.Connections.Count);
        Assert.Equal("Staging", (await f.Find()).Name);
    }

    [AvaloniaFact]
    public async Task GroupsAndSnippetsNeedAnExplicitSaveAndCannotBeRunFromReview()
    {
        using var f = new Fixture();
        var account = f.Desktop.Account;
        var group = f.Call(new("boostssh_propose", Kind: "group", Name: "Proposed"));
        var review = Dialog(f.Main);
        Get<TextBox>(review, "GroupName").Text = "";
        Click(review, "SaveGroup");
        Click(Dialog(review), "OK");
        Get<TextBox>(review, "GroupName").Text = "Reviewed";
        Assert.Empty(account.State.Groups);
        Click(review, "SaveGroup");
        Assert.Equal("saved", (await group).State);
        Assert.Equal("Reviewed", Assert.Single(account.State.Groups).Name);

        var request = new McpRequest("boostssh_propose", Kind: "snippet", Name: "Draft", Text: "proposal");
        var snippet = f.Call(request);
        var editor = Dialog(f.Main);
        Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Control>(),
            c => AutomationProperties.GetAutomationId(c) is "TestSnippet" or "Snippet" or "TestTarget");
        var commands = Get<TextBox>(editor, "Commands");
        Assert.Equal("proposal", commands.Text);
        commands.Text = "edited";
        Assert.Empty(account.State.Snippets);
        Click(editor, "SaveSnippet");
        Assert.Equal("saved", (await snippet).State);
        Assert.Equal("edited", Assert.Single(account.State.Snippets).Content);
        var revoked = f.Call(request);
        f.Assistant.Apply(McpSettings.Off);
        Pump();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => revoked);
        Assert.Single(account.State.Snippets);
        Assert.Empty(f.Main.OwnedWindows);
    }
}
