using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH.Tests;

public sealed class AgentCallerTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("BoostSSH.Policy.");
    private AgentCallerNode[] Chain(params string[] names)
    {
        return names.Select((name, index) =>
        {
            string path = Path.Join(temp.FullName, name);
            if (!File.Exists(path)) File.WriteAllText(path, "test executable " + name);
            return new AgentCallerNode(index + 1, path, "", long.MaxValue);
        }).ToArray();
    }
    public void Dispose() => temp.Delete(true);
    private static Task<bool> Check(AgentCaller caller, AgentCallerPolicy policy,
        string op = "List keys", string key = "", Func<AgentCallerRequest, Task<AgentCallerAnswer>>? ask = null,
        Action<AgentCallerRule>? remember = null, CancellationToken? token = null) =>
        caller.AuthorizeAsync(policy, op, key,
            ask ?? (_ => throw new InvalidOperationException("Should not prompt")),
            remember ?? (_ => throw new InvalidOperationException("Should not save")), token ?? TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("codex.exe", "Codex")]
    [InlineData("codex-command-runner.exe", "Codex")]
    [InlineData("codex-windows-sandbox.exe", "Codex")]
    [InlineData("cursor.exe", "Cursor")]
    [InlineData("windsurf.exe", "Windsurf")]
    [InlineData("Claude-code.exe", "Claude")]
    [InlineData("claude.exe", "Claude")]
    [InlineData("copilot.exe", "Copilot")]
    [InlineData("github-copilot-cli.exe", "Copilot")]
    [InlineData("opencode.exe", "OpenCode")]
    [InlineData("gemini.exe", "Gemini")]
    [InlineData("ChatGPT.EXE", "ChatGPT")]
    public void SuggestAssistantBeforeIde(string app, string expected)
    {
        var nodes = Chain("ssh.exe", "git.exe", "pwsh.exe", "code.exe", app, "outer.exe");
        Assert.Equal(expected, nodes[4].Assistant);
        Assert.Equal(4, AgentGroups.Suggest(nodes));
    }

    [Fact]
    public void PreferPackageThenMeaningfulAppThenShellThenClient()
    {
        Assert.Equal("Codex", AgentGroups.Assistant("command.exe", "OpenAI.Codex_abc"));
        Assert.Equal("ChatGPT", AgentGroups.Assistant("command.exe", "OpenAI.ChatGPT_abc"));
        Assert.Null(AgentGroups.Assistant("codex-copy.exe", "OpenAI.NotCodex_abc"));
        Assert.Equal(0, AgentGroups.Suggest(Chain("ssh.exe")));
        Assert.Equal(1, AgentGroups.Suggest(Chain("git.exe", "bash.exe", "cmd.exe")));
        var chain = Chain("ssh.exe", "ssh-add.exe", "ssh.exe", "conhost.exe", "openconsole.exe", "cmd.exe",
            "git.exe", "powershell.exe", "node.exe", "python.exe", "editor.exe", "terminal.exe");
        Assert.Equal(10, AgentGroups.Suggest(chain));
        Assert.True(AgentCaller.IsRoot(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")));
        Assert.True(AgentCaller.IsRoot(Path.Combine(Environment.SystemDirectory, "services.exe")));
        Assert.True(AgentCaller.IsRoot(Path.Combine(Environment.SystemDirectory, "winlogon.exe")));
        Assert.False(AgentCaller.IsRoot(Path.Combine(temp.FullName, "explorer.exe")));
    }

    [Fact]
    public async Task ExplicitDenyAlwaysWinsAndCoversFutureVersions()
    {
        var nodes = Chain("ssh.exe", "git.exe", "code.exe");
        using var client = new AgentCaller(nodes);
        var app = AgentCallerRule.ForApp(nodes[0].Path, true, false);
        var parent = AgentCallerRule.ForApp(nodes[2].Path, false, true);
        foreach (var mode in Enum.GetValues<AgentCallerMode>())
        {
            var policy = new AgentCallerPolicy(mode, [app, parent]);
            Assert.False(await Check(client, policy));
            Assert.True(await Check(client, policy with { Rules = [app, parent with { Children = false }] }));
        }
        File.AppendAllText(nodes[2].Path, "changed");
        Assert.False(await Check(client, new AgentCallerPolicy(Rules: [parent])));
        var updated = new AgentCallerPolicy().WithRule(parent).WithRule(app).WithRule(app with { Allow = false });
        Assert.Equal(2, updated.Rules!.Length);
        Assert.False(updated.Rules[1].Allow);
        Assert.False(await Check(client, new((AgentCallerMode)26)));
    }

    [Fact]
    public async Task AllowListPinsApplicationDigestAndRejectsUnknownOrChangedClients()
    {
        var nodes = Chain("ssh.exe", "app.exe");
        using var caller = new AgentCaller(nodes);
        var policy = new AgentCallerPolicy(AgentCallerMode.AllowList);
        Assert.False(await Check(caller, policy));
        var parent = AgentCallerRule.ForApp(nodes[1].Path, true, true);
        Assert.False(await Check(caller, policy.WithRule(parent with { Hash = null })));
        Assert.False(await Check(caller, policy.WithRule(parent with { Children = false })));
        policy = policy.WithRule(parent);
        Assert.True(await Check(caller, policy));
        using var ai = new AgentCaller(Chain("ssh.exe", "app.exe", "codex.exe"));
        Assert.False(await Check(ai, policy));
        using var lost = new AgentCaller(nodes, incomplete: true);
        Assert.False(await Check(lost, policy));
        Assert.False(await Check(lost, policy with { Mode = AgentCallerMode.BlockList }));
        Assert.False(await Check(lost, policy with { Mode = AgentCallerMode.Off, BlockAi = true }));
        Assert.False(await Check(lost, policy with { Mode = AgentCallerMode.Off, BlockCodex = true }));
        Assert.False(await Check(lost, new(AgentCallerMode.Off, [new("denied.exe", false, true)])));
        Assert.True(await Check(lost, new(AgentCallerMode.Off, [new("denied.exe", false, false)])));
        using var known = new AgentCaller(nodes, trusted: true, incomplete: true);
        Assert.True(await Check(known, policy));
        Assert.True(await Check(known, policy with { Mode = AgentCallerMode.BlockList }));
        File.AppendAllText(nodes[1].Path, "new");
        Assert.False(await Check(caller, policy));
        Assert.Throws<IOException>(() => AgentCallerRule.Digest("relative.exe", 0));
        Assert.Throws<IOException>(() => AgentCallerRule.Digest(@"\\network\drive\app.exe", 0));
        Assert.Throws<IOException>(() => AgentCallerRule.Digest(nodes[0].Path, 1));
    }

    [Fact]
    public async Task UnknownGroupRememberedPerClientGroupKeyAndOperation()
    {
        var chain = Chain("ssh.exe", "cmd.exe", "git-ui.exe");
        using var caller = new AgentCaller(chain);
        var policy = new AgentCallerPolicy();
        var approve = (AgentCallerRequest r) =>
        {
            Assert.Equal(2, r.Suggested);
            Assert.True(r.CanRemember);
            Assert.Equal("first", r.KeyId);
            return Task.FromResult(new AgentCallerAnswer(true, r.Suggested, true));
        };
        Assert.True(await Check(caller, policy, "Sign", "first", approve, r => policy = policy.WithRule(r)));
        policy = JsonSerializer.Deserialize<AgentCallerPolicy>(JsonSerializer.Serialize(policy))!;
        Assert.True(await Check(caller, policy, "Sign", "first"));
        Assert.NotNull(Assert.Single(policy.Rules!).ClientHash);
        policy = policy with { Mode = AgentCallerMode.AllowList };
        Assert.False(await Check(caller, policy, "Sign", "second"));
        Assert.False(await Check(caller, policy));
        using var changed = new AgentCaller(Chain("other.exe", "cmd.exe", "git-ui.exe"));
        Assert.False(await Check(changed, policy, "Sign", "first"));
        using var separate = new AgentCaller(Chain("ssh.exe", "cmd.exe", "other-ui.exe"));
        Assert.False(await Check(separate, policy, "Sign", "first"));
        File.AppendAllText(chain[0].Path, "new image");
        Assert.False(await Check(caller, policy, "Sign", "first"));
        var leaf = new AgentCallerPolicy();
        Assert.True(await Check(caller, leaf, ask: _ => Task.FromResult(new AgentCallerAnswer(true, 0, true)),
            remember: r => { Assert.False(r.Children); leaf = leaf.WithRule(r); }));
        Assert.True(await Check(caller, leaf));
    }

    [Fact]
    public async Task SelectingShellInAssistantChainPreservesAssistantBoundary()
    {
        var nodes = Chain("ssh.exe", "pwsh.exe", "codex.exe");
        using var caller = new AgentCaller(nodes);
        var policy = new AgentCallerPolicy();
        Assert.True(await Check(caller, policy, ask: _ => Task.FromResult(new AgentCallerAnswer(true, 1, true)),
            remember: r => policy = policy.WithRule(r)));
        policy = policy with { Mode = AgentCallerMode.AllowList };
        Assert.True(await Check(caller, policy));
        using var unrelated = new AgentCaller(Chain("ssh.exe", "pwsh.exe", "cursor.exe"));
        Assert.False(await Check(unrelated, policy));
        using var standalone = new AgentCaller(Chain("ssh.exe", "pwsh.exe"));
        Assert.False(await Check(standalone, policy));
        File.AppendAllText(nodes[2].Path, "updated");
        Assert.False(await Check(caller, policy));
        var group = new AgentCallerPolicy();
        Assert.True(await Check(caller, group, ask: r => Task.FromResult(new AgentCallerAnswer(true, r.Suggested, true)),
            remember: r => group = group.WithRule(r)));
        Assert.True(await Check(caller, group));
    }

    [Fact]
    public async Task UnknownsAndRelaysCanOnlyGetSingleRequestApproval()
    {
        foreach (var client in new[] { new AgentCaller(Chain("relay.exe"), wsl: true, wslInfo: "Linux / reported"),
            new AgentCaller(Chain("client.exe"), incomplete: true) })
        {
            using (client)
            {
                Assert.True(await Check(client, new(), ask: request =>
                {
                    Assert.False(request.CanRemember);
                    return Task.FromResult(new AgentCallerAnswer(true, 0, true));
                }));
                Assert.False(await Check(client, new(), ask: _ => Task.FromResult(new AgentCallerAnswer(true, 4))));
                Assert.False(await Check(client, new(), ask: _ => Task.FromResult(new AgentCallerAnswer())));
            }
            Assert.False(await Check(client, new(AgentCallerMode.Off)));
        }
    }

    [Fact]
    public async Task RememberDenialCancelAndExpiredClient()
    {
        bool live = true;
        using var caller = new AgentCaller(Chain("ssh.exe", "client.exe"), alive: () => live);
        var policy = new AgentCallerPolicy();
        Assert.False(await Check(caller, policy, ask: _ => Task.FromResult(new AgentCallerAnswer(false, 1, true)),
            remember: r => policy = policy.WithRule(r)));
        Assert.False(await Check(caller, policy, "Sign", "fingerprint"));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(caller, new(), ask: _ =>
        {
            cts.Cancel();
            return new TaskCompletionSource<AgentCallerAnswer>().Task;
        }, token: cts.Token));
        Assert.False(await Check(caller, new(), ask: _ =>
        {
            live = false;
            return Task.FromResult(new AgentCallerAnswer(true, 1, true));
        }));
    }

    [Fact]
    public async Task SandboxAndAiChecksAreIndependentOfAllowList()
    {
        var off = new AgentCallerPolicy(AgentCallerMode.Off);
        var restricted = off with { BlockRestricted = true };
        var sandbox = off with { BlockSandbox = true };
        var ai = off with { BlockAi = true };
        var codex = off with { BlockCodex = true };
        var trusted = new AgentCallerPolicy(TrustedOnly: true);
        using var full = new AgentCaller(Chain("ssh.exe", "codex.exe"));
        Assert.True(await Check(full, sandbox));
        Assert.True(await Check(full, restricted));
        Assert.False(await Check(full, ai));
        Assert.False(await Check(full, codex));
        Assert.False(await Check(full, trusted));
        Assert.False(await Check(full, off, "Bad operation"));
        Assert.False(await Check(full, off, "Sign", ""));
        Assert.True(await Check(full, off, "Sign", "fingerprint"));
        using var isolated = new AgentCaller(Chain("ssh.exe", "codex.exe"), restricted: true);
        Assert.False(await Check(isolated, restricted));
        Assert.False(await Check(isolated, sandbox));
        using var runner = new AgentCaller(Chain("ssh.exe", "codex-command-runner.exe"));
        Assert.False(await Check(runner, sandbox));
        using var native = new AgentCaller(Chain("ssh.exe", "codex-windows-sandbox.exe"));
        Assert.False(await Check(native, sandbox));
        using var other = new AgentCaller(Chain("ssh.exe", "claude.exe"), trusted: true);
        Assert.False(await Check(other, ai));
        Assert.True(await Check(other, codex));
        Assert.True(await Check(other, new()));
        Assert.False(await Check(other, new(AgentCallerMode.AllowList)));
        Assert.False(await Check(other, new(Rules: [new(Chain("claude.exe")[0].Path, false)])));
        Assert.True(await Check(other, trusted));
        Assert.True(await Check(other, sandbox));
        using var relay = new AgentCaller(Chain("bridge.exe"), wsl: true);
        Assert.True(await Check(relay, off));
        foreach (var policy in new[] { restricted, sandbox, ai, codex, trusted })
            Assert.False(await Check(relay, policy));
    }

    [Fact]
    public async Task ExternalProcessIdentityRequiresExactLiveGeneration()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var jobs = new TrustedShells();
        using var self = Process.GetCurrentProcess();
        long stamp = self.StartTime.ToFileTimeUtc();
        Assert.Throws<UnauthorizedAccessException>(() => AgentCaller.Open(0, stamp, jobs));
        Assert.Throws<UnauthorizedAccessException>(() => AgentCaller.Open(self.Id, 0, jobs));
        Assert.Throws<UnauthorizedAccessException>(() => AgentCaller.Open(self.Id, stamp + 1, jobs));
        using var caller = AgentCaller.Open(self.Id, stamp, jobs);
        Assert.True(caller.IsAlive);
        Assert.True(await Check(caller, new(), ask: request =>
        {
            Assert.Equal(Environment.ProcessPath, request.Chain[0].Path, ignoreCase: true);
            Assert.False(request.Trusted);
            return Task.FromResult(new AgentCallerAnswer(true, 0));
        }));
        using var relay = AgentCaller.Open(self.Id, stamp, jobs, true, "unverified");
        Assert.True(relay.IsAlive);
        Assert.False(await Check(relay, new(TrustedOnly: true)));
    }
}
