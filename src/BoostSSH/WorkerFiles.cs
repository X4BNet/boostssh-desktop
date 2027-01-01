using BoostSSH.Transport;
using System.Text.Json;
using System.Threading.Channels;

namespace BoostSSH;

internal sealed record FileTransfer(string Local, string Remote);

/// <summary>Transfers stay with the transport if its view closes or moves. Requests are executed
/// exactly once. The desktop can query the latest outcome again after it restarts.</summary>
internal sealed class WorkerFiles(Link link) : IAsyncDisposable
{
    internal readonly Channel<Packet> Requests = Channel.CreateBounded<Packet>(8);
    private readonly Dictionary<int, LocalForward> listeners = [];
    private Packet? lastStatus;
    public async Task Execute(IShell shell, CancellationToken ct)
    {
        await foreach (var message in Requests.Reader.ReadAllAsync(ct))
        {
            if (message.Kind == Op.ResumeFiles)
            {
                if (lastStatus != null) await link.Send(lastStatus, ct);
                continue;
            }
            Packet result;
            try
            {
                if (shell is not SshSession session) throw new InvalidOperationException("Files and forwarding require SSH.");
                result = await Execute(session.Ssh, message, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = new(Op.Result, Text: e.Message, A: -1, Request: message.Request);
            }
            if (message.Kind is Op.Download or Op.Upload or Op.Forward or Op.StopForward) lastStatus = result;
            await link.Send(result, ct);
        }
    }

    private async Task<Packet> Execute(SshShell ssh, Packet msg, CancellationToken ct)
    {
        switch (msg.Kind)
        {
            case Op.Forward:
                if (listeners.ContainsKey(msg.A)) throw new IOException("This port is already in use.");
                var tunnel = await ssh.ForwardLocalAsync(msg.A, msg.Text!, msg.B, ct);
                listeners.Add(tunnel.Port, tunnel);
                return new(Op.Result, Text: $"Listening on 127.0.0.1:{tunnel.Port}", Request: msg.Request);
            case Op.StopForward:
                if (!listeners.Remove(msg.A, out var existing)) throw new IOException("This port is not active.");
                await existing.DisposeAsync();
                return new(Op.Result, Text: $"Port {msg.A} stopped", Request: msg.Request);
            case Op.ListForwards:
                return new(Op.Result, Data: JsonSerializer.SerializeToUtf8Bytes(listeners.Keys.ToArray(), WorkerJson.Default.Int32Array), Request: msg.Request);
        }
        await using var channel = await ssh.OpenSftpAsync(ct);
        if (msg.Kind == Op.Files)
        {
            var listing = await channel.ListAsync(msg.Text ?? ".", ct);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(listing, WorkerJson.Default.IReadOnlyListSshFileEntry);
            if (data.Length > Link.Limit / 2) throw new IOException("Directory too large for this view.");
            return new(Op.Result, Data: data, Request: msg.Request);
        }
        var file = JsonSerializer.Deserialize(msg.Data!, WorkerJson.Default.FileTransfer)!;
        if (msg.Kind == Op.Download)
            await AtomicFile.Write(file.Local, target => channel.DownloadAsync(file.Remote, target, ct), false);
        else if (msg.Kind == Op.Upload)
        {
            await using var input = File.OpenRead(file.Local);
            await channel.UploadAsync(file.Remote, input, ct);
        }
        else throw new InvalidDataException();
        return new(Op.Result, Text: $"Completed · {file.Remote}", Request: msg.Request);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var forward in listeners.Values) await forward.DisposeAsync();
    }
}

internal static class AtomicFile
{
    public static async Task Write(string path, Func<Stream, Task> write, bool overwrite)
    {
        // Keep the staging name short even when the destination is near the filename limit.
        path = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(path) ?? throw new IOException("Choose a file destination."),
            $".boostssh-{Guid.NewGuid():N}.partial");
        bool created = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await write(output);
            }
            File.Move(temp, path, overwrite);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }
}
