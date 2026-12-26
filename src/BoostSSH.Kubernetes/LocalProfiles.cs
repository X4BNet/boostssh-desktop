using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace BoostSSH.Kubernetes;

internal sealed record LocalProfile(Guid Id, string Name, KubeConfig Config, string Context,
                                    string Namespace, string Pin)
{
    public override string ToString() => Name;
    internal ClusterContext Selected => Config.Contexts.Single(c => c.Name == Context);
}

/// <summary>Private, application-local profile storage. It is never part of the Drive snapshot.</summary>
internal sealed class LocalProfiles
{
    internal string Folder { get; }
    private string Catalog => Path.Combine(Folder, "profiles.dat");

    internal LocalProfiles(string root)
    {
        Folder = Path.Combine(root, "kubernetes");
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
        byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(Catalog), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<LocalProfile[]>(data) ?? []; }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal void Save(IEnumerable<LocalProfile> profiles)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(profiles);
        string temp = Catalog + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
            File.Move(temp, Catalog, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(temp);
        }
    }
}
