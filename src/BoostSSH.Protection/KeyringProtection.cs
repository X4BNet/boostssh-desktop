using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Protection;

internal interface IKeyring
{
    void Store(Guid id, ReadOnlySpan<byte> key);
    void Read(Guid id, Span<byte> key);
}

internal sealed class KeyringProtection : ProfileProtection
{
    private const int NonceSize = 12, TagSize = 16, HeaderSize = 4 + NonceSize + TagSize;
    private static ReadOnlySpan<byte> Magic => "BSP1"u8;
    private readonly AesGcm cipher;
    private readonly string store;

    private KeyringProtection(ReadOnlySpan<byte> key, string store)
    {
        this.store = Path.GetFileName(store);
        cipher = new AesGcm(key, TagSize);
    }

    internal static KeyringProtection Open(string root, string store, IKeyring keyring)
    {
        // The only local metadata is a random, non-secret lookup ID. Keep a live
        // cipher per store so recording never calls D-Bus for individual packets.
        string path = Path.Combine(root, "keyring.id");
        Span<byte> key = stackalloc byte[32];
        try
        {
            if (!File.Exists(path))
            {
                using var lease = Acquire(path + ".lock");
                if (!File.Exists(path))
                {
                    if (File.Exists(store)) throw new ProfileKeyException();
                    Guid fresh = Guid.NewGuid();
                    RandomNumberGenerator.Fill(key);
                    keyring.Store(fresh, key);
                    string temp = path + "." + fresh.ToString("N");
                    try
                    {
                        File.WriteAllText(temp, fresh.ToString("N"));
                        File.Move(temp, path);
                    }
                    finally { File.Delete(temp); }
                }
            }
            // A locked service or lost key must never cause silent key replacement.
            if (new FileInfo(path).Length != 32 || !Guid.TryParseExact(File.ReadAllText(path), "N", out var id))
                throw new ProfileKeyException();
            keyring.Read(id, key);
            return new KeyringProtection(key, store);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static IDisposable Acquire(string path)
    {
        // The desktop and workers can open different stores on first launch.
        for (int n = 0; ; ++n)
        {
            try
            {
                // Leave the empty lock file in place. Unlinking it could let
                // the next opener lock a different inode before our release.
                return File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (n < 600) { Thread.Sleep(50); }
        }
    }

    private byte[] Context(string? name) => Encoding.UTF8.GetBytes($"BoostSSH/BSP1/{store}/{name}");

    public override byte[] Protect(byte[] plain, string? name)
    {
        byte[] data = new byte[checked(HeaderSize + plain.Length)];
        Magic.CopyTo(data);
        var nonce = data.AsSpan(Magic.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        lock (cipher)
            cipher.Encrypt(nonce, plain, data.AsSpan(HeaderSize), data.AsSpan(HeaderSize - TagSize, TagSize), Context(name));
        return data;
    }

    public override byte[] Unprotect(byte[] data, string? name)
    {
        if (data.Length < HeaderSize || !data.AsSpan().StartsWith(Magic)) throw new CryptographicException();
        byte[] plain = new byte[data.Length - HeaderSize];
        try
        {
            lock (cipher)
                cipher.Decrypt(data.AsSpan(Magic.Length, NonceSize), data.AsSpan(HeaderSize),
                    data.AsSpan(HeaderSize - TagSize, TagSize), plain, Context(name));
            return plain;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("Could not verify protected profile data.", ex);
        }
    }

    public override void Dispose() => cipher.Dispose();
}
