using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BoostSSH.Protection;

namespace BoostSSH.Kubernetes;

/// <summary>One upstream session owned by the broker. The window only gets an opaque handle.</summary>
internal sealed partial class EngineSession : IDisposable
{
    private readonly Process process;
    private readonly OperationFolder folder;
    private readonly ConcurrentDictionary<Guid, Pending> requests = new();
    private readonly ManifestReviews reviews = new();
    private readonly SemaphoreSlim write = new(1);
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationToken lifetime;
    private volatile string[] secrets;
    private readonly IDisposable? route;
    private int stopped;
    internal Guid ProfileId { get; }
    internal string? RouteId { get; }

    internal LiveClusterStream[] ActiveStreams => requests.Values.Where(p => p.Open && p.Live != null)
        .Select(p => p.Live!).ToArray();

    internal void DisconnectWindow()
    {
        reviews.Clear();
        foreach (var (id, p) in requests)
        {
            if (p.Open && p.Live != null) continue;
            if (!requests.TryRemove(id, out _)) continue;
            p.Queue.Writer.TryComplete();
            _ = CancelAbandoned(id);
        }
    }

    private async Task CancelAbandoned(Guid id)
    {
        try { await Send(new { id, op = "cancel" }, lifetime); }
        catch (Exception) { }
    }

    private sealed class Pending(string kind)
    {
        internal readonly string Kind = kind;
        internal JsonObject? Draft;
        internal readonly Channel<WorkspaceFrame> Queue = Channel.CreateBounded<WorkspaceFrame>(32);
        internal int Reading;
        internal volatile bool Open;
        internal volatile LiveClusterStream? Live;
    }

    private EngineSession(Process process, OperationFolder folder, LocalProfile profile, IDisposable? route, string? dialAddress)
    {
        this.process = process;
        this.folder = folder;
        this.route = route;
        lifetime = closed.Token;
        ProfileId = profile.Id;
        RouteId = profile.SshConnectionId;
        var context = profile.Selected;
        cliContext = context;
        cliDialAddress = dialAddress;
        secrets = new[] { context.Token, context.Key, context.Certificate, Pem(context.Key), Pem(context.Certificate) }
            .Where(x => !string.IsNullOrEmpty(x)).OfType<string>().ToArray();
        _ = Task.Run(Receive);
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, lifetime);
    }

    private static string? Pem(string? data) =>
        string.IsNullOrEmpty(data) ? null : Encoding.UTF8.GetString(Convert.FromBase64String(data));

    internal static async Task<EngineSession> Start(FileStream image, string root, LocalProfile profile,
        string? dialAddress, IDisposable? route, CancellationToken token, Func<FileStream>? openKubectl = null)
    {
        var folder = new OperationFolder(root);
        EngineSession? session = null;
        Process? child = null;
        try
        {
            var context = profile.Selected;
            var info = ClusterActions.StartInfo(VerifiedExecutable.LaunchPath(image), folder, [], includeConfig: false);
            info.StandardInputEncoding = new UTF8Encoding(false);
            info.StandardOutputEncoding = Encoding.UTF8;
            child = Process.Start(info) ?? throw new InvalidDataException("The Kubernetes engine could not start.");
            session = new EngineSession(child, folder, profile, route, dialAddress) { OpenKubectl = openKubectl };
            var args = new JsonObject
            {
                ["server"] = context.Server, ["ca"] = Pem(context.Authority), ["token"] = context.Token,
                ["certificate"] = Pem(context.Certificate), ["key"] = Pem(context.Key),
                ["serverName"] = context.TlsName, ["insecure"] = context.Insecure, ["dialAddress"] = dialAddress
            };
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(40));
            (await session.Begin(new(Guid.Empty, Guid.NewGuid(), "open", args), startup.Token)).Checked();
            token.ThrowIfCancellationRequested();
            return session;
        }
        catch
        {
            if (session != null) session.Dispose();
            else
            {
                if (child != null) StopProcess(child);
                folder.Dispose();
            }
            throw;
        }
    }

    private async Task Receive()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync(lifetime) is { } text)
            {
                if (text.Length > 34 * 1024 * 1024) break;
                using var doc = JsonDocument.Parse(text, new() { MaxDepth = 128 });
                var root = doc.RootElement;
                if (!Guid.TryParse(root.GetProperty("id").GetString(), out var id) || !requests.TryGetValue(id, out var pending)) continue;
                WorkspaceFrame frame;
                if (root.TryGetProperty("error", out var error))
                    frame = new("error", Error: Describe(error.GetString()));
                else if (root.TryGetProperty("event", out var kind))
                {
                    var evt = kind.GetString();
                    if (evt == "open")
                    {
                        if (pending.Live is { } live && root.TryGetProperty("port", out var p))
                            pending.Live = live with { Port = p.GetInt32() };
                        pending.Open = true;
                    }
                    byte[]? bytes = root.TryGetProperty("data", out var data) ? data.GetBytesFromBase64() : null;
                    if (bytes?.Length > ClusterProtocol.ChunkSize) break;
                    frame = new(evt!, Data: bytes, Port: root.TryGetProperty("port", out var port) ? port.GetInt32() : 0);
                }
                else if (text.Length > ClusterProtocol.MaxResponse || Encoding.UTF8.GetByteCount(text) > ClusterProtocol.MaxResponse)
                    frame = new("error", Error: "Result is too large. Narrow the selection or use a file transfer.");
                else
                {
                    var payload = root.GetProperty("result").GetRawText();
                    frame = secrets.Any(s => payload.Contains(JsonSerializer.Serialize(s)[1..^1], StringComparison.Ordinal)
                        || payload.Contains(s, StringComparison.Ordinal))
                        ? new("error", Error: "The server echoed private authentication data. Output suppressed.")
                        : new("result", JsonNode.Parse(payload));
                }
                // A detached terminal must stop appearing in recovery as soon as
                // the worker reports its exit, even when nobody drains the queue.
                if (frame.Complete) pending.Open = false;
                // Backpressure is bounded so slow consumers cannot grow an unlimited queue.
                if (!pending.Queue.Writer.TryWrite(frame))
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    wait.CancelAfter(TimeSpan.FromSeconds(3));
                    try { await pending.Queue.Writer.WriteAsync(frame, wait.Token); }
                    catch (ChannelClosedException) { continue; }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                    {
                        pending.Open = false;
                        pending.Queue.Writer.TryComplete(new IOException("Stream fell behind."));
                        await Send(new { id, op = "cancel" }, lifetime);
                    }
                }
                if (frame.Complete) pending.Queue.Writer.TryComplete();
            }
        }
        catch (Exception) { /* never return private process diagnostics to the window */ }
        finally { Dispose(); }
    }

    internal static string Describe(string? error)
    {
        var s = error?.ToLowerInvariant() ?? "";
        if (s.Contains("forbidden") || s.Contains("denied")) return "Access denied. Check permissions on the selected resource.";
        if (s.Contains("unauthorized") || s.Contains("expired")) return "Authentication expired or was refused. Reopen the connection.";
        if (s.Contains("conflict") || s.Contains("changed") || s.Contains("stale")) return "Target changed. Refresh and review it again.";
        if (s.Contains("certificate") || s.Contains("tls")) return "TLS verification failed. Check the server, name and CA.";
        if (s.Contains("not found")) return "Resource not found. Refresh the list.";
        if (s.Contains("timeout") || s.Contains("deadline")) return "The operation timed out. Check its outcome before trying again.";
        if (s.Contains("cancel")) return "Operation cancelled.";
        return "Kubernetes operation failed. Check the target, authentication, network and permissions.";
    }

    private async Task Send(object message, CancellationToken token)
    {
        var json = JsonSerializer.Serialize(message);
        await write.WaitAsync(token);
        try
        {
            // Never abandon a partial frame. Only the session lifetime interrupts a broken pipe.
            await process.StandardInput.WriteLineAsync(json.AsMemory(), lifetime);
            await process.StandardInput.FlushAsync(lifetime);
        }
        finally { write.Release(); }
    }

    private async Task<WorkspaceFrame> Begin(WorkspaceMessage message, CancellationToken token)
    {
        var id = message.Request;
        var pending = new Pending(message.Operation);
        if (message.Operation is "apply" or "edit")
        {
            if (message.Args["dryRun"]?.GetValue<bool>() == true) pending.Draft = message.Args.Copy();
            else reviews.Consume(message.Operation, message.Args);
        }
        if (message.Operation is "exec" or "forward")
        {
            var a = message.Args;
            pending.Live = new(id, message.Operation, a.Str("namespace"),
                a.Str("pod") is { Length: > 0 } pod ? pod : a.Str("service"),
                a.Str("uid"), a.Str("container"), a["attach"]?.GetValue<bool>() == true, 0);
        }
        if (requests.Count >= 32 || !requests.TryAdd(id, pending))
            throw new InvalidDataException("Too many active operations. Close an unused view.");
        try
        {
            await Send(new { id, op = message.Operation, args = message.Args }, token);
            return await Next(id, pending, token);
        }
        catch { requests.TryRemove(id, out _); throw; }
    }

    private async Task<WorkspaceFrame> Next(Guid id, Pending pending, CancellationToken token)
    {
        if (Interlocked.Exchange(ref pending.Reading, 1) != 0)
            throw new InvalidDataException("Already reading this stream.");
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
            wait.CancelAfter(TimeSpan.FromSeconds(20));
            WorkspaceFrame frame;
            try { frame = await pending.Queue.Reader.ReadAsync(wait.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
            { return new("waiting"); }
            catch (ChannelClosedException)
            { frame = new("error", Error: "The stream was interrupted. Check the target before continuing."); }
            if (frame.Complete) requests.TryRemove(id, out _);
            if (frame.Event == "result" && pending.Draft != null)
                reviews.Record(pending.Kind, pending.Draft, frame.Result);
            return frame;
        }
        finally { pending.Reading = 0; }
    }

    internal async Task<WorkspaceFrame> Exchange(WorkspaceMessage message, CancellationToken token)
    {
        var id = message.Request;
        var op = message.Operation;
        lifetime.ThrowIfCancellationRequested();
        switch (op)
        {
            case "layout":
                // Recovery metadata belongs to the open stream in this broker.
                // It must never reach the engine, the cluster or saved preferences.
                token.ThrowIfCancellationRequested();
                if (!requests.TryGetValue(id, out var target) || !target.Open ||
                    target.Live is not { Kind: "exec" } terminal)
                    throw new InvalidDataException("The container terminal is not open.");
                if (message.Placement is not { IsValid: true } place)
                    throw new InvalidDataException("Invalid terminal placement.");
                target.Live = terminal with { Placement = place };
                break;
            case "kubectl":
                await RefreshBeforeRequest(token);
                return await RunConsoleCommand(message, token);
            case "cancel":
                if (consoleCommands.TryGetValue(id, out var running))
                {
                    try { running.Cancel(); } catch (ObjectDisposedException) { }
                    return new("ok");
                }
                if (requests.TryRemove(id, out var removed))
                {
                    removed.Queue.Writer.TryComplete();
                    await Send(new { id, op }, token);
                }
                break;
            case "next": case "write": case "resize": case "eof":
                if (!requests.TryGetValue(id, out var active)) throw new InvalidDataException("Session has ended.");
                if (op == "next") return await Next(id, active, token);
                if (!active.Open || active.Kind is not ("exec" or "upload") ||
                    op == "resize" && (active.Kind != "exec" || message.Columns is < 1 or > 4096 || message.Rows is < 1 or > 4096) ||
                    op == "write" && message.Data?.Length is not (> 0 and <= ClusterProtocol.ChunkSize))
                    throw new InvalidDataException("Invalid stream input.");
                await Send(new { id, op, data = message.Data, columns = message.Columns, rows = message.Rows }, token);
                break;
            default:
                ClusterProtocol.Validate(message);
                if (message.Operation is not ("format" or "validate" or "info"))
                    await RefreshBeforeRequest(token);
                return await Begin(message, token);
        }
        return new("ok");
    }

    private static void StopProcess(Process child)
    {
        try
        {
            if (child.HasExited) return;
            child.Kill(entireProcessTree: true);
            // Kill is asynchronous. On Windows the engine still holds its
            // working directory open until termination actually completes.
            child.WaitForExit(5000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception
            or NotSupportedException or AggregateException) { /* The process may have exited concurrently. */ }
        finally { child.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        closed.Cancel();
        Renewal?.Dispose();
        foreach (var pending in requests.Values)
        {
            pending.Open = false;
            pending.Queue.Writer.TryComplete();
        }
        StopProcess(process);
        route?.Dispose();
        try { folder.Dispose(); } catch (IOException) { }
        closed.Dispose();
    }
}
