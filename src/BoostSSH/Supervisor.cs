using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;

namespace BoostSSH;

internal sealed class Supervisor(string instance, CredentialBroker? broker = null)
{
    // Reattach only display data. Neither the registry nor a replacement desktop
    // needs the original keys, startup commands or jump identities.
    internal static Packet SessionHeader(Packet open)
    {
        var start = open.Start!;
        var address = start.Protocol == "local"
            ? new SessionAddress("Local", LocalPty.IsSupported(start.Host) ? start.Host : "Local shell")
            : new SessionAddress(start.Protocol.ToUpperInvariant(), ConnectionAddress.Format(start.Protocol, start.User, start.Host, start.Port));
        string label = string.IsNullOrWhiteSpace(open.Text) ? address.Protocol == "Local" ? address.Endpoint : start.Host : open.Text;
        return new(Op.Attached, open.Id, label, Place: open.Place,
            Address: address with { ProfileId = open.Address?.ProfileId });
    }

    private sealed class Live(Packet open, Link link)
    {
        public Packet Header = SessionHeader(open);
        public Link Worker = link;
    }

    private readonly Dictionary<Guid, Live> sessions = [];
    private readonly CancellationTokenSource stop = new();
    private sealed record Event(Link? Source, Packet Message, Process? Child = null, bool Opened = false);
    private readonly Channel<Event> events =
        Channel.CreateBounded<Event>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly Channel<Packet> launches = Channel.CreateBounded<Packet>(128);
    private readonly HashSet<Guid> starting = [];
    private Link? desktop;
    private readonly HashSet<Task> children = [];
    internal Func<string, CancellationToken, Task<(Process? Process, Link Link)>> StartChild { get; init; }
        = async (role, ct) => await Link.Start(role, ct);

    internal Func<Link, Process?, CancellationToken, Task<BrokerChannel>> StartControl { get; init; } =
        (link, process, token) => BrokerChannel.Host(link, process!, token);

    private void Watch(Process? child, Link link, Guid id)
    {
        children.RemoveWhere(t => t.IsCompleted);
        children.Add(Relay(child, link, id));
    }

    private async Task Listen()
    {
        // Keep the listener bound across activation requests. Recreating a
        // Unix socket here can discard a second connection in the accept queue.
        using var server = new NamedPipeServerStream(instance, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        while (!stop.IsCancellationRequested)
        {
            await server.WaitForConnectionAsync(stop.Token);
            await events.Writer.WriteAsync(new(null, new(Op.Launch)), stop.Token);
            // Connect validates the server owner after the kernel accepts the
            // client. Let it finish and close before recycling the handle.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { _ = await server.ReadAsync(new byte[1], timeout.Token); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) { }
            server.Disconnect();
        }
    }

    private async Task Relay(Process? child, Link link, Guid id)
    {
        using (child)
        using (link)
        {
            try
            {
                while (true)
                {
                    var msg = await link.Read(stop.Token);
                    await events.Writer.WriteAsync(new(link, id == Guid.Empty ? msg : msg with { Id = id }), stop.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                or System.Text.Json.JsonException or InvalidDataException) { }
            finally
            {
                link.Dispose();
                if (child != null)
                {
                    // The entire application must drain, even after cancelling the event loop.
                    try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6)); }
                    catch (TimeoutException)
                    {
                        if (!child.HasExited)
                        {
                            child.Kill(entireProcessTree: true);
                            await child.WaitForExitAsync();
                        }
                    }
                }
                if (!stop.IsCancellationRequested)
                    await events.Writer.WriteAsync(new(link, new(Op.Ended, id)), stop.Token);
            }
        }
    }

    private async Task StartDesktop()
    {
        var (child, link) = await StartChild("--desktop", stop.Token);
        if (broker != null)
        {
            try { broker.Attach(await StartControl(link, child, stop.Token)); }
            catch { link.Dispose(); child?.Dispose(); throw; }
        }
        desktop = link;
        Watch(child, link, Guid.Empty);
        foreach (var session in sessions.Values.OrderBy(x => x.Header.Place?.Index))
        {
            await Deliver(desktop, session.Header);
            await Deliver(session.Worker, new(Op.Attach));
        }
        if (sessions.Count == 0)
            await Deliver(desktop, new(Op.Launch));
    }

    private static async Task Deliver(Link? target, Packet msg)
    {
        if (target == null) return;
        try { await target.Send(msg); }
        catch (ChannelClosedException) { /* Relay posts Ended after the pipe closes. */ }
    }

    // A launch can wait on extraction, antivirus or process startup. Do not let a burst
    // of launches strand existing host-key prompts, file progress or screen acknowledgements.
    private async Task StartWorkers()
    {
        await foreach (var msg in launches.Reader.ReadAllAsync(stop.Token))
        {
            Process? child = null;
            Link? pipe = null;
            try { (child, pipe) = await StartChild("--worker", stop.Token); }
            catch (Exception e) when (!stop.IsCancellationRequested) { Paths.Log(e); }
            try { await events.Writer.WriteAsync(new(pipe, msg, child, true), stop.Token); }
            catch (OperationCanceledException) { pipe?.Dispose(); child?.Dispose(); return; }
        }
    }

    // A slow agent or cold WSL startup must not block the desktop, the worker
    // launch queue or other terminals. Fail the affected launch before login.
    private async Task QueueWithAgent(Packet message)
    {
        string reason;
        try
        {
            await broker!.PrepareForward(message.Id, stop.Token);
            await launches.Writer.WriteAsync(message, stop.Token);
            return;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            reason = ex is InvalidOperationException ? ex.Message : "Unable to open the selected SSH agent.";
        }
        await events.Writer.WriteAsync(new(null, new(Op.Fail, message.Id, reason), Opened: true), stop.Token);
    }

    private async Task<bool> FromDesktop(Packet msg)
    {
        if (msg.Kind == Op.Exit) return false;
        if (msg.Kind == Op.Open)
        {
            if (broker != null)
            {
                try { msg = broker.Redeem(msg); }
                catch (Exception e)
                {
                    await Deliver(desktop, new(Op.Fail, msg.Id, e is InvalidOperationException ? e.Message : "Unable to authorize this connection."));
                    return true;
                }
            }
            if (msg.Id == Guid.Empty || msg.Start == null || sessions.ContainsKey(msg.Id) || !starting.Add(msg.Id))
                return true;
            if (broker != null && msg.Start.ForwardAgent && starting.Count <= 128)
            {
                children.RemoveWhere(task => task.IsCompleted);
                children.Add(Task.Run(() => QueueWithAgent(msg)));
            }
            else if (starting.Count > 128 || !launches.Writer.TryWrite(msg))
            {
                starting.Remove(msg.Id);
                broker?.End(msg.Id);
                await Deliver(desktop, new(Op.Fail, msg.Id, "Too many pending connections."));
            }
        }
        else if (sessions.TryGetValue(msg.Id, out var live))
        {
            if (broker != null)
            {
                if (msg.Kind is not (Op.Layout or Op.Close or Op.Answer or Op.Input or Op.Resize or Op.Scroll
                    or Op.Drawn or Op.Files or Op.Download or Op.Upload or Op.Forward or Op.ListForwards or Op.StopForward))
                    return true;
                if (msg.Kind == Op.Answer && !broker.DesktopReply(msg)) msg = msg with { Text = null };
                if (msg.Kind == Op.Close) broker.End(msg.Id);
            }
            if (msg.Kind == Op.Layout) { live.Header = live.Header with { Place = msg.Place }; await Deliver(live.Worker, msg); }
            else await Deliver(live.Worker, msg);
        }
        return true;
    }

    public async Task<int> Run()
    {
        _ = Listen();
        var launching = StartWorkers();
        var restarts = new Queue<DateTime>();

        async Task RestoreDesktop(bool manual)
        {
            if (manual) restarts.Clear();
            while (restarts.TryPeek(out var first) && DateTime.UtcNow - first > TimeSpan.FromMinutes(1))
                restarts.Dequeue();
            while (restarts.Count < 3)
            {
                restarts.Enqueue(DateTime.UtcNow);
                if (!manual || restarts.Count > 1) await Task.Delay(restarts.Count * 300, stop.Token);
                try
                {
                    await StartDesktop();
                    return;
                }
                catch (Exception ex) when (desktop == null && !stop.IsCancellationRequested)
                {
                    // A failed spawn never reaches Relay, so it cannot post an
                    // Ended event. Count it here without tearing down workers.
                    Paths.Log(ex);
                }
            }
        }

        try
        {
            await StartDesktop();
            await foreach (var (source, msg, child, opened) in events.Reader.ReadAllAsync())
            {
                if (opened)
                {
                    starting.Remove(msg.Id);
                    if (source == null || broker != null && !broker.PermitWorker(msg.Id))
                    {
                        source?.Dispose();
                        child?.Dispose();
                        broker?.End(msg.Id);
                        await Deliver(desktop, msg.Kind == Op.Fail ? msg
                            : new(Op.Fail, msg.Id, "Could not start the connection process."));
                    }
                    else
                    {
                        sessions.Add(msg.Id, new Live(msg, source));
                        Watch(child, source, msg.Id);
                        await Deliver(desktop, sessions[msg.Id].Header);
                        await Deliver(source, msg);
                    }
                }
                else if (source == null)
                {
                    if (desktop != null) await Deliver(desktop, msg);
                    else await RestoreDesktop(manual: true);
                }
                else if (source == desktop)
                {
                    if (msg.Kind == Op.Ended)
                    {
                        broker?.Detach();
                        desktop = null;
                        await RestoreDesktop(manual: false);
                    }
                    else if (!await FromDesktop(msg)) break;
                }
                else if (sessions.TryGetValue(msg.Id, out var live) && live.Worker == source)
                {
                    if (msg.Kind == Op.Ended) { sessions.Remove(msg.Id); broker?.End(msg.Id); }
                    if (broker != null && await broker.HandleWorker(source, msg)) continue;
                    if (msg.Kind is Op.AgentLogin or Op.AgentForward or Op.AgentResponse) continue;
                    await Deliver(desktop, msg);
                }
                // After automatic retries run out, stay available for a manual
                // launch only while a worker is running or still starting.
                if (desktop == null && sessions.Count == 0 && starting.Count == 0) return 1;
            }
            return 0;
        }
        finally
        {
            stop.Cancel();
            foreach (var live in sessions.Values) live.Worker.Dispose();
            desktop?.Dispose();
            children.Add(launching);
            try { await Task.WhenAll(children); }
            catch (OperationCanceledException) { }
        }
    }
}
