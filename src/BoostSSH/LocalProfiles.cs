using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoostSSH.Protection;
using Microsoft.Data.Sqlite;

namespace BoostSSH;

/// <summary>All values, including pending vault versions and the Google refresh record,
/// are encrypted for this user before crossing the SQLite boundary.</summary>
internal sealed class LocalProfiles : IDisposable
{
    private readonly SqliteConnection db = null!;
    private readonly FileStream lease = null!;
    private readonly ProfileProtection protection = null!;
    public LocalProfiles(string root)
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

    [MethodImpl(MethodImplOptions.Synchronized)]
    public T? Get<T>(string key) where T : class
    {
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
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM settings WHERE k=$k";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.ExecuteNonQuery();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Dispose() { protection?.Dispose(); db?.Dispose(); lease?.Dispose(); }
}
