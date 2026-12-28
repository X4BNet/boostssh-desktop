using System.Text.Json;
using BoostSSH.Kubernetes;
using BoostSSH.Transport;

namespace BoostSSH;

internal sealed partial class CredentialBroker
{
    private async Task<string> RunRoutedQuery(string root, LocalProfile profile, Query query, QueryProgress progress,
        CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        progress.Report("Connecting through the selected SSH route…");
        using var tunnel = await KubeTunnel.Start(this, profile, token);
        return await ClusterActions.RunCore(root, profile, query, progress, token, InstalledTools.Open,
            ClusterActions.Execute, tunnel.Port);
    }

    // No interactive shell, remote kubeconfig, startup snippet or agent forwarding.
    private sealed class KubeTunnel(BrokerLogin login, SshShell ssh, LocalForward forward) : IDisposable
    {
        internal string Address => $"127.0.0.1:{forward.Port}";
        internal int Port => forward.Port;

        private sealed class TunnelHop(CredentialBroker owner, BrokerLogin login, int index)
            : ISshPrompts, IForwardedAgent
        {
            public Task<HostKeyDecision> VerifyHostKeyAsync(SshHostKey key, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                var challenge = Guid.NewGuid();
                var message = new Packet(Op.AskHost, Text: key.Host, A: key.Port, B: index, Request: challenge,
                    Data: JsonSerializer.SerializeToUtf8Bytes(new[] { key.Algorithm, key.Base64, key.Fingerprint }));
                var endpoint = App.Canonical(key.Host, key.Port);
                if (!login.ObserveHost(message)) return Task.FromResult(HostKeyDecision.Cancel);
                var known = owner.Account.State.Hosts.Where(h =>
                    h.Hostname.Equals(endpoint, StringComparison.OrdinalIgnoreCase)).ToArray();
                bool trusted = known.Length > 0
                    ? known.Any(h => h.Type == key.Algorithm && h.Key == key.Base64)
                    : owner.Confirm($"Trust this SSH host once for Kubernetes?\n{endpoint}\n{key.Algorithm} · {key.Fingerprint}");
                return Task.FromResult(trusted && login.Approve(new(Op.Answer, Text: "once", Request: challenge))
                    ? HostKeyDecision.Once : HostKeyDecision.Cancel);
            }
            // An empty broker reply normally asks the interactive terminal for
            // a password. A tunnel must only use an explicitly saved login.
            public Task<string?> GetPasswordAsync(CancellationToken token) =>
                Task.FromResult(login.Password(index) is { Length: > 0 } password ? password : null);
            public Task<string?> GetKeyPassphraseAsync(string path, CancellationToken token) => Task.FromResult<string?>(null);
            public Task<byte[]> ReplyAsync(byte[] packet, CancellationToken token) =>
                login.Reply(new(Op.AgentLogin, B: index, Data: packet)).WaitAsync(token);
        }

        internal static async Task<KubeTunnel> Start(CredentialBroker owner, LocalProfile profile, CancellationToken token)
        {
            BrokerLogin login;
            StartSpec spec;
            lock (owner.gate)
            {
                owner.RequireUnlocked();
                var target = owner.ForwardConnections(profile.CollectionId)?.SingleOrDefault(c =>
                    c.Id == profile.SshConnectionId && c.Protocol == "ssh")
                    ?? throw new InvalidDataException("The saved SSH route was removed. Select an access route.");
                login = new BrokerLogin(owner, new(Guid.NewGuid(), target, owner.revision, Collection: profile.CollectionId));
                spec = login.Prepare();
                if (string.IsNullOrWhiteSpace(spec.User) ||
                    spec.JumpHosts?.Any(h => string.IsNullOrWhiteSpace(h.User)) == true)
                {
                    login.Revoke();
                    throw new InvalidDataException("Save a username for the SSH connection and each jump host before using this route.");
                }
            }

            SshShell? shell = null;
            try
            {
                SshOptions Options(StartSpec part, TunnelHop hop, SshJump[]? jumps = null) =>
                    new(part.Host, part.Port, part.User)
                    {
                        LoginAgent = part.LoginAgent ? hop : null, RequirePostQuantum = part.PqOnly, JumpHosts = jumps ?? []
                    };
                var hops = (spec.JumpHosts ?? []).Select((part, i) =>
                {
                    var hop = new TunnelHop(owner, login, i + 1);
                    return new SshJump(Options(part, hop), hop);
                }).ToArray();
                var target = new TunnelHop(owner, login, 0);
                shell = await SshShell.ConnectTunnelAsync(Options(spec, target, hops), target, token);
                login.Ready();
                var api = new Uri(profile.Selected.Server);
                var forward = await shell.ForwardLocalAsync(0, api.IdnHost, api.Port, token);
                return new(login, shell, forward);
            }
            catch
            {
                login.Revoke();
                if (shell != null) await shell.DisposeAsync();
                throw new InvalidDataException("SSH route failed. Verify the host key, saved login and forwarding permission.");
            }
        }

        public void Dispose()
        {
            login.Revoke();
            _ = CloseAsync();
        }

        private async Task CloseAsync()
        {
            try { await forward.DisposeAsync(); }
            finally { await ssh.DisposeAsync(); }
        }
    }
}
