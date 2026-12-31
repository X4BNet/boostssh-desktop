using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using BoostSSH.Kubernetes;

namespace BoostSSH;

internal sealed record KubeConnectionReply(Guid Session, string? Error = null, ToolFailure? Failure = null)
{
    internal Guid Checked() => Error != null ? throw new ToolUnavailableException(Error, Failure)
        : Session != Guid.Empty ? Session : throw new InvalidDataException("Invalid workspace reply.");
}

internal sealed partial class BrokerKubernetes
{
    public KubeRoute[] Routes() => broker.Call<KubeRoute[]>("kube.routes");
    public async Task<Guid> ConnectAsync(KubeEdit edit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var task = broker.Request<KubeConnectionReply>("kube.connect", edit);
        try { return (await task.WaitAsync(token)).Checked(); }
        catch (OperationCanceledException)
        {
            _ = CloseLate(task);
            throw;
        }
    }

    private async Task CloseLate(Task<KubeConnectionReply> task)
    {
        try
        {
            var reply = await task;
            if (reply.Session != Guid.Empty) await ExchangeAsync(new(reply.Session, Guid.Empty, "close", new()), default);
        }
        catch (Exception) { }
    }

    public async Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
    {
        try { return await broker.Request<WorkspaceFrame>("kube.exchange", message, token); }
        finally
        {
            if (message.Operation == "close" && Avalonia.Application.Current is App app)
                Avalonia.Threading.Dispatcher.UIThread.Post(app.CheckExit);
        }
    }
}

internal sealed partial class CredentialBroker
{
    private readonly Dictionary<Guid, EngineSession> workspaces = [];
    private readonly Dictionary<Guid, LiveWorkspace> workspaceViews = [];
    private readonly HashSet<Guid> detachedWorkspaces = [];
    private long workspaceRevision;
    private int opening;

    internal Func<Release, FileStream> WorkspaceImage { get; init; } = OpenEngine;
    internal Func<string, CancellationToken, Task> CheckWorkspaceClient { get; init; } = InstalledTools.VerifyKubectlAsync;

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Windows single-file publishing extracts the pinned executable and assembly together.")]
    private static FileStream OpenEngine(Release release)
    {
        var assembly = typeof(CredentialBroker).Assembly;
        var pin = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == $"BoostSSH.Kubernetes.{release.Label}.SHA256");
        var directory = Path.GetDirectoryName(OperatingSystem.IsLinux() ? Environment.ProcessPath : assembly.Location);
        if (pin == null || string.IsNullOrEmpty(directory))
            throw new InvalidDataException("This build does not include the Kubernetes engine. Use a published desktop build.");
        var filename = "boostssh-kube-engine-" + release.Label + (OperatingSystem.IsWindows() ? ".exe" : "");
        return WorkerImage.OpenVerified(Path.Combine(directory, filename), pin.Value);
    }

    private KubeRoute[] KubernetesRoutes() => Account.State.Connections
        .Where(c => c.Protocol == "ssh" && !Account.State.BlockedConnections.Contains(c.Id))
        .Concat(teams.Values.SelectMany(t => t.Connections.Where(c =>
            c.Protocol == "ssh" && !t.BlockedConnections.Contains(c.Id))))
        .Select(c => new KubeRoute(c.Id, string.IsNullOrWhiteSpace(c.Name) ? c.Host : $"{c.Name} · {c.Host}"))
        .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private void DetachWorkspaces()
    {
        workspaceRevision++;
        foreach (var (id, session) in workspaces.ToArray())
        {
            session.DisconnectWindow();
            if (session.ActiveStreams.Length != 0) detachedWorkspaces.Add(id);
            else EndWorkspace(id);
        }
    }

    private LiveWorkspace[] ResumeWorkspaces()
    {
        var result = new List<LiveWorkspace>();
        foreach (var id in detachedWorkspaces.ToArray())
        {
            detachedWorkspaces.Remove(id);
            var session = workspaces[id];
            var streams = session.ActiveStreams;
            if (streams.Length == 0 || session.RouteId is { } route && !KubernetesRoutes().Any(r => r.Id == route))
                EndWorkspace(id);
            else result.Add(workspaceViews[id] with { Streams = streams });
        }
        return result.ToArray();
    }

    private void EndWorkspace(Guid id)
    {
        detachedWorkspaces.Remove(id);
        workspaceViews.Remove(id);
        if (workspaces.Remove(id, out var session)) session.Dispose();
    }

    private void CloseWorkspaces(Guid? id = null)
    {
        workspaceRevision++;
        foreach (var (key, session) in workspaces.Where(p => !id.HasValue || p.Value.ProfileId == id).ToArray())
        {
            EndWorkspace(key);
        }
    }

    private async Task<object?> StartWorkspace(KubeProfiles profiles, KubeEdit edit, BrokerChannel? source)
    {
        if (workspaces.Count + opening >= 16) throw new InvalidDataException("Close an unused workspace first.");
        var profile = profiles.ResolveWorkspace(edit);
        var expected = workspaceRevision;
        var token = source?.Closed ?? default;
        opening++;
        EngineSession? session = null;
        KubeTunnel? tunnel = null;
        try
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            await CheckWorkspaceClient(profiles.WorkspaceRoot, token);
            profile = await profiles.ResolveCredentialsAsync(profile, token);
            if (profile.SshConnectionId != null)
                tunnel = await KubeTunnel.Start(this, profile, token);
            var release = profile.Pin == Release.Auto
                ? (await VersionProbe.ProbeAsync(profile.Selected, token, tunnel?.Port)).Release
                : Release.Pin(profile.Pin);
            using var image = WorkspaceImage(release);
            session = await EngineSession.Start(image, profiles.WorkspaceRoot, profile, tunnel?.Address, tunnel, token);
            tunnel = null;
            session.Renewal = profiles.Renewal(profile);
            lock (gate)
            lock (kubeGate)
            {
                RequireUnlocked();
                // Drive may have changed this profile while starting the engine.
                // Refresh its binding before publishing a workspace handle.
                if (channel == source && !token.IsCancellationRequested) LoadKubernetes(profiles);
                if (channel != source || expected != workspaceRevision || token.IsCancellationRequested)
                    throw new InvalidDataException("The connection changed. Reopen the workspace.");
                var id = Guid.NewGuid();
                var label = profile.SshConnectionId == null ? "Direct / VPN" :
                    KubernetesRoutes().Single(r => r.Id == profile.SshConnectionId).Name;
                workspaceViews.Add(id, new(id, edit, profile.Selected.Server, label, []));
                workspaces.Add(id, session);
                session = null;
                return new KubeConnectionReply(id);
            }
        }
        catch (ToolUnavailableException e) { return new KubeConnectionReply(Guid.Empty, e.Message, e.Failure); }
        catch (InvalidDataException) { throw; }
        catch (Exception) { throw new InvalidDataException("Could not open the Kubernetes workspace. Check authentication, trust and the access route."); }
        finally
        {
            lock (kubeGate) opening--;
            session?.Dispose();
            tunnel?.Dispose();
        }
    }

    private async Task<object?> ExchangeWorkspace(WorkspaceMessage message, CancellationToken token)
    {
        if (!workspaces.TryGetValue(message.Session, out var session))
            throw new InvalidDataException("The workspace has ended. Reopen the cluster.");
        if (message.Operation == "close")
        {
            EndWorkspace(message.Session);
            return new WorkspaceFrame("ok");
        }
        if (message.Operation == "preferences")
        {
            var view = workspaceViews[message.Session];
            return new WorkspaceFrame("result", kubeProfiles!.WorkspaceSettings(session.ProfileId,
                view.Profile.Context, view.Server, message.Args));
        }
        if (session.RouteId != null && !KubernetesRoutes().Any(r => r.Id == session.RouteId))
        {
            CloseWorkspaces(session.ProfileId);
            throw new InvalidDataException("The SSH route is unavailable. Select a new route.");
        }
        await Task.Yield();
        try
        {
            var response = await session.Exchange(message, token);
            lock (gate) RequireUnlocked();
            return response;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception) { throw new InvalidDataException("The cluster session was interrupted. Verify its state before retrying."); }
    }
}
