using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static BoostSSH.Tests.WindowTests;

namespace BoostSSH.Tests;

public sealed class McpBridgeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Endpoint() => "boostssh-mcp-" + Guid.NewGuid().ToString("N");
    private static readonly McpRequest Status = new("boostssh_status");
    private static readonly McpSettings Enabled = McpSettings.Off with { Enabled = true };

    [Fact]
    public void AnInheritedIdePackageDoesNotRedirectThePortableProfile()
    {
        const string full = "BoostSSH.Desktop.Test_1.0.0.0_x64__test";
        Assert.Equal(full, Paths.OwnPackage(Path.Combine("WindowsApps", full, "BoostSSH.exe"), full));
        Assert.Null(Paths.OwnPackage(Path.Combine("Desktop", "BoostSSH.exe"), "OtherIDE_2.0.0.0_x64__test"));
    }

    [Fact]
    public void OnlyExplicitLocalApplicationsCanHavePersistentAccess()
    {
        string path = Environment.ProcessPath!;
        Assert.Equal(McpAccess.Never, McpSettings.Off.Decide(path, 0));
        Assert.Equal(McpAccess.Prompt, Enabled.Decide(path, 0));
        var rules = (Enabled with { DefaultAccess = McpAccess.Never, Rules = [new(path, McpAccess.Always)] }).Reviewed();
        var app = Assert.Single(rules.Rules);
        Assert.Equal(McpAccess.Never, rules.Decide(path + ".other", 0));
        Assert.Equal(McpAccess.Always, rules.Decide(app.Path, long.MaxValue));
        Assert.Equal(McpAccess.Prompt, rules.Decide(app.Path, 0));
        var unknown = rules with { Rules = [app with { Access = (McpAccess)33 }] };
        Assert.Equal(McpAccess.Never, unknown.Decide(app.Path, long.MaxValue));
        foreach (var digest in new string?[] { null, "changed" })
        {
            var stale = rules with { Rules = [app with { Digest = digest }] };
            Assert.Equal(McpAccess.Prompt, stale.Decide(app.Path, long.MaxValue));
        }
        foreach (var mode in new[] { McpAccess.Never, McpAccess.Prompt })
        {
            var policy = (rules with { Rules = [app with { Access = mode }] }).Reviewed();
            Assert.Null(policy.Rules[0].Digest);
            Assert.Equal(mode, policy.Decide(app.Path, long.MaxValue));
        }
        Assert.Throws<InvalidOperationException>(() => (Enabled with { DefaultAccess = McpAccess.Always }).Reviewed());
        foreach (var invalid in new McpRule[][] {
            [app, app], [new("relative", McpAccess.Never)], [new(@"\\server\path", McpAccess.Always)],
            [new(path, (McpAccess)33)] })
            Assert.Throws<InvalidOperationException>(() => (Enabled with { Rules = invalid }).Reviewed());
    }

    [Fact]
    public void LinuxRulesMatchTheKernelPathThroughDirectoryLinks()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var profile = new ProfileFixture();
        string parent = Path.Combine(profile.Folder, "linked");
        Directory.CreateSymbolicLink(parent, Path.GetDirectoryName(Environment.ProcessPath!)!);
        string path = Path.Combine(parent, Path.GetFileName(Environment.ProcessPath!));
        var settings = (Enabled with { Rules = [new(path, McpAccess.Never)] }).Reviewed();
        Assert.Equal(McpAccess.Never, settings.Decide(Environment.ProcessPath!, 0));
        Assert.Single((Enabled with { Rules = [new(path + ".missing", McpAccess.Never)] }).Reviewed().Rules);
    }

    [Fact]
    public void ReviewRejectsAmbiguousOrMalformedAliases()
    {
        var first = new McpAlias("id", "Alias");
        foreach (var second in new McpAlias[] { new("id", "two"), new("2", "ALIAS"), new("2", " "),
            new("2", " space"), new("2", "a\nb"), new("2", new string('A', 129)) })
            Assert.Throws<InvalidOperationException>(() => (Enabled with { Aliases = [first, second] }).Reviewed());
    }

    [Fact]
    public async Task InvalidOrOversizeFramesAreRejected()
    {
        foreach (int n in new[] { -1, 0, McpWire.Limit + 1 })
        {
            using var bad = new MemoryStream(BitConverter.GetBytes(n));
            await Assert.ThrowsAsync<InvalidDataException>(() => McpWire.Read<McpRequest>(bad, Token));
        }
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => McpWire.Send(stream, new string('x', McpWire.Limit), Token));
        await McpWire.Send<object?>(stream, null, Token);
        stream.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => McpWire.Read<McpRequest>(stream, Token));
        await using var absent = new McpBridgeClient(Endpoint());
        Assert.Equal("desktop_unavailable", (await absent.Call(Status, Token)).State);
        Assert.EndsWith(".mcp.v1", McpWire.Name);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static void Click(Window main, string id)
    {
        var prompt = Assert.Single(main.OwnedWindows);
        Assert.Equal("AI assistant access", prompt.Title);
        prompt.GetVisualDescendants().OfType<Button>().Single(x =>
            AutomationProperties.GetAutomationId(x) == id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [AvaloniaFact]
    public async Task PolicyIsPersistedAndCheckedAgainstTheActualBridgeParent()
    {
        using var desktop = new Desktop();
        using var assistant = desktop.App.Assistant;
        using var self = Process.GetCurrentProcess();
        using var parent = Process.GetProcessById(ProcessPlatform.Current.ParentId(self));
        string path = parent.MainModule!.FileName!;
        var always = Enabled with { DefaultAccess = McpAccess.Never, Rules = [new(path, McpAccess.Always)] };
        var endpoint = Endpoint();
        assistant.Apply(always);
        assistant.Start(endpoint);
        assistant.Resume();
        Assert.Equal(path, Assert.Single(assistant.Settings.Rules).Path);
        await using var bridge = new McpBridgeClient(endpoint);
        Assert.Equal("ready", (await bridge.Call(Status, Token)).State);
        var client = Assert.Single(assistant.Clients);
        Assert.Contains(parent.Id.ToString(), client.Name);
        assistant.Apply(assistant.Settings);
        Assert.Equal("nothing_shared", (await bridge.Call(new("boostssh_read_share"), Token)).State);
        Assert.Equal("denied", (await bridge.Call(new("unknown"), Token)).State);
        await Until(() => client.Closed.IsCancellationRequested && assistant.Clients.Count == 0);
        assistant.Suspend();
        assistant.Apply(Enabled with { Rules = [new(path, McpAccess.Never)] });
        assistant.Resume();
        await using var denied = new McpBridgeClient(endpoint);
        Assert.Equal("denied", (await denied.Call(Status, Token)).State);
        Assert.Equal("denied", (await denied.Call(Status, Token)).State);
        Assert.Empty(desktop.Main.OwnedWindows);
        assistant.Apply(McpSettings.Off);
        Assert.False(desktop.Store.Get<McpSettings>("mcp")!.Enabled);
    }

    [AvaloniaFact]
    public async Task ExpiredApprovalIsReportedAsTimedOutAndNeverGrantsAccess()
    {
        using var desktop = new Desktop();
        using var assistant = new McpAssistant(desktop.App, TimeSpan.FromMilliseconds(250));
        var endpoint = Endpoint();
        assistant.Start(endpoint);
        assistant.Apply(Enabled);
        await using var bridge = new McpBridgeClient(endpoint);
        Assert.Equal("timed_out", (await bridge.Call(Status, Token)).State);
        Assert.Empty(assistant.Clients);
        Assert.Empty(desktop.Main.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task OnlyOnePromptAtATimeAndLockRevokesApproval()
    {
        using var desktop = new Desktop();
        using var assistant = desktop.App.Assistant;
        var endpoint = Endpoint();
        assistant.Start(endpoint);
        assistant.Apply(Enabled);
        await using var bridge = new McpBridgeClient(endpoint);
        var pending = bridge.Call(Status, Token);
        await Until(() => desktop.Main.OwnedWindows.Count == 1);
        await using var other = new McpBridgeClient(endpoint);
        Assert.Equal("denied", (await other.Call(Status, Token)).State);
        Click(desktop.Main, "McpAllow");
        Assert.Equal("ready", (await pending).State);
        var client = Assert.Single(assistant.Clients);
        Assert.Equal("ready", (await bridge.Call(Status, Token)).State);
        assistant.Suspend();
        Assert.True(client.Closed.IsCancellationRequested);
        Assert.Empty(assistant.Clients);
        Assert.Equal("desktop_unavailable", (await bridge.Call(Status, Token)).State);
    }

    [AvaloniaFact]
    public async Task CancellationDismissesPendingPromptAndDeniedCallsGrantNoAccess()
    {
        using var desktop = new Desktop();
        using var assistant = desktop.App.Assistant;
        var endpoint = Endpoint();
        assistant.Start(endpoint);
        assistant.Apply(Enabled);
        await using var bridge = new McpBridgeClient(endpoint);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pending = bridge.Call(Status, cts.Token);
        await Until(() => desktop.Main.OwnedWindows.Count == 1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Until(() => desktop.Main.OwnedWindows.Count == 0);
        pending = bridge.Call(Status, Token);
        await Until(() => desktop.Main.OwnedWindows.Count == 1);
        Click(desktop.Main, "McpDeny");
        Assert.Equal("denied", (await pending).State);
        Assert.Empty(assistant.Clients);
    }
}
