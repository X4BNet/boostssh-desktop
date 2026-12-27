using System.IO.Pipes;
using System.Text.Json;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

/// <summary>Approval ends at lock, a policy change or a desktop restart,
/// even if the supervisor keeps SSH sessions alive.</summary>
internal sealed class McpAssistant(App app, TimeSpan? reviewTimeout = null) : IDisposable
{
    private readonly List<McpClientSession> clients = [];
    private readonly SemaphoreSlim prompt = new(1, 1);
    private CancellationTokenSource? listening;
    private string? endpoint;
    private bool suspended;
    internal McpSettings Settings { get; private set; } = McpSettings.Off;
    internal McpActions Actions { get; } = new(app);
    internal IReadOnlyList<McpClientSession> Clients => clients;
    internal void Add(McpClientSession session) => clients.Add(session);

    internal void Start(string? name = null)
    {
        Settings = app.Store.Get<McpSettings>("mcp") ?? McpSettings.Off;
        endpoint = name ?? McpWire.Name;
        Resume();
    }

    internal void Apply(McpSettings options)
    {
        var next = options.Reviewed();
        if (Settings.Enabled == next.Enabled && Settings.DefaultAccess == next.DefaultAccess &&
            Settings.Rules.SequenceEqual(next.Rules) && Settings.Aliases.SequenceEqual(next.Aliases)) return;
        app.Store.Set("mcp", next);
        Stop();
        Settings = next;
        Listen();
    }

    internal void Resume()
    {
        suspended = false;
        Listen();
    }

    internal void Suspend()
    {
        suspended = true;
        Stop();
    }

    private void Listen()
    {
        if (endpoint == null || !Settings.Enabled || suspended || listening != null) return;
        listening = new CancellationTokenSource();
        var ct = listening.Token;
        var name = endpoint;
        var policy = Settings;
        _ = Task.Run(() => Accept(name, policy, ct));
    }

    private void Stop()
    {
        listening?.Cancel();
        listening?.Dispose();
        listening = null;
        foreach (var client in clients.ToArray()) client.Dispose();
        clients.Clear();
    }

    public void Dispose()
    {
        endpoint = null;
        Stop();
    }

    private async Task Accept(string name, McpSettings policy, CancellationToken ct)
    {
        using var capacity = new SemaphoreSlim(8);
        List<Task> handlers = [];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await capacity.WaitAsync(ct);
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, McpWire.Options);
                    await server.WaitForConnectionAsync(ct);
                    handlers.RemoveAll(task => task.IsCompleted);
                    handlers.Add(Handle(server, policy, capacity, ct));
                    server = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    capacity.Release();
                    await Task.Delay(500, ct);
                }
                finally { server?.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { await Task.WhenAll(handlers); }
    }

    private async Task Handle(NamedPipeServerStream pipe, McpSettings policy, SemaphoreSlim capacity, CancellationToken stop)
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = closed.Token;
        McpClientSession? session = null;
        try
        {
            using var caller = McpCaller.Inspect(pipe);
            var access = policy.Decide(caller.Path, caller.Started);
            var read = McpWire.Read<McpRequest>(pipe, ct);
            while (!ct.IsCancellationRequested)
            {
                var request = await read;
                if (!McpStdio.Valid(request) || !caller.Alive || access == McpAccess.Never)
                {
                    await McpWire.Send(pipe, new McpReply("denied"), ct);
                    return;
                }
                // The adapter serializes calls. A disconnect while waiting for
                // approval cancels the pending UI.
                read = McpWire.Read<McpRequest>(pipe, ct);
                using var call = CancellationTokenSource.CreateLinkedTokenSource(ct);
                call.CancelAfter(reviewTimeout ?? TimeSpan.FromSeconds(50));
                var token = call.Token;
                async Task<McpReply> Dispatch()
                {
                    token.ThrowIfCancellationRequested();
                    if (session == null)
                    {
                        if (access == McpAccess.Prompt && !await Approve(caller, token))
                            return new("denied");
                        token.ThrowIfCancellationRequested();
                        if (!caller.Alive) return new("denied");
                        session = new($"{Path.GetFileName(caller.Path)} (PID {caller.Pid}, bridge {caller.BridgeId})");
                        Add(session);
                    }
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, session.Closed);
                    return await Actions.Execute(session, request, lifetime.Token);
                }
                var action = Dispatcher.UIThread.InvokeAsync(Dispatch);
                if (await Task.WhenAny(action, read) == read) call.Cancel();
                McpReply reply;
                try { reply = await action; }
                catch (OperationCanceledException) when (token.IsCancellationRequested && !read.IsCompleted && !ct.IsCancellationRequested)
                {
                    // The review expired while the client was still waiting.
                    reply = new("timed_out");
                }
                if (read.IsCompleted) return;
                await McpWire.Send(pipe, reply, ct);
                if (reply.State is "denied" or "timed_out") return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or OperationCanceledException or System.ComponentModel.Win32Exception or JsonException
            or InvalidDataException or NotSupportedException) { }
        finally
        {
            closed.Cancel();
            pipe.Dispose();
            if (session != null)
            {
                session.Dispose();
                Dispatcher.UIThread.Post(() => clients.Remove(session));
            }
            capacity.Release();
        }
    }

    internal async Task<bool> Approve(McpCaller caller, CancellationToken ct)
    {
        if (!prompt.Wait(0)) return false;
        try
        {
            if (app.Launcher == null) app.ShowLauncher();
            return await ReviewAccess(app.Launcher!, caller.Path, caller.Pid, ct);
        }
        finally { prompt.Release(); }
    }

    internal static Task<bool> ReviewAccess(Avalonia.Controls.Window owner, string path, int pid, CancellationToken ct)
    {
        var dialog = Panel("AI assistant access", out var body, 470);
        body.Children.Add(Section($"Allow {Path.GetFileName(path)} to use BoostSSH?"));
        var details = Label($"{path}  ·  PID {pid}");
        details.FlowDirection = Avalonia.Media.FlowDirection.LeftToRight;
        body.Children.Add(details);
        body.Children.Add(Label("This process can see shared aliases, focus shared terminals and request actions until it disconnects. You still review connections, shared text and edits."));
        var deny = Action("Deny", "McpDeny", () => dialog.Close(false));
        deny.IsCancel = true;
        body.Children.Add(Ui.Actions(Action("Allow this session", "McpAllow", () => dialog.Close(true), true), deny));
        dialog.Opened += (_, _) => deny.Focus();
        return ShowModal<bool>(dialog, owner, ct);
    }
}
