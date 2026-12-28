using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH;

// The dedicated control connection cannot be forwarded as a worker command.
// Both ends validate the process on their independently authenticated link.
internal sealed class BrokerChannel(Link link) : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<Packet>> waiting = new();
    private readonly SemaphoreSlim capacity = new(24, 24);
    internal CancellationToken Closed => lifetime.Token;

    internal static async Task<BrokerChannel> Host(Link desktop, Process child, CancellationToken ct)
    {
        string name = $"BoostSSH.Control.{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await desktop.Send(new(Op.Control, Text: name), timeout.Token);
            await server.WaitForConnectionAsync(timeout.Token);
            if (child.HasExited || !ProcessPlatform.Current.IsPeer(server, child.Id)) throw new UnauthorizedAccessException();
            return new(new Link(server));
        }
        catch { server.Dispose(); throw; }
    }

    internal static BrokerChannel Connect(Link hub, int parent)
    {
        if (hub.Read().GetAwaiter().GetResult() is not { Kind: Op.Control, Text: { } pipe })
            throw new InvalidDataException();
        return new(Link.Connect(pipe, parent));
    }

    internal T Call<T>(string method, object? argument = null) =>
        Request<T>(method, argument).GetAwaiter().GetResult();

    internal async Task<T> Request<T>(string method, object? argument = null, CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Closed, token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var id = Guid.NewGuid();
        var done = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = done;
        try
        {
            await link.Send(new(Op.Call, Text: method, Request: id, Data: Encode(argument)), deadline.Token).ConfigureAwait(false);
            var packet = await done.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (packet.Text != null) throw new InvalidOperationException(packet.Text);
            return JsonSerializer.Deserialize<T>(packet.Data!)!;
        }
        finally { waiting.TryRemove(id, out _); }
    }

    private static byte[] Encode(object? value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > (Link.Limit - 1024) * 3 / 4)
            throw new InvalidDataException("The profile is too large for this control request.");
        return bytes;
    }

    internal void Listen(Func<string, JsonElement, Task<object?>> handle) => _ = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                var message = await link.Read(Closed);
                if (message.Kind == Op.Reply)
                {
                    if (waiting.TryGetValue(message.Request, out var response)) response.TrySetResult(message);
                    continue;
                }
                if (message.Kind != Op.Call || !capacity.Wait(0)) throw new InvalidDataException();
                _ = Respond(message, handle);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
            or JsonException or InvalidDataException) { }
        finally { Dispose(); }
    });

    private async Task Respond(Packet call, Func<string, JsonElement, Task<object?>> handle)
    {
        try
        {
            Packet result;
            try
            {
                using var input = JsonDocument.Parse(call.Data!);
                var value = await handle(call.Text!, input.RootElement);
                result = new(Op.Reply, Request: call.Request, Data: Encode(value));
            }
            catch (Exception ex)
            {
                string reason = ex is InvalidOperationException or InvalidDataException or FormatException
                    ? ex.Message : ex is OperationCanceledException ? "Cancelled." : "The broker could not complete this request.";
                result = new(Op.Reply, Text: reason, Request: call.Request);
            }
            await link.Send(result, Closed);
        }
        catch (Exception) when (Closed.IsCancellationRequested) { }
        finally
        {
            capacity.Release();
            if (call.Data != null) CryptographicOperations.ZeroMemory(call.Data);
        }
    }

    public void Dispose()
    {
        if (!Closed.IsCancellationRequested) lifetime.Cancel();
        link.Dispose();
    }
}

internal sealed record ProfileSetting(string Name, byte[]? Value = null);
internal sealed record AccountView(byte[] Data, bool Linked, string Status, bool CanSignOut, long Revision, bool Pending = false);
internal sealed record VaultSelection(DriveVault? Vault, string Code);
internal sealed record SyncRequest(bool Interactive, bool Choose, string? Recovery);
internal sealed record BackupRequest(string File, string Password, bool Export);
internal sealed record TeamRequest(string Action, string Id, string? Name = null, string? Code = null, bool Include = false, long Revision = 0);
internal sealed record CollectionView(TeamCollection Collection, bool CanEdit, SyncedConnection[] Connections,
    SyncedIdentity[] Identities, SyncedSnippet[] Snippets, HashSet<string> BlockedConnections)
{
    // Only these display fields cross the control channel, including for shared clusters.
    public SyncedConnection[] Clusters { get; init; } = [];
    internal static SyncedConnection Cluster(SyncState.ClusterRecord cluster) =>
        new(cluster.Row.Id, cluster.Row.Get("name")!, cluster.Row.Get("server")!, Protocol: "kubernetes");

    public static CollectionView From(TeamView view) => new(view.Collection, view.CanEdit, [..view.Connections],
        view.Identities.Select(i => new SyncedIdentity(i.Id, i.Name, i.Username, SnippetId:i.SnippetId)).ToArray(),
        [..view.Snippets], [..view.BlockedConnections, ..view.KubernetesProfiles.Where(p => p.Conflict).Select(p => p.Row.Id)])
        { Clusters = view.KubernetesProfiles.Select(Cluster).ToArray() };
}
internal sealed record EditBatch(long Revision, WindowEdit[] Changes);
internal sealed record WindowEdit(string Type, JsonElement Value)
{
    internal static WindowEdit Capture(object value) => new(value.GetType().Name, JsonSerializer.SerializeToElement(value));
    internal void Apply(SyncState state, Action<string, string>? retained = null)
    {
        switch (Type)
        {
            case nameof(SyncedIdentity):
                var identity = Value.Deserialize<SyncedIdentity>()!;
                state.Upsert(state.RestoreFields(identity, source => retained?.Invoke(identity.Id, source)));
                break;
            case nameof(SyncedConnection): state.Upsert(Value.Deserialize<SyncedConnection>()!); break;
            case nameof(SyncedForward): state.Upsert(Value.Deserialize<SyncedForward>()!); break;
            case nameof(SyncedGroup): state.Upsert(Value.Deserialize<SyncedGroup>()!); break;
            case nameof(SyncedSnippet): state.Upsert(Value.Deserialize<SyncedSnippet>()!); break;
            case nameof(SyncedHost): state.Upsert(Value.Deserialize<SyncedHost>()!); break;
            case nameof(PreferenceChange):
                var pref = Value.Deserialize<PreferenceChange>()!;
                state.SetPreference(pref.Name, pref.Value);
                break;
            case nameof(RecordRemoval):
                var remove = Value.Deserialize<RecordRemoval>()!;
                switch (remove.Kind)
                {
                    case "connection": state.DeleteConnection(remove.Id); break;
                    case "collection": state.LeaveCollection(remove.Id); break;
                    case "forward": state.DeleteForward(remove.Id); break;
                    default: throw new InvalidDataException();
                }
                break;
            case nameof(ConflictDecision):
                var resolution = Value.Deserialize<ConflictDecision>()!;
                state.Resolve(resolution.Reviewed, resolution.Dot);
                break;
            default: throw new InvalidDataException("Unknown profile edit.");
        }
    }
}
