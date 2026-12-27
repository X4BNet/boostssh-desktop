using System.Text;
using BoostSSH.Sync;
using BoostSSH.Transport;
using BoostSSH.Transport.Tests;

namespace BoostSSH.Tests;

public sealed class AgentLoginCompatibilityTests
{
    private sealed class Signer(AgentCodec codec, string hostKey) : IForwardedAgent
    {
        public int Lists, Signatures;
        public Task<byte[]> ReplyAsync(byte[] packet, CancellationToken token)
        {
            if (packet is [11]) Lists++;
            else
            {
                Signatures++;
                SshShell.ValidateLoginRequest(packet, "test", codec.Keys.Single().Blob, hostKey);
            }
            return Task.FromResult(codec.Reply(packet));
        }
    }

    private sealed class Prompts : ISshPrompts
    {
        public Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken token) =>
            Task.FromResult(HostKeyDecision.Once);
        public Task<string?> GetPasswordAsync(CancellationToken token) =>
            throw new InvalidOperationException("Key login must not request a password.");
        public Task<string?> GetKeyPassphraseAsync(string path, CancellationToken token) =>
            throw new InvalidOperationException("This test key is unencrypted.");
    }

    [Theory]
    [InlineData("agent-login")]
    [InlineData("agent-login-2047")]
    [InlineData("agent-login-hostbound")]
    public async Task SyncedRsaIdentityAuthenticatesWithTheRealBrokerSigner(string mode)
    {
        using var fixture = await LoopbackServer.StartAsync(mode);
        var original = SyncState.CreateLocal();
        original.Upsert(new SyncedIdentity(Guid.NewGuid().ToString(), "Synced key", "test",
            PrivateKey: fixture.Peer.PrivateKey));
        var imported = SyncState.Import(original.Export());
        var identity = Assert.Single(imported.Identities);
        var signer = new Signer(AgentCodec.Create([identity], _ => identity), fixture.Peer.HostKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var options = new SshOptions("127.0.0.1", fixture.Peer.Port, "test")
        {
            LoginAgent = signer, Timeout = TimeSpan.FromSeconds(7)
        };
        await using var shell = await SshShell.ConnectAsync(options, new Prompts(), timeout.Token);
        byte[] output = new byte[128];
        int count = await shell.ReadAsync(output, timeout.Token);
        Assert.Contains("xterm-256color 80x24", Encoding.UTF8.GetString(output, 0, count));
        Assert.Equal(1, signer.Lists);
        Assert.Equal(1, signer.Signatures);
    }
}
