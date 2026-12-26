using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoostSSH.Protection;
using Microsoft.Data.Sqlite;

namespace BoostSSH;

internal sealed record Endpoint(string User, string Host, int Port)
{
    public static Endpoint Parse(string input, int defaultPort)
    {
        input = input.Trim();
        if (input.Length == 0 || input.Any(x => char.IsControl(x) || char.IsWhiteSpace(x)) ||
            input.IndexOfAny(['/', '\\', '#', '?']) >= 0) throw new FormatException("Enter a host or user@host.");
        var user = "";
        int at = input.IndexOf('@');
        if (at >= 0)
        {
            user = input[..at];
            input = input[(at + 1)..];
            if (user.Length == 0 || user.Contains(':') || input.Contains('@'))
                throw new FormatException("Enter only the username before @.");
        }
        string host = input;
        string? port = null;
        if (input.StartsWith('['))
        {
            int end = input.IndexOf(']');
            if (end <= 1 || !IsV6(input[1..end])) throw new FormatException("Invalid IPv6 address.");
            host = input[1..end];
            if (input.Length > end + 1)
            {
                if (input[end + 1] != ':') throw new FormatException("Expected a colon before the port.");
                port = input[(end + 2)..];
            }
        }
        else if (input.Contains(':'))
        {
            int i = input.IndexOf(':');
            if (i == input.LastIndexOf(':')) { host = input[..i]; port = input[(i + 1)..]; }
            else if (!IsV6(input)) throw new FormatException("Put brackets around IPv6 addresses with a port.");
        }
        if (host.Length == 0 || host.IndexOfAny(['[', ']']) >= 0)
            throw new FormatException("Enter a host.");
        if ((port != null && !int.TryParse(port, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out defaultPort)) || defaultPort is < 1 or > 65535)
            throw new FormatException("Port must be between 1 and 65535.");
        return new(user, host, defaultPort);
    }

    private static bool IsV6(string host) => IPAddress.TryParse(host.Split('%')[0], out var ip)
        && ip.AddressFamily == AddressFamily.InterNetworkV6 && !host.EndsWith('%');
    public override string ToString() => (User.Length == 0 ? "" : User + "@")
        + (Host.Contains(':') ? $"[{Host}]" : Host) + ":" + Port;
}

internal sealed record Preferences(bool Tabs = false, bool Ask = true, bool PqOnly = false,
    double Font = 15, bool Dark = false, bool CompactTabs = false);
internal sealed record SavedKey(string Algorithm, string Value);

/// <summary>All values, including pending vault versions and the Google refresh record,
/// are encrypted for this user before crossing the SQLite boundary.</summary>
internal sealed class Profiles : IDisposable
{
    private readonly SqliteConnection db = null!;
    private readonly FileStream lease = null!;
    private readonly ProfileProtection protection = null!;
    internal BrokerChannel? Broker { get; }
    internal Profiles(BrokerChannel broker) => Broker = broker;

    public Profiles(string root)
    {
        Directory.CreateDirectory(root);
        lease = File.Open(Path.Combine(root, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string path = Path.Combine(root, "profiles.db");
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path,
            Pooling = false }.ToString());
        try
        {
            protection = ProfileProtection.Open(root, path);
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = "CREATE TABLE IF NOT EXISTS settings(k TEXT PRIMARY KEY, data BLOB NOT NULL);";
            setup.ExecuteNonQuery();
        }
        catch { Dispose(); throw; }
    }

    public static string TrustKey(string host, int port) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{host.ToLowerInvariant()}:{port}")));

    [MethodImpl(MethodImplOptions.Synchronized)]
    public T? Get<T>(string key) where T : class
    {
        if (Broker != null)
        {
            var bytes = Broker.Call<byte[]?>("setting.read", key);
            return bytes == null ? null : JsonSerializer.Deserialize<T>(bytes);
        }
        using var read = db.CreateCommand();
        read.CommandText = "SELECT data FROM settings WHERE k=$k";
        read.Parameters.AddWithValue("$k", key);
        if (read.ExecuteScalar() is not byte[] data) return null;
        var plain = protection.Unprotect(data, key);
        try { return typeof(T) == typeof(byte[]) ? (T)(object)plain : JsonSerializer.Deserialize<T>(plain); }
        finally { if (typeof(T) != typeof(byte[])) CryptographicOperations.ZeroMemory(plain); }
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Set<T>(string key, T value) where T : class
    {
        if (Broker != null)
        {
            Broker.Call<bool>("setting.write", new ProfileSetting(key, JsonSerializer.SerializeToUtf8Bytes(value)));
            return;
        }
        byte[] plain = value as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(value);
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO settings(k,data) VALUES($k,$data)";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$data", protection.Protect(plain, key));
            cmd.ExecuteNonQuery();
        }
        finally { if (value is not byte[]) CryptographicOperations.ZeroMemory(plain); }
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Remove(string key)
    {
        if (Broker != null) { Broker.Call<bool>("setting.write", new ProfileSetting(key)); return; }
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM settings WHERE k=$k";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Dispose() { protection?.Dispose(); db?.Dispose(); lease?.Dispose(); }
}
