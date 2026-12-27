using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BoostSSH.Sync;

namespace BoostSSH.Kubernetes;

internal partial interface IKubeProfiles
{
    KubeProfileView Create(byte[] setup) => throw new NotSupportedException();
    KubeProfileView Unlock(Guid id, byte[] password) => throw new NotSupportedException();
    KubeProfileView Protect(Guid id, Guid generation, byte[] password) => throw new NotSupportedException();
}

internal sealed record ProtectedCluster(byte[] WrappedKey, byte[] Nonce, byte[] Ciphertext, byte[] Tag)
{
    // Limit the extra working set to one 64 MiB derivation even if multiple
    // workspaces request a profile unlock at once.
    private static readonly Lock derivation = new();
    internal static byte[] Wrap(byte[] key, string password, Guid id)
    {
        lock (derivation) return LocalBackup.WrapKey(key, password, Purpose(id));
    }

    internal byte[] Unwrap(string password, Guid id)
    {
        lock (derivation) return LocalBackup.UnwrapKey(WrappedKey, password, Purpose(id));
    }

    internal static string Purpose(Guid id) => "boostssh.kubernetes.credentials.v1/" + id.ToString("N");

    internal static LocalProfile Seal(LocalProfile profile, byte[] key, byte[] wrappedKey)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(profile.Config);
        try
        {
            var envelope = new ProtectedCluster(wrappedKey, RandomNumberGenerator.GetBytes(12), new byte[data.Length], new byte[16]);
            using var aes = new AesGcm(key, envelope.Tag.Length);
            aes.Encrypt(envelope.Nonce, data, envelope.Ciphertext, envelope.Tag, Encoding.UTF8.GetBytes(Purpose(profile.Id)));
            var visible = profile.Config.Contexts.Select(c => c with
                { Authority = null, Token = null, Key = null, Certificate = null, Oidc = null, Protected = true }).ToArray();
            return profile with { Protection = envelope, Config = profile.Config with { Contexts = visible } };
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal KubeConfig Open(Guid id, byte[] key)
    {
        byte[] data = new byte[Ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Nonce, Ciphertext, Tag, data, Encoding.UTF8.GetBytes(Purpose(id)));
            return JsonSerializer.Deserialize<KubeConfig>(data) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

internal sealed partial class KubeProfiles
{
    private readonly Lock unlockGate = new();
    private readonly Dictionary<Guid, byte[]> unlocked = [];

    private bool IsLocked(LocalProfile profile)
    {
        lock (unlockGate) return profile.Protection != null && !unlocked.ContainsKey(profile.Id);
    }

    private void ClearUnlockedProfiles()
    {
        lock (unlockGate)
        {
            foreach (var bytes in unlocked.Values) CryptographicOperations.ZeroMemory(bytes);
            unlocked.Clear();
        }
    }

    private void Remember(Guid id, byte[] key)
    {
        lock (unlockGate)
        {
            if (unlocked.Remove(id, out var previous)) CryptographicOperations.ZeroMemory(previous);
            unlocked[id] = key.ToArray();
        }
    }

    private void Forget(Guid id)
    {
        if (unlocked.Remove(id, out var key)) CryptographicOperations.ZeroMemory(key);
    }

    public KubeProfileView Protect(Guid id, Guid generation, byte[] password)
    {
        try
        {
            lock (unlockGate)
            {
                var rows = store.Load();
                var current = rows.SingleOrDefault(p => p.Id == id && p.Generation == generation) ??
                    throw new InvalidDataException("This profile changed. Reopen it before changing protection.");
                var plain = OpenCredentials(current) with { Protection = null };
                if (password.Length == 0)
                {
                    if (current.Protection == null) throw new InvalidDataException("Enter a new passphrase.");
                    store.Save(rows.Select(p => p.Id == id ? plain : p));
                    Forget(id);
                    return View(plain);
                }
                byte[] key = RandomNumberGenerator.GetBytes(32);
                try
                {
                    var wrapped = ProtectedCluster.Wrap(key, new UTF8Encoding(false, true).GetString(password), id);
                    var changed = ProtectedCluster.Seal(plain, key, wrapped);
                    store.Save(rows.Select(p => p.Id == id ? changed : p));
                    Remember(id, key);
                    return View(changed with { Config = plain.Config });
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private byte[] Key(Guid id) => unlocked.TryGetValue(id, out var bytes)
        ? bytes : throw new InvalidDataException("Unlock this Kubernetes profile first.");

    public KubeProfileView Unlock(Guid id, byte[] password)
    {
        // Serialize the complete read/verify/remember operation with Close,
        // replacement and passphrase changes. Otherwise a late unlock can cache
        // the old key after the window has closed or the profile was re-keyed.
        lock (unlockGate) return UnlockCore(id, password);
    }

    private KubeProfileView UnlockCore(Guid id, byte[] password)
    {
        try
        {
            var profile = store.Load().Single(p => p.Id == id);
            if (profile.Protection == null) return View(profile);
            var key = profile.Protection.Unwrap(new UTF8Encoding(false, true).GetString(password), id);
            try
            {
                var config = profile.Protection.Open(id, key);
                Remember(id, key);
                return View(profile with { Config = config });
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception) { throw new InvalidDataException("Unable to unlock this profile. Check the passphrase."); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }
}
