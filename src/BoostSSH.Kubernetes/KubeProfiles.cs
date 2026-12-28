using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Kubernetes;

// Only these projected fields cross the control pipe. Edits can never supply
// a new server, trust root or credentials for a saved profile.
internal sealed record KubeContextView(string Name, string Namespace, string Server)
{
    public string? TlsName { get; init; }
    public string? AuthStatus { get; init; }
}
internal sealed record KubeProfileView(Guid Id, string Name, KubeContextView[] Contexts,
    string Context, string Namespace, string Pin)
{
    public string? SshConnectionId { get; init; }
    public string[] GroupIds { get; init; } = [];
    public bool Locked { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("requiresPemPassphrase")]
    public bool NeedsKeyPassphrase { get; init; }
    public bool PendingMigration { get; init; }
    public string? Revision { get; init; }
    public Guid Generation { get; init; }
    public bool Protected { get; init; }
    public bool Conflict { get; init; }
    public string? CollectionId { get; init; }
    public bool CanEdit { get; init; } = true;
    internal string RemovalPrompt => $"Remove “{Name}” from your address book and all synced devices?";
    internal KubeContextView Selected => Contexts.Single(c => c.Name == Context);
    public override string ToString() => Name;
}
internal sealed record KubeEdit(Guid Id, string Name, string Context, string Namespace, string Pin)
{
    public Guid Generation { get; init; }
    public string? SshConnectionId { get; init; }
    public string[] GroupIds { get; init; } = [];
    public string[] NewGroupNames { get; init; } = [];
}

internal sealed record KubeGroupView(string Id, string Name);
internal interface IKubeGroups
{
    KubeGroupView[] List();
    string[] Resolve(string[] selected, string[] names);
}

internal sealed class QueryProgress(Action<string> report)
    : IProgress<string>
{
    public void Report(string value) => report(value);
}

internal partial interface IKubeProfiles
{
    bool SupportsRoutedQueries => false;
    KubeGroupView[] Groups() => [];
    KubeProfileView[] List();
    KubeProfileView Import(byte[] data);
    KubeProfileView Duplicate(Guid id, Guid generation) => throw new NotSupportedException();
    KubeProfileView[] Save(KubeEdit edit);
    KubeProfileView[] Remove(Guid id);
    KubeProfileView[] Remove(KubeProfileView reviewed) => Remove(reviewed.Id);
    Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token);
    void Close();
}

internal delegate Task<string> RunQuery(string root, LocalProfile profile, Query query,
                                       QueryProgress progress, CancellationToken token);

/// <summary>Owned by the headless broker. Imports are temporary until explicitly saved.</summary>
internal sealed partial class KubeProfiles : IKubeProfiles
{
    private readonly LocalProfiles store;
    private readonly RunQuery execute;
    internal RunQuery? RoutedQuery { get; set; }
    public bool SupportsRoutedQueries => RoutedQuery != null;
    private LocalProfile? draft;
    internal IKubeGroups? SharedGroups { get; set; }

    internal KubeProfiles(string root, RunQuery? run = null)
    {
        store = new(root);
        OperationFolder.CleanInterrupted(store.Folder);
        execute = run ?? ClusterActions.RunAsync;
    }

    private KubeProfileView View(LocalProfile p) => new(p.Id, p.Name,
        p.Config.Contexts.Where(c => c.Name == p.Context || p.Protection == null || !IsLocked(p))
            .Select(c => new KubeContextView(c.Name, c.Namespace, c.Server) { TlsName = c.TlsName, AuthStatus = c.AuthStatus }).ToArray(),
        p.Context, p.Namespace, p.Pin) { GroupIds = p.GroupIds, SshConnectionId = p.SshConnectionId,
            Locked = IsLocked(p), Protected = p.Protection != null, Generation = p.Generation,
            Revision = p.VaultRevision, NeedsKeyPassphrase = NeedsKeyPassphrase(p),
            PendingMigration = p.PendingMigration || p.Protection is { Portable: null },
            Conflict = p.Conflict, CollectionId = p.CollectionId, CanEdit = p.CollectionId == null && !p.Conflict };

    private LocalProfile[] Saved()
    {
        var profiles = store.Load();
        if (SharedGroups == null) return profiles;
        var available = SharedGroups.List().Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var clean = profiles.Select(p => p.CollectionId != null ? p :
            p with { GroupIds = p.GroupIds.Where(available.Contains).Distinct().ToArray() }).ToArray();
        if (profiles.Where((p, i) => !p.GroupIds.SequenceEqual(clean[i].GroupIds)).Any()) store.Save(clean);
        return clean;
    }

    public KubeGroupView[] Groups() => SharedGroups?.List() ?? [];
    public KubeProfileView[] List()
    {
        // Saved() may prune stale group references and rewrite the catalog.
        // Keep that write serialized with broker-side credential updates.
        lock (unlockGate) return Saved().Select(View).ToArray();
    }
    public void Close()
    {
        lock (unlockGate)
        {
            draft = null;
            ClearUnlockedProfiles();
        }
    }

    public KubeProfileView Import(byte[] data)
    {
        try
        {
            if (data.Length > KubeConfig.MaxBytes) throw new InvalidDataException("The kubeconfig exceeds 2 MiB.");
            var config = KubeConfig.Parse(new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF'));
            var current = config.Contexts.Single(c => c.Name == config.Current);
            lock (unlockGate)
            {
                if (draft != null) Forget(draft.Id);
                draft = new(Guid.NewGuid(), current.Name, config, current.Name, current.Namespace, Release.Auto);
                return View(draft);
            }
        }
        catch (Exception e) when (e is YamlDotNet.Core.YamlException or FormatException or
            InvalidOperationException or DecoderFallbackException)
        {
            throw new InvalidDataException("Unable to read this kubeconfig. Check the file and its format.");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    public KubeProfileView Duplicate(Guid id, Guid generation)
    {
        lock (unlockGate)
        {
            var profile = Saved().SingleOrDefault(p => p.Id == id && p.Generation == generation);
            if (profile == null || profile.Conflict || profile.CollectionId != null || IsLocked(profile))
                throw new InvalidDataException("Reopen and unlock a personal profile before duplicating it.");
            var clean = OpenCredentials(profile).Config.Contexts.Select(PortableProfile.WithoutGrant).ToArray();
            if (draft != null) Forget(draft.Id);
            draft = profile with { Id = Guid.NewGuid(), Generation = Guid.Empty, VaultRevision = null,
                Config = profile.Config with { Contexts = clean } };
            if (profile.Protection is { } envelope)
            {
                if (envelope.Portable == null) throw new InvalidDataException("Unlock this profile before duplicating it.");
                draft = ProtectedCluster.Seal(draft, Key(id), envelope.WrappedKey);
                Remember(draft.Id, Key(id));
            }
            return View(draft);
        }
    }

    private LocalProfile Resolve(KubeEdit edit, LocalProfile[] saved)
    {
        var profile = draft?.Id == edit.Id ? draft : saved.SingleOrDefault(p => p.Id == edit.Id);
        if (profile == null || profile.Conflict || profile.Generation != edit.Generation || !profile.Config.Contexts.Any(c => c.Name == edit.Context))
            throw new InvalidDataException("Reopen this profile and choose an available context.");
        if (profile.CollectionId != null && profile.SshConnectionId != edit.SshConnectionId)
            throw new InvalidDataException("The shared SSH route cannot be changed.");
        if (string.IsNullOrWhiteSpace(edit.Name)) throw new InvalidDataException("Enter a profile name.");
        if (edit.Pin != Release.Auto) Release.Pin(edit.Pin);
        return profile with { Name = edit.Name.Trim(), Context = edit.Context,
            Namespace = Query.Identifier(edit.Namespace), Pin = edit.Pin, SshConnectionId = edit.SshConnectionId };
    }

    public KubeProfileView[] Save(KubeEdit edit)
    {
        lock (unlockGate) return SaveEdit(edit);
    }

    private KubeProfileView[] SaveEdit(KubeEdit edit)
    {
        var saved = Saved();
        var profile = Resolve(edit, saved);
        if (profile.CollectionId != null) throw new InvalidDataException("This Kubernetes profile is read-only.");
        var previous = saved.SingleOrDefault(p => p.Id == edit.Id);
        if (previous != null && (previous.Context != profile.Context || previous.SshConnectionId != profile.SshConnectionId))
            profile = profile with { Generation = Guid.NewGuid() };
        if (profile.Protection?.Portable is { } selected && selected.Name != profile.Context)
            profile = ProtectedCluster.Seal(OpenCredentials(profile), Key(profile.Id), profile.Protection.WrappedKey);
        string[] groups = SharedGroups?.Resolve(edit.GroupIds, edit.NewGroupNames)
            ?? (edit.GroupIds.Length == 0 && edit.NewGroupNames.Length == 0 ? []
                : throw new InvalidDataException("The shared group catalog is unavailable."));
        profile = profile with { GroupIds = groups };
        var items = saved.Where(x => x.Id != profile.Id).Append(profile).ToArray();
        Persist(items, profile.Id);
        if (draft?.Id == profile.Id) draft = null;
        return items.Select(View).ToArray();
    }

    public KubeProfileView[] Remove(Guid id)
    {
        lock (unlockGate)
        {
            var items = store.Load().Where(p => p.Id != id).ToArray();
            Persist(items, id);
            Forget(id);
            return items.Select(View).ToArray();
        }
    }

    public async Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
    {
        var profile = Resolve(edit, store.Load());
        var run = profile.SshConnectionId == null ? execute :
            RoutedQuery ?? throw new InvalidDataException("Open the workspace to use an SSH route.");
        if (query.Namespace != profile.Namespace) throw new InvalidDataException("Review the selected namespace.");
        _ = query.Arguments(); // Validate the allowlisted action before any network or process work.
        token.ThrowIfCancellationRequested();
        if (execute == ClusterActions.RunAsync) InstalledTools.RequireKubectl();
        profile = await ResolveCredentialsAsync(profile, token);
        string output = await run(store.Folder, profile, query, progress, token);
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
