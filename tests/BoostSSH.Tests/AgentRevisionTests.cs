using System.Text.Json;

namespace BoostSSH.Tests;

public sealed class AgentRevisionTests
{
    [Fact]
    public async Task AStaleDialogCannotReplaceNewerRules()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var data = new ProfileFixture();
        using var broker = new CredentialBroker(data.Store);
        async Task<AgentSettings> Get() => Assert.IsType<AgentSettings>(await broker.Invoke("agent.get", default));
        Task<object?> Save(AgentSettings value) => broker.Invoke("agent.save", JsonSerializer.SerializeToElement(value));
        var before = await Get();
        var updated = Assert.IsType<AgentSettings>(await Save(before with { Policy = new(BlockCodex: true) }));
        Assert.Equal(before.Revision + 1, updated.Revision);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Save(before));
        Assert.Contains("rules changed", error.Message);
        Assert.True((await Get()).Policy.BlockCodex);
    }

    [Fact]
    public async Task ChangedIdentityIsRejectedBeforeAnyAgentStarts()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var data = new ProfileFixture();
        var identity = AgentCodecTests.Identity with { Id = Guid.NewGuid().ToString() };
        int prompts = 0;
        Action change = () => { };
        using var broker = new CredentialBroker(data.Store)
        {
            Confirm = _ => { prompts++; change(); return true; }
        };
        broker.Account.Edit(s => s.Upsert(identity));
        var key = Assert.Single(Assert.IsType<AgentIdentity[]>(await broker.Invoke("agent.keys", default)));
        Assert.NotEmpty(key.Version);
        var before = Assert.IsType<AgentSettings>(await broker.Invoke("agent.get", default));
        var draft = before with { Windows = true, Keys = [key.Id], Versions = new() { [key.Id] = key.Version } };
        Task<object?> Save(AgentSettings value) => broker.Invoke("agent.save", JsonSerializer.SerializeToElement(value));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(draft with { Versions = null }));
        Assert.Equal(0, prompts);
        change = () => broker.Account.Edit(s => s.Upsert(identity with { Name = "Updated" }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Save(draft));
        Assert.Contains("fingerprints", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(draft));
        Assert.Equal(1, prompts);
        Assert.Equal(before, Assert.IsType<AgentSettings>(await broker.Invoke("agent.get", default)));
    }

    [Fact]
    public async Task WindowsOnlyRulesPreventWslSetup()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(AgentSettings.AllowsWsl(new()));
        Assert.True(AgentSettings.AllowsWsl(new(AgentCallerMode.Off)));
        using var data = new ProfileFixture();
        using var broker = new CredentialBroker(data.Store) { Confirm = _ => false };
        AgentCallerPolicy[] conflicts = [
            new(AgentCallerMode.AllowList), new(AgentCallerMode.BlockList), new(BlockCodex: true),
            new(BlockAi: true), new(BlockRestricted: true), new(BlockSandbox: true), new(TrustedOnly: true)
        ];
        foreach (var policy in conflicts)
        {
            var draft = AgentSettings.Default with { Wsl = true, Policy = policy };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                broker.Invoke("agent.save", JsonSerializer.SerializeToElement(draft)));
            Assert.Equal(AgentSettings.WslConflict, error.Message);
        }
    }
}
