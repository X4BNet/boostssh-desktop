using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed partial class CredentialBroker
{
    // An entry exists only after atomic redemption. Never accept an identity,
    // a host or an agent payload from the desktop as a worker operation.
    internal bool DesktopReply(Packet answer) => connections.TryGetValue(answer.Id, out var session)
        && session.Approve(answer);

    internal bool PermitWorker(Guid id) => connections.TryGetValue(id, out var login) && login.Live;

    internal async Task<bool> HandleWorker(Link worker, Packet packet)
    {
        if (!connections.TryGetValue(packet.Id, out var login)) return false;
        switch (packet.Kind)
        {
            case Op.AskHost:
                if (login.ObserveHost(packet)) return false;
                await worker.Send(new(Op.Answer, Request: packet.Request));
                return true;
            case Op.Password:
                var password = login.Password(packet.B);
                if (password == "") return false;
                await worker.Send(new(Op.Answer, Text: password, Request: packet.Request));
                return true;
            case Op.Ready: login.Ready(); return false;
            case Op.AgentLogin or Op.AgentForward:
                _ = AnswerAgent(worker, login, packet);
                return true;
            default: return false;
        }
    }

    private readonly SemaphoreSlim signing = new(8, 8);
    private async Task AnswerAgent(Link worker, BrokerLogin login, Packet request)
    {
        byte[] response = [5];
        try
        {
            if (request.Data is { Length: > 0 and <= AgentCodec.Limit } && await signing.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                try { response = await Task.Run(() => login.Reply(request)); }
                finally { signing.Release(); }
            }
        }
        catch (Exception ex) { Paths.Log(ex); }
        try { await worker.Send(new(Op.AgentResponse, Request: request.Request, Data: response)); }
        catch (System.Threading.Channels.ChannelClosedException) { }
    }

    internal sealed class BrokerLogin(CredentialBroker broker, LoginRequest request)
    {
        private sealed class Hop(SyncedConnection target, SyncedIdentity? identity)
        {
            internal SyncedConnection Target => target;
            internal SyncedIdentity? Identity = identity;
            internal string? Entered;
            internal AgentCodec? Signer;
            internal bool PasswordUsed;
            internal int SignerPhase;
            internal Guid Challenge;
            internal volatile bool Approved;
            internal string? PublicKey, Algorithm;
        }

        private Hop[] hops = [];
        private volatile bool revoked, ready;
        private bool savedTarget;
        private TeamView? shared;
        private SessionForward? forwarded;

        internal Task PrepareForward(CancellationToken token) =>
            forwarded?.Prepare(token) ?? Task.FromException(new InvalidOperationException("Forwarding permission changed. Reconnect."));

        internal void RevalidateForward()
        {
            if (forwarded != null && !ValidRoute()) Interlocked.Exchange(ref forwarded, null)?.Dispose();
        }

        internal void Withdraw(string id, string? collection)
        {
            if (request.Target.Id == id && request.Collection == collection)
                Interlocked.Exchange(ref forwarded, null)?.Dispose();
        }
        internal bool Live => !revoked && !broker.locked;
        private SyncState State => broker.Account.State;
        private TeamView? CurrentTeam => request.Collection == null ? null : broker.teams.GetValueOrDefault(request.Collection);
        private IReadOnlyList<SyncedConnection> Available => CurrentTeam?.Connections ?? State.Connections;

        internal void Revoke()
        {
            revoked = true;
            Interlocked.Exchange(ref forwarded, null)?.Dispose();
            Ready();
        }

        internal void Ready()
        {
            ready = true;
            foreach (var hop in hops)
            {
                hop.Identity = null;
                hop.Entered = null;
                hop.Signer = null;
            }
        }

        private SyncedIdentity? Lookup(string? id) => id == null ? null :
            State.Identities.SingleOrDefault(x => x.Id == id) ?? CurrentTeam?.Identities.SingleOrDefault(x => x.Id == id);

        internal StartSpec Prepare()
        {
            if (request.Collection != null)
            {
                shared = CurrentTeam;
                if (shared?.Collection.Id != request.Collection) throw new InvalidOperationException("Refresh this collection first.");
            }
            var p = request.Target;
            var saved = Available.SingleOrDefault(c => c.Id == p.Id);
            savedTarget = saved != null;
            if (saved == null)
            {
                if (shared != null || p.IdentityId != null || p.ViaId != null || p.SnippetId != null)
                    throw new InvalidOperationException("Choose an existing saved connection.");
            }
            else if ((shared?.BlockedConnections ?? State.BlockedConnections).Contains(p.Id) ||
                     saved != p && !(saved.Username.Length == 0 && saved with { Username = p.Username } == p))
                throw new InvalidOperationException("The saved connection changed. Review it again.");
            bool pq = broker.store.Get<Preferences>("options")?.PqOnly == true;
            var route = App.Route(p, Available);
            hops = new[] { p }.Concat(route).Select(c => new Hop(c, Lookup(c.IdentityId))).ToArray();
            if (saved != null && p.Protocol == "ssh" && p.Username == saved.Username) forwarded = broker.Forwarding(saved, shared, ValidRoute);
            var terminal = TerminalPreferences.Read(State, 15, saved?.Id);
            StartSpec Spec(Hop hop) => new(hop.Target.Host, hop.Target.Port, hop.Target.Username, hop.Target.Protocol,
                PqOnly: pq, LoginAgent: !string.IsNullOrWhiteSpace(hop.Identity?.PrivateKey),
                TerminalType: hop.Target.Protocol == "ssh" ? terminal.Type : "xterm-256color",
                Utf8: hop.Target.Protocol is not ("ssh" or "telnet") || terminal.Utf8, Theme: terminal.Theme);
            return Spec(hops[0]) with
            {
                JumpHosts = hops.Skip(1).Select(Spec).ToArray(), MoshCommand = p.MoshCommand,
                Startup = request.Startup, Forwards = request.Forwards, ForwardAgent = forwarded != null
            };
        }

        private bool ValidRoute()
        {
            var team = CurrentTeam;
            if (!Live || shared?.Collection != team?.Collection) return false;
            var available = Available;
            foreach (var hop in hops)
            {
                var current = available.SingleOrDefault(c => c.Id == hop.Target.Id);
                if (current == null)
                {
                    if (savedTarget) return false;
                    continue;
                }
                if (current != hop.Target && !(current.Username.Length == 0 && current with { Username = hop.Target.Username } == hop.Target))
                    return false;
                if ((team?.BlockedConnections ?? State.BlockedConnections).Contains(current.Id)) return false;
                if (hop.PublicKey != null && !Trusted(hop)) return false;
            }
            return true;
        }

        private bool Trusted(Hop hop)
        {
            string endpoint = App.Canonical(hop.Target.Host, hop.Target.Port);
            var known = State.Hosts.Where(h => h.Hostname.Equals(endpoint, StringComparison.OrdinalIgnoreCase)).ToList();
            return known.Count == 0 || known.Any(h => h.Type == hop.Algorithm && h.Key == hop.PublicKey);
        }

        internal bool ObserveHost(Packet message)
        {
            if (!Live || ready || (uint)message.B >= (uint)hops.Length || message.Request == Guid.Empty) return false;
            var hop = hops[message.B];
            if (message.Text != hop.Target.Host || message.A != hop.Target.Port) return false;
            var values = JsonSerializer.Deserialize<string[]>(message.Data!);
            if (values is not [{Length: > 0}, {Length: > 0}, _]) return false;
            hop.Algorithm = values[0];
            hop.PublicKey = values[1];
            hop.Challenge = message.Request;
            hop.Approved = false;
            return true;
        }

        internal bool Approve(Packet answer)
        {
            if (answer.Request == Guid.Empty || !Live) return false;
            var hop = hops.FirstOrDefault(h => h.Challenge == answer.Request);
            if (hop == null) return true;
            hop.Challenge = default;
            if (answer.Text == null) return true;
            return hop.Approved = answer.Text is "once" or "save" && Trusted(hop);
        }

        private bool CanAuthenticate(int index, out Hop hop)
        {
            hop = null!;
            if (ready || (uint)index >= (uint)hops.Length || !ValidRoute()) return false;
            hop = hops[index];
            return hop.Approved && Lookup(hop.Target.IdentityId) == hop.Identity;
        }

        internal string? Password(int index)
        {
            if (!CanAuthenticate(index, out var hop) || hop.PasswordUsed) return null;
            hop.PasswordUsed = true;
            return hop.Identity?.Password ?? "";
        }

        internal async Task<byte[]> Reply(Packet message)
        {
            var input = message.Data!;
            if (message.Kind == Op.AgentForward)
            {
                var agent = forwarded;
                if (agent == null || !hops[0].Approved || !ValidRoute()) return [5];
                var result = await agent.Reply(input);
                return Live && forwarded == agent ? result : [5];
            }
            if (!CanAuthenticate(message.B, out var hop) || hop.Identity is not { } login) return [5];
            SyncedIdentity Current() => hop.Entered == null ? login : login with { Passphrase = hop.Entered };
            AgentCodec Create() => AgentCodec.Create([Current()], id => CanAuthenticate(message.B, out _) ? Current() : null);
            if (input is not [11])
            {
                if (Interlocked.CompareExchange(ref hop.SignerPhase, 2, 1) != 1 || hop.Signer is not { } signer)
                    return [5];
                try { Transport.SshShell.ValidateLoginRequest(input, hop.Target.Username, signer.Keys.Single().Blob, hop.PublicKey); }
                catch (InvalidDataException) { return [5]; }
                var signed = signer.Reply(input);
                return CanAuthenticate(message.B, out _) ? signed : [5];
            }
            if (Interlocked.CompareExchange(ref hop.SignerPhase, -1, 0) != 0) return [5];
            if (hop.Signer == null)
            {
                try { hop.Signer = Create(); }
                catch (InvalidOperationException) when (login.Passphrase.Length == 0 && broker.channel != null)
                {
                    hop.Entered = await broker.channel.Request<string?>("passphrase", login.Name);
                    if (hop.Entered == null || !Live) return [5];
                    hop.Signer = Create();
                }
            }
            if (!CanAuthenticate(message.B, out _) || hop.Signer is not { } unlocked) return [5];
            var keys = unlocked.Reply(input);
            Interlocked.Exchange(ref hop.SignerPhase, 1);
            return keys;
        }
    }
}
