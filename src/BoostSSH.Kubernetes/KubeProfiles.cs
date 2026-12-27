using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Kubernetes;

// Only these projected fields cross the control pipe. Edits can never supply
// a new server, trust root or credentials for a saved profile.
internal sealed record KubeContextView(string Name, string Namespace, string Server);
internal sealed record KubeProfileView(Guid Id, string Name, KubeContextView[] Contexts,
    string Context, string Namespace, string Pin)
{
    internal KubeContextView Selected => Contexts.Single(c => c.Name == Context);
    public override string ToString() => Name;
}
internal sealed record KubeEdit(Guid Id, string Name, string Context, string Namespace, string Pin);

internal sealed class QueryProgress(Action<string> report, Func<ToolDownload, CancellationToken, Task<bool>> confirmDownload)
    : IProgress<string>
{
    public void Report(string value) => report(value);
    internal Func<ToolDownload, CancellationToken, Task<bool>> ConfirmDownload { get; } = confirmDownload;
}

internal interface IKubeProfiles
{
    KubeProfileView[] List();
    KubeProfileView Import(byte[] data);
    KubeProfileView[] Save(KubeEdit edit);
    KubeProfileView[] Remove(Guid id);
    Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token);
    void Close();
}

internal delegate Task<string> RunQuery(string root, LocalProfile profile, Query query,
                                       QueryProgress progress, CancellationToken token);

/// <summary>Owned by the headless broker. Imports are temporary until explicitly saved.</summary>
internal sealed class KubeProfiles : IKubeProfiles
{
    private readonly LocalProfiles store;
    private readonly RunQuery execute;
    private LocalProfile? draft;

    internal KubeProfiles(string root, RunQuery? run = null)
    {
        store = new(root);
        OperationFolder.CleanInterrupted(store.Folder);
        execute = run ?? ClusterActions.RunAsync;
    }

    private static KubeProfileView View(LocalProfile p) => new(p.Id, p.Name,
        p.Config.Contexts.Select(c => new KubeContextView(c.Name, c.Namespace, c.Server)).ToArray(),
        p.Context, p.Namespace, p.Pin);

    public KubeProfileView[] List() => store.Load().Select(View).ToArray();
    public void Close() => draft = null;

    public KubeProfileView Import(byte[] data)
    {
        try
        {
            if (data.Length > KubeConfig.MaxBytes) throw new InvalidDataException("The kubeconfig exceeds 2 MiB.");
            var config = KubeConfig.Parse(new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF'));
            var current = config.Contexts.Single(c => c.Name == config.Current);
            draft = new(Guid.NewGuid(), current.Name, config, current.Name, current.Namespace, Release.Auto);
            return View(draft);
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or FormatException or
            InvalidOperationException or DecoderFallbackException)
        {
            throw new InvalidDataException("Unable to read this kubeconfig. Check the file and its format.");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private LocalProfile Resolve(KubeEdit edit, LocalProfile[] saved)
    {
        var profile = draft?.Id == edit.Id ? draft : saved.SingleOrDefault(p => p.Id == edit.Id);
        if (profile == null || !profile.Config.Contexts.Any(c => c.Name == edit.Context))
            throw new InvalidDataException("Reopen this profile and choose an available context.");
        if (string.IsNullOrWhiteSpace(edit.Name)) throw new InvalidDataException("Enter a profile name.");
        if (edit.Pin != Release.Auto) Release.Pin(edit.Pin);
        return profile with { Name = edit.Name.Trim(), Context = edit.Context,
            Namespace = Query.Identifier(edit.Namespace), Pin = edit.Pin };
    }

    public KubeProfileView[] Save(KubeEdit edit)
    {
        var saved = store.Load();
        var profile = Resolve(edit, saved);
        var items = saved.Where(x => x.Id != profile.Id).Append(profile).ToArray();
        store.Save(items);
        if (draft?.Id == profile.Id) draft = null;
        return items.Select(View).ToArray();
    }

    public KubeProfileView[] Remove(Guid id)
    {
        var items = store.Load().Where(p => p.Id != id).ToArray();
        store.Save(items);
        return items.Select(View).ToArray();
    }

    public async Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
    {
        var profile = Resolve(edit, store.Load());
        if (query.Namespace != profile.Namespace) throw new InvalidDataException("Review the selected namespace.");
        _ = query.Arguments(); // Validate the allowlisted action before any network or process work.
        token.ThrowIfCancellationRequested();
        if (query.Operation == Operation.ConnectionInfo)
            return await VersionProbe.InformationAsync(profile.Selected, profile.Pin, token);
        string output = await execute(store.Folder, profile, query, progress, token);
        token.ThrowIfCancellationRequested();
        // A tool or server can echo authentication material in its output.
        var context = profile.Selected;
        foreach (var secret in new[] { context.Token, context.Key, context.Certificate, context.Authority })
            if (!string.IsNullOrEmpty(secret)) output = output.Replace(secret, "[redacted]", StringComparison.Ordinal);
        if (context.Key != null)
        {
            byte[] key = Convert.FromBase64String(context.Key);
            try { output = output.Replace(Encoding.UTF8.GetString(key), "[redacted]", StringComparison.Ordinal); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        return output;
    }
}
