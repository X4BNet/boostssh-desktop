using System.Buffers.Binary;
using System.Text;
using BoostSSH.Sync;
using IOPath = System.IO.Path;

namespace BoostSSH;

internal sealed partial class AgentEndpoint
{
    internal static string Alias(SyncedConnection item)
    {
        var label = string.IsNullOrWhiteSpace(item.Name) ? item.Host : item.Name;
        return string.Concat(label.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-')).Trim('-');
    }

    // Only an explicitly opted-in subset is exported. Routing and login policy stay in
    // BoostSSH. Avoid silently turning a routed connection into a direct SSH connection.
    internal static string Export(string directory, IEnumerable<SyncedConnection> connections,
        AgentCodec codec, bool wsl = false)
    {
        var root = IOPath.Combine(IOPath.GetFullPath(directory), "ssh-" + Guid.NewGuid().ToString("N"));
        string prefix = root.Replace('\\', '/');
        if (root.Any(char.IsControl) || root.IndexOfAny(['"', '%', '$', '#']) >= 0 ||
            !char.IsAsciiLetter(prefix[0]) || !prefix[1..].StartsWith(":/", StringComparison.Ordinal))
            throw new IOException("Choose a local folder without configuration metacharacters.");
        if (wsl) prefix = "/mnt/" + char.ToLowerInvariant(prefix[0]) + prefix[2..];
        var agent = wsl ? "SSH_AUTH_SOCK" : (@"\\.\pipe\" + PipeName(false)).Replace(@"\", @"\\");
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var config = new StringBuilder("# BoostSSH public configuration. Use ssh -F <this file> <alias>.\n");
        var files = new Dictionary<string, string>();
        var keys = codec.Keys.ToDictionary(k => k.Id);
        foreach (var item in connections)
        {
            if (item.Protocol != "ssh" || item.ViaId != null || item.IdentityId is null ||
                !keys.TryGetValue(item.IdentityId, out var key))
                continue;
            if (!Safe(item.Host, ".-_:") || !Safe(item.Username, "._-@") || item.Port is < 1 or > 65535)
                throw new InvalidOperationException("Check the SSH host, port and login before exporting aliases.");
            var alias = Alias(item);
            if (alias.Length is 0 or > 128 || !aliases.Add(alias))
                throw new InvalidOperationException("Use distinct SSH connection names containing letters or numbers.");
            string file = "key-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key.Blob)) + ".pub";
            var type = Encoding.ASCII.GetString(key.Blob, 4, BinaryPrimitives.ReadInt32BigEndian(key.Blob));
            files[file] = type + " " + Convert.ToBase64String(key.Blob) + "\n";
            config.Append($"\nHost {alias}\n  HostName {item.Host}\n  User {item.Username}\n  Port {item.Port}\n")
                .Append($"  IdentityAgent {agent}\n  IdentitiesOnly yes\n  IdentityFile \"{prefix}/{file}\"\n")
                .Append("  ForwardAgent no\n");
        }
        if (aliases.Count == 0)
            throw new InvalidOperationException("Select a direct SSH connection with an enabled agent key.");
        Directory.CreateDirectory(root);
        foreach (var (name, contents) in files) File.WriteAllText(IOPath.Combine(root, name), contents);
        string result = IOPath.Combine(root, "config");
        File.WriteAllText(result, config.ToString());
        return result;
    }

    private static bool Safe(string value, string separators) =>
        value.Length is > 0 and <= 255 && value[0] != '-' &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || separators.Contains(c));
}
