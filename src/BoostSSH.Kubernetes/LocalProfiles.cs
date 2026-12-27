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
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool UsesOidc { get; init; }
    public override string ToString() => Name;
    internal ClusterContext Selected => Config.Contexts.Single(c => c.Name == Context);
}

/// <summary>Private, application-local profile storage. It is never part of the Drive snapshot.</summary>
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

    internal LocalProfile[] Load()
    {
        if (!File.Exists(Catalog)) return [];
        using var protection = ProfileProtection.Open(root, Catalog);
        byte[] data = protection.Unprotect(File.ReadAllBytes(Catalog));
        try { return JsonSerializer.Deserialize<LocalProfile[]>(data) ?? []; }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal void Save(IEnumerable<LocalProfile> profiles)
    {
        using var protection = ProfileProtection.Open(root, Catalog);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(profiles);
        string temp = Catalog + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, protection.Protect(data));
            File.Move(temp, Catalog, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(temp);
        }
    }
}
