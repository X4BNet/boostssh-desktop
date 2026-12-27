using System.Text;
using System.Text.Json;
using BoostSSH.Sync;
using Google.Apis.Auth.OAuth2.Responses;

namespace BoostSSH.Tests;

public sealed class BrokerBoundarySettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Id() => Guid.NewGuid().ToString();

    private sealed class Desktop : IDisposable
    {
        internal readonly ProfileFixture Data = new();
        private readonly PipePair pipe = new();
        private readonly Profiles window;
        internal readonly CredentialBroker Broker;
        internal readonly BrokerChannel Client;
        internal readonly Account Account;
        internal readonly SyncedIdentity Identity;
        internal readonly SyncedConnection Target;

        internal Desktop()
        {
            Broker = new(Data.Store) { Confirm = _ => throw new InvalidOperationException("Unexpected credential prompt.") };
            Broker.Attach(new(pipe.A));
            Client = new(pipe.B);
            Client.Listen((_, _) => throw new InvalidOperationException("Unexpected desktop callback."));
            window = new(Client);
            Account = new(window) { AutoSchedule = false };
            Account.RefreshBroker();
            Identity = new(Id(), "Saved login", "tester", Password: "synthetic-stored-password");
            Target = new(Id(), "Saved destination", "trusted.invalid", IdentityId: Identity.Id);
            Account.Edit(state => { state.Upsert(Identity); state.Upsert(Target); });
            Target = Assert.Single(Account.State.Connections);
        }

        internal Task<T> Request<T>(string method, object? argument = null) =>
            Client.Request<T>(method, argument, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        public void Dispose()
        {
            Account.Dispose();
            window.Dispose();
            Client.Dispose();
            Broker.Dispose();
            pipe.Dispose();
            Data.Dispose();
        }
    }

    [Theory]
    [InlineData("vault")]
    [InlineData("Google.synthetic-client")]
    [InlineData("ssh-agent")]
    public async Task SettingsRequestsCannotReadOrOverwriteInternalCredentialRecords(string key)
    {
        using var desktop = new Desktop();
        desktop.Data.Store.Set("Google.synthetic-client", "synthetic-refresh-secret");
        var before = desktop.Data.Store.Get<byte[]>(key);
        var durable = desktop.Data.Store.Get<byte[]>("vault");
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = await desktop.Request<string>("issue", new LoginRequest(session, desktop.Target, revision));

        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Request<byte[]>("setting.read", key));
        var write = await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Request<bool>("setting.write",
            new ProfileSetting(key, JsonSerializer.SerializeToUtf8Bytes("replacement"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            desktop.Request<bool>("setting.write", new ProfileSetting(key)));

        Assert.DoesNotContain(desktop.Identity.Password, read.Message);
        Assert.DoesNotContain("synthetic-refresh-secret", write.Message);
        Assert.Equal(before, desktop.Data.Store.Get<byte[]>(key));
        Assert.Equal(durable, desktop.Data.Store.Get<byte[]>("vault"));
        Assert.Equal(revision, (await desktop.Request<AccountView>("view")).Revision);
        Assert.Equal(desktop.Target.Host, desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.Host);
    }

    [Fact]
    public async Task LockHidesMcpAliasesWhileKeepingPublicPreferencesReadable()
    {
        using var desktop = new Desktop();
        var settings = new McpSettings(true, McpAccess.Prompt, [], [new(desktop.Target.Id, "private-alias")]);
        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("mcp", JsonSerializer.SerializeToUtf8Bytes(settings))));
        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("collapsedGroups", JsonSerializer.SerializeToUtf8Bytes(new[] { "public-group" }))));
        var before = await desktop.Request<byte[]>("setting.read", "mcp");
        Assert.Contains("private-alias", Encoding.UTF8.GetString(before));
        var durable = desktop.Data.Store.Get<byte[]>("vault");

        Assert.True(await desktop.Request<bool>("lock"));

        var denied = await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Request<byte[]>("setting.read", "mcp"));
        Assert.DoesNotContain("private-alias", denied.Message);
        Assert.Equal(new[] { "public-group" }, JsonSerializer.Deserialize<string[]>(await desktop.Request<byte[]>("setting.read", "collapsedGroups")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.Request<bool>("setting.write", new ProfileSetting("mcp")));
        Assert.True(await desktop.Request<bool>("unlock", ""));
        Assert.Equal(before, await desktop.Request<byte[]>("setting.read", "mcp"));
        Assert.Equal(durable, desktop.Data.Store.Get<byte[]>("vault"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null,\"synthetic-key\",\"fingerprint\"]")]
    [InlineData("[\"\",\"synthetic-key\",\"fingerprint\"]")]
    [InlineData("[\"ssh-ed25519\",null,\"fingerprint\"]")]
    [InlineData("[\"ssh-ed25519\",\"\",\"fingerprint\"]")]
    public async Task MalformedHostKeyChallengesCannotAuthorizeSavedCredentials(string data)
    {
        using var desktop = new Desktop();
        var session = Guid.NewGuid();
        var login = new CredentialBroker.BrokerLogin(desktop.Broker, new(session, desktop.Target, desktop.Account.Revision));
        login.Prepare();
        var challenge = new Packet(Op.AskHost, session, desktop.Target.Host, Encoding.UTF8.GetBytes(data),
            desktop.Target.Port, Request: Guid.NewGuid());

        Assert.False(login.ObserveHost(challenge));
        login.Approve(new(Op.Answer, session, "once", Request: challenge.Request));
        Assert.Null(login.Password(0));
        Assert.Equal(new byte[] { 5 }, await login.Reply(new(Op.AgentLogin, session, Data: [11])));

        challenge = challenge with { Request = Guid.NewGuid(), Data = JsonSerializer.SerializeToUtf8Bytes(
            new[] { "ssh-ed25519", "synthetic-key", "fingerprint" }) };
        Assert.True(login.ObserveHost(challenge));
        Assert.True(login.Approve(new(Op.Answer, session, "once", Request: challenge.Request)));
        Assert.Equal(desktop.Identity.Password, login.Password(0));
        Assert.Null(login.Password(0));
        login.Revoke();
    }

    [Fact]
    public async Task AConnectionWithoutASavedIdentityRequestsInteractivePasswordOnlyAfterHostApproval()
    {
        using var desktop = new Desktop();
        var target = new SyncedConnection(Id(), "Quick connection", "quick.invalid", Username: "tester");
        var session = Guid.NewGuid();
        var login = new CredentialBroker.BrokerLogin(desktop.Broker, new(session, target, desktop.Account.Revision));
        var start = login.Prepare();
        Assert.False(start.LoginAgent);
        Assert.Null(login.Password(0));
        var challenge = new Packet(Op.AskHost, session, target.Host, JsonSerializer.SerializeToUtf8Bytes(
            new[] { "ssh-ed25519", "synthetic-key", "fingerprint" }), target.Port, Request: Guid.NewGuid());

        Assert.True(login.ObserveHost(challenge));
        Assert.True(login.Approve(new(Op.Answer, session, "once", Request: challenge.Request)));

        Assert.Equal("", login.Password(0));
        Assert.Null(login.Password(0));
        Assert.Equal(new byte[] { 5 }, await login.Reply(new(Op.AgentLogin, session, Data: [11])));
        login.Revoke();
    }

    [Fact]
    public async Task InvalidRefreshValuesCannotEraseTheExistingRefreshCredential()
    {
        using var data = new ProfileFixture();
        var refresh = new RefreshStore(data.Store, "synthetic-client");
        await refresh.StoreAsync("user", new TokenResponse { RefreshToken = "synthetic-refresh-secret" });

        await refresh.StoreAsync("user", "not-a-token-response");
        await refresh.StoreAsync("user", new TokenResponse { AccessToken = "access-only", RefreshToken = "" });

        var retained = await refresh.GetAsync<TokenResponse>("user");
        Assert.Equal("synthetic-refresh-secret", retained.RefreshToken);
        Assert.Null(retained.AccessToken);
        Assert.Equal("synthetic-refresh-secret", data.Store.Get<string>("Google.synthetic-client"));
    }

    [Fact]
    public async Task PublicPreferenceUpdatesAndRemovalPreserveTheVaultAndConnectionTickets()
    {
        using var desktop = new Desktop();
        var durable = desktop.Data.Store.Get<byte[]>("vault");
        var revision = desktop.Account.Revision;
        var session = Guid.NewGuid();
        var ticket = await desktop.Request<string>("issue", new LoginRequest(session, desktop.Target, revision));
        var options = new Preferences(Dark: true, PqOnly: true);
        var emoji = new[] { "cloud", "terminal" };

        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("options", JsonSerializer.SerializeToUtf8Bytes(options))));
        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("recent-connection-emoji", JsonSerializer.SerializeToUtf8Bytes(emoji))));
        Assert.Equal(options, JsonSerializer.Deserialize<Preferences>(await desktop.Request<byte[]>("setting.read", "options")));
        Assert.Equal(emoji, JsonSerializer.Deserialize<string[]>(await desktop.Request<byte[]>("setting.read", "recent-connection-emoji")));
        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("options")));
        Assert.True(await desktop.Request<bool>("setting.write", new ProfileSetting("recent-connection-emoji")));
        Assert.Null(await desktop.Request<byte[]?>("setting.read", "options"));
        Assert.Null(await desktop.Request<byte[]?>("setting.read", "recent-connection-emoji"));

        Assert.Equal(durable, desktop.Data.Store.Get<byte[]>("vault"));
        Assert.Equal(revision, (await desktop.Request<AccountView>("view")).Revision);
        Assert.Equal(desktop.Target.Host, desktop.Broker.Redeem(new(Op.Open, session, ticket)).Start!.Host);
    }
}
