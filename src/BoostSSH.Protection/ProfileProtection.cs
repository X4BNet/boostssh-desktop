using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace BoostSSH.Protection;

/// <summary>One protection context per open store. Only local storage uses these envelopes.</summary>
public abstract class ProfileProtection : IDisposable
{
    public static ProfileProtection Open(string root, string store)
    {
        if (OperatingSystem.IsWindows()) return new CurrentUser();
        if (OperatingSystem.IsLinux()) return KeyringProtection.Open(root, store, new SecretService());
        throw new PlatformNotSupportedException();
    }

    public abstract byte[] Protect(byte[] plain, string? name = null);
    public abstract byte[] Unprotect(byte[] data, string? name = null);
    public abstract void Dispose();

    // Preserve the original optional entropy byte-for-byte for existing Windows profiles.
    [SupportedOSPlatform("windows")]
    private sealed class CurrentUser : ProfileProtection
    {
        private static byte[]? Entropy(string? name) => name == null ? null : Encoding.UTF8.GetBytes(name);

        public override byte[] Protect(byte[] plain, string? name) =>
            ProtectedData.Protect(plain, Entropy(name), DataProtectionScope.CurrentUser);

        public override byte[] Unprotect(byte[] data, string? name) =>
            ProtectedData.Unprotect(data, Entropy(name), DataProtectionScope.CurrentUser);

        public override void Dispose() { }
    }
}

public sealed class ProfileKeyException : CryptographicException
{
    internal ProfileKeyException() : base(
        "BoostSSH could not open this profile’s key. Unlock your desktop keyring and try again. " +
        "If you moved this profile, restore its original keyring and keyring.id file.") { }

    internal ProfileKeyException(Exception inner) : base(
        "BoostSSH needs libsecret and a running Secret Service to protect your data.", inner) { }
}
