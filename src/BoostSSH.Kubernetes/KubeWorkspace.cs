using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed record KubeRoute(string Id, string Name, bool Available = true)
{
    public override string ToString() => Name;
}

internal sealed record KubePlacement(Guid Group, int Index, int X, int Y, double Width, double Height, bool Active)
{
    // Allow secondary monitors to the left or above the primary display.
    internal bool IsValid => Group != Guid.Empty && Index is >= 0 and < 4096
        && X is >= -131072 and <= 131072 && Y is >= -131072 and <= 131072
        && Width is > 0 and <= 32768 && Height is > 0 and <= 32768;
}

internal sealed record WorkspaceMessage(Guid Session, Guid Request, string Operation, JsonObject Args,
    byte[]? Data = null, int Columns = 0, int Rows = 0, KubePlacement? Placement = null);
internal sealed record LiveClusterStream(Guid Id, string Kind, string Namespace, string Name, string Uid,
    string Container, bool Attach, int Port, KubePlacement? Placement = null);
internal sealed record LiveWorkspace(Guid Session, KubeEdit Profile, string Server, string Route, LiveClusterStream[] Streams);
internal sealed record WorkspaceFrame(string Event, JsonNode? Result = null, byte[]? Data = null, int Port = 0,
    string? Error = null)
{
    internal bool Complete => Event is "result" or "error";
    internal WorkspaceFrame Checked() => Event == "error" || Error != null
        ? throw new InvalidDataException(Error ?? "The Kubernetes operation failed.") : this;
}

internal partial interface IKubeProfiles
{
    bool SupportsBash => false;
    IWorkspaceTerminal OpenBash(Func<string, CancellationToken, Task<string>> query) => throw new NotSupportedException();
    KubeRoute[] Routes() => [];
    Task CheckKubectlAsync(CancellationToken token) => throw new NotSupportedException();
    Task<Guid> ConnectAsync(KubeEdit edit, CancellationToken token) => throw new NotSupportedException();
    Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token) => throw new NotSupportedException();
}

internal sealed partial class KubeProfiles
{
    public Task CheckKubectlAsync(CancellationToken token) => InstalledTools.VerifyKubectlAsync(store.Folder, token);

    internal LocalProfile ResolveWorkspace(KubeEdit edit) => Resolve(edit, store.Load());
    internal string WorkspaceRoot => store.Folder;

    internal void ClearPreferences(Guid profile) => File.Delete(PreferencesPath(profile));
    private string PreferencesPath(Guid id) => Path.Combine(store.Folder, $"view-{id:N}.dat");

    internal JsonObject Preferences(Guid profile, JsonObject? update = null)
    {
        var path = PreferencesPath(profile);
        if (update == null && !File.Exists(path)) return new();
        using var protection = BoostSSH.Protection.ProfileProtection.Open(Path.GetDirectoryName(store.Folder)!, path);
        var bytes = update == null ? protection.Unprotect(File.ReadAllBytes(path)) : JsonSerializer.SerializeToUtf8Bytes(update);
        try
        {
            if (bytes.Length > 1024 * 1024) throw new InvalidDataException("Workspace settings exceed 1 MiB.");
            if (update == null) return JsonNode.Parse(bytes)!.AsObject();
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temp, protection.Protect(bytes));
                LocalProfiles.RetryReplace(() => File.Move(temp, path, true));
            }
            finally { File.Delete(temp); }
            return update;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
}

// Never expose the process handle or engine bootstrap messages to the window.
internal sealed class WorkspaceClient(IKubeProfiles profiles, Guid session) : IAsyncDisposable
{
    internal bool SupportsBash => profiles.SupportsBash;
    internal IWorkspaceTerminal OpenBash(Func<string, CancellationToken, Task<string>> query) => profiles.OpenBash(query);
    internal WorkspaceStream Resume(Guid stream) =>
        new(profiles, new(session, stream, "next", new()), true);
    private string revision = "";
    internal string WorkspaceName { get; private set; } = "";
    internal string[] Copies { get; private set; } = [];

    internal async Task<JsonObject> Preferences(JsonObject? update, CancellationToken token, string? workspace = null,
        bool fork = false, bool remove = false)
    {
        var frame = await profiles.ExchangeAsync(new(session, Guid.Empty, "preferences",
            new JsonObject { ["save"] = update?.DeepClone(), ["workspace"] = workspace ?? WorkspaceName,
                ["revision"] = revision, ["fork"] = fork, ["remove"] = remove }), token);
        var result = frame.Checked().Result?.AsObject() ?? new();
        if (result.Remove("_workspace", out var meta))
        {
            revision = meta.Str("revision");
            WorkspaceName = meta.Str("name");
            Copies = meta!["copies"].Items().Select(n => n.ToString()).ToArray();
        }
        return result;
    }

    internal async Task<JsonNode?> Call(string operation, JsonObject args, CancellationToken token)
    {
        await using var stream = Start(operation, args);
        var frame = await stream.Next(token);
        if (!frame.Complete) throw new InvalidDataException("Expected a single cluster response.");
        return frame.Result;
    }

    internal WorkspaceStream Start(string operation, JsonObject args) =>
        new(profiles, new(session, Guid.NewGuid(), operation, args));

    public async ValueTask DisposeAsync()
    {
        try { await profiles.ExchangeAsync(new(session, Guid.Empty, "close", new()), default); }
        catch (Exception) { /* the broker cancels owned operations on disconnect */ }
    }
}

internal interface IWorkspaceTerminal : IAsyncDisposable
{
    Task<WorkspaceFrame> Next(CancellationToken token);
    Task Write(byte[] data, CancellationToken token);
    Task Resize(int columns, int rows, CancellationToken token);
}

internal sealed class WorkspaceStream(IKubeProfiles profiles, WorkspaceMessage request, bool resumed = false) : IWorkspaceTerminal
{
    private bool started = resumed, done;
    private WorkspaceMessage Control(string op) => new(request.Session, request.Request, op, new());
    public async Task<WorkspaceFrame> Next(CancellationToken token)
    {
        if (done) throw new InvalidOperationException("This session has ended.");
        token.ThrowIfCancellationRequested();
        var next = started ? Control("next") : request;
        started = true;
        var frame = await profiles.ExchangeAsync(next, token);
        while (frame.Event == "waiting")
            frame = await profiles.ExchangeAsync(Control("next"), token);
        done = frame.Complete;
        return frame.Checked();
    }

    public async Task Write(byte[] data, CancellationToken token)
    {
        foreach (var chunk in data.Chunk(64 * 1024))
            (await profiles.ExchangeAsync(Control("write") with { Data = chunk }, token)).Checked();
    }

    public async Task Resize(int columns, int rows, CancellationToken token) =>
        (await profiles.ExchangeAsync(Control("resize") with { Columns = columns, Rows = rows }, token)).Checked();

    internal async Task Remember(KubePlacement place, CancellationToken token) =>
        (await profiles.ExchangeAsync(Control("layout") with { Placement = place }, token)).Checked();

    internal async Task Finish(CancellationToken token) =>
        (await profiles.ExchangeAsync(Control("eof"), token)).Checked();

    public async ValueTask DisposeAsync()
    {
        if (!started || done) return;
        done = true;
        try { await profiles.ExchangeAsync(Control("cancel"), default); }
        catch (Exception) { /* the session may already have closed */ }
    }
}

internal static class ClusterProtocol
{
    internal const int ChunkSize = 65536;
    internal const int MaxResponse = 5 * 1024 * 1024;
    internal static string Str(this JsonNode? node, string field) =>
        node is JsonObject o && o[field] is { } value ? value.ToString() : "";
    internal static IEnumerable<JsonNode> Items(this JsonNode? node) =>
        (node as JsonArray ?? (node as JsonObject)?["items"] as JsonArray ?? []).OfType<JsonNode>();
    internal static JsonObject Copy(this JsonObject value) => (JsonObject)value.DeepClone();

    internal static void Validate(WorkspaceMessage message)
    {
        var args = message.Args ?? throw new InvalidDataException("Missing cluster parameters.");
        if (message.Request == Guid.Empty || message.Operation is not
            ("discover" or "test" or "info" or "overview" or "list" or "findResources" or "workloadPods" or "get"
             or "relations" or "access" or "prometheus" or "logs" or "watch" or "exec" or "forward" or "command"
             or "files" or "download" or "upload" or "operation" or "delete" or "patch" or "apply" or "edit"
             or "helm" or "debug" or "format" or "validate"))
            throw new InvalidDataException("Unknown workspace action.");
        // Go matches fields case-insensitively. Reject ambiguous and private fields before dispatch.
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in args)
            if (!fields.Add(key) || key.Length == 0 || char.IsUpper(key[0]) ||
                key.ToLowerInvariant() is "cachedirectory" or "dialaddress" or "server" or "proxy" or "key" or "token")
                throw new InvalidDataException("Invalid workspace parameter.");
        if (message.Operation is "delete" or "operation" or "edit" or "patch" &&
            (args.Str("uid").Length == 0 || args.Str("resourceVersion").Length == 0))
            throw new InvalidDataException("Refresh the target before making changes.");
        if (message.Operation == "delete" && args.Str("expectedResourceVersion") != args.Str("resourceVersion"))
            throw new InvalidDataException("Preview deletion of this resource version first.");
        if (message.Operation is "forward" or "command" or "exec" or "files" or "upload" or "download" &&
            args.Str("uid").Length == 0) throw new InvalidDataException("Select a current pod or service.");
        if (message.Operation == "helm" && args.Str("action") is not
            ("list" or "get" or "history" or "install" or "upgrade" or "rollback" or "uninstall"))
            throw new InvalidDataException("Unknown Helm action.");
    }
}
