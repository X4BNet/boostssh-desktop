using System.Text.Json;
using BoostSSH.Kubernetes;

namespace BoostSSH;

internal sealed record KubeRun(Guid Id, KubeEdit Profile, Query Action);

// The launcher sees only display metadata and results. A newly selected file is
// sent once on import. It is never requested again for an edit or query.
internal sealed class BrokerKubernetes(BrokerChannel broker) : IKubeProfiles
{
    public KubeProfileView[] List() => broker.Call<KubeProfileView[]>("kube.list");
    public KubeProfileView Import(byte[] data)
    {
        try { return broker.Call<KubeProfileView>("kube.import", data); }
        catch (InvalidOperationException e) { throw new InvalidDataException(e.Message); }
    }
    public KubeProfileView[] Save(KubeEdit edit) => broker.Call<KubeProfileView[]>("kube.save", edit);
    public KubeProfileView[] Remove(Guid id) => broker.Call<KubeProfileView[]>("kube.remove", id);

    public void Close()
    {
        try { broker.Call<bool>("kube.close"); }
        catch (Exception e) when (broker.Closed.IsCancellationRequested || e is InvalidOperationException) { }
    }

    public async Task<string> RunAsync(KubeEdit edit, Query query, IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var run = new KubeRun(Guid.NewGuid(), edit, query);
        var result = broker.Request<string>("kube.run", run);
        string? last = null;
        while (!result.IsCompleted)
        {
            await Task.WhenAny(result, Task.Delay(300, token));
            if (result.IsCompleted) break;
            if (token.IsCancellationRequested)
            {
                await broker.Request<bool>("kube.cancel", run.Id);
                break;
            }
            var message = await broker.Request<string?>("kube.progress", run.Id);
            if (message != null && last != message) progress.Report(last = message);
        }
        try { return await result; }
        finally { token.ThrowIfCancellationRequested(); }
    }
}

internal sealed partial class CredentialBroker
{
    private sealed class KubeProgress(Guid id, CancellationToken token) : IProgress<string>, IDisposable
    {
        internal readonly Guid Id = id;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal volatile string? Message;
        public void Report(string value) => Message = value;
        public void Dispose() => Stop.Dispose();
    }

    private readonly Lock kubeGate = new();
    private KubeProfiles? kubeProfiles;
    private KubeProgress? kubeRun;
    internal Func<KubeProfiles> OpenKubernetes { get; init; } = () => new(Paths.Root);

    private void ResetKubernetes()
    {
        lock (kubeGate)
        {
            kubeRun?.Stop.Cancel();
            kubeProfiles?.Close();
        }
    }

    private async Task<object?> KubernetesCommand(string method, JsonElement value, BrokerChannel? source)
    {
        Task<string> result;
        KubeProgress progress;
        lock (kubeGate)
        {
            if (source != channel) throw new UnauthorizedAccessException();
            var closed = source?.Closed ?? default;
            closed.ThrowIfCancellationRequested();
            if (method == "kube.close")
            {
                ResetKubernetes();
                return true;
            }
            RequireUnlocked();
            if (method == "kube.progress") return kubeRun?.Id == value.GetGuid() ? kubeRun.Message : null;
            if (method == "kube.cancel")
            {
                if (kubeRun?.Id == value.GetGuid()) kubeRun.Stop.Cancel();
                return true;
            }
            if (kubeRun != null) throw new InvalidOperationException("A Kubernetes query is already running.");
            if (kubeProfiles == null)
            {
                var profiles = kubeProfiles = OpenKubernetes();
                closed.Register(() =>
                {
                    lock (kubeGate)
                    {
                        profiles.Close();
                        if (kubeProfiles == profiles) kubeProfiles = null;
                    }
                });
            }
            closed.ThrowIfCancellationRequested();
            switch (method)
            {
                case "kube.list": return kubeProfiles.List();
                case "kube.import": return kubeProfiles.Import(value.GetBytesFromBase64());
                case "kube.save": return kubeProfiles.Save(value.Deserialize<KubeEdit>()!);
                case "kube.remove": return kubeProfiles.Remove(value.GetGuid());
                case "kube.run":
                    var command = value.Deserialize<KubeRun>()!;
                    progress = kubeRun = new(command.Id, closed);
                    progress.Stop.CancelAfter(TimeSpan.FromMinutes(4));
                    result = kubeProfiles.RunAsync(command.Profile, command.Action, progress, progress.Stop.Token);
                    break;
                default: throw new InvalidDataException("Unknown Kubernetes action.");
            }
        }
        try
        {
            var response = await result;
            progress.Stop.Token.ThrowIfCancellationRequested();
            RequireUnlocked();
            return response;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Native clients, TLS and certificate parsers can include private data in errors.
            throw new InvalidOperationException("Unable to query this cluster. Check connectivity, trust and access.");
        }
        finally
        {
            lock (kubeGate)
            {
                kubeRun = null;
                progress.Dispose();
            }
        }
    }
}
