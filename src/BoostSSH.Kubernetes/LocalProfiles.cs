using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using BoostSSH.Protection;

namespace BoostSSH.Kubernetes;

internal sealed record LocalProfile(Guid Id, string Name, KubeConfig Config, string Context,
                                    string Namespace, string Pin)
{
    [System.Text.Json.Serialization.JsonPropertyName("groupIds")]
    public string[] GroupIds { get; init; } = [];
    public string? SshConnectionId { get; init; }
    public ProtectedCluster? Protection { get; init; }
    // Guid.Empty is the stable generation for profiles saved before this field existed.
    public Guid Generation { get; init; }
    public string? VaultRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Conflict { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool PendingMigration { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? CollectionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool UsesOidc { get; init; }
    public override string ToString() => Name;
    internal ClusterContext Selected => Config.Contexts.Single(c => c.Name == Context);
}

/// <summary>Encrypted legacy store. Once bound, only local protection and OIDC grants need disk storage.</summary>
internal sealed class LocalProfiles
{
    private readonly string root;
    internal string Folder { get; }
    private string Catalog => Path.Combine(Folder, "profiles.dat");

    internal LocalProfiles(string root)
    {
        this.root = root;
        Folder = Path.Combine(root, "kubernetes");
        if (OperatingSystem.IsLinux())
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            var folder = Directory.CreateDirectory(Folder, owner);
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || folder.UnixFileMode != owner)
                throw new IOException("Use a private Kubernetes directory with permissions 0700.");
            return;
        }
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        var directory = new DirectoryInfo(Folder);
        if (!directory.Exists) directory.Create(security);
        directory.Refresh();
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The Kubernetes folder must be a local directory.");
        directory.SetAccessControl(security);
    }

    private volatile LocalProfile[]? current;
    internal LocalProfile[] Load() => current ?? ReadFile();

    private LocalProfile[] ReadFile()
    {
        if (!File.Exists(Catalog)) return [];
        using var protection = ProfileProtection.Open(root, Catalog);
        byte[] data = protection.Unprotect(File.ReadAllBytes(Catalog));
        try { return JsonSerializer.Deserialize<LocalProfile[]>(data) ?? []; }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal void Bind(LocalProfile[] profiles)
    {
        static bool Local(LocalProfile p) => p.CollectionId == null &&
            (p.VaultRevision == null || p.Config.Contexts.Any(c => c.Oidc?.Refresh != null));
        var local = profiles.Where(Local).ToArray();
        if (local.Length != 0 || (current == null || current.Any(Local)) && File.Exists(Catalog)) WriteFile(local);
        current = profiles;
    }

    internal void Save(IEnumerable<LocalProfile> profiles)
    {
        if (current == null) WriteFile(profiles);
        else Bind(profiles.ToArray());
    }

    // A Windows reader without delete sharing can briefly prevent an atomic rename.
    // Retry only the commit, leaving the previous file intact on a persistent error.
    internal static void RetryReplace(Action replace)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { replace(); return; }
            catch (Exception error) when (OperatingSystem.IsWindows() && attempt < 4 &&
                error is IOException or UnauthorizedAccessException && (error.HResult & 0xffff) is 5 or 32 or 33)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    private void WriteFile(IEnumerable<LocalProfile> profiles)
    {
        using var protection = ProfileProtection.Open(root, Catalog);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(profiles);
        string temp = Catalog + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, protection.Protect(data));
            RetryReplace(() => File.Move(temp, Catalog, true));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(temp);
        }
    }
}
