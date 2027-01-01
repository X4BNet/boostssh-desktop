using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;

namespace BoostSSH.Sync;

// WSL1 can produce inconsistent results in the managed AVX2 path when a GC
// interrupts a backup. Use the same Android format through a native call there.
// WSL2 uses a Linux kernel with a different release string.
internal static class WslBackup
{
    internal static bool Required => OperatingSystem.IsLinux() && Avx2.IsSupported &&
        Environment.OSVersion.Version is { Major: 4, Minor: 4 } &&
        IsWsl1(File.ReadAllText("/proc/sys/kernel/osrelease").Trim());

    internal static bool IsWsl1(string release) =>
        release.StartsWith("4.4.0-", StringComparison.Ordinal) &&
        release.EndsWith("-Microsoft", StringComparison.OrdinalIgnoreCase);

    private const string Sodium = "libsodium.so.23";

    [DllImport(Sodium)] private static extern int sodium_init();
    [DllImport(Sodium)] private static extern int crypto_pwhash_alg_argon2id13();
    [DllImport(Sodium)] private static extern int crypto_pwhash([Out] byte[] output, ulong length,
        byte[] password, ulong passwordLength, byte[] salt, ulong iterations, nuint memory, int algorithm);

    internal static byte[] Derive(byte[] password, byte[] salt, int iterations, int memoryKiB)
    {
        if (salt.Length != 16) throw Wire.Invalid();
        var key = new byte[32];
        try
        {
            if (sodium_init() < 0 || crypto_pwhash(key, (ulong)key.Length, password, (ulong)password.Length,
                salt, (ulong)iterations, checked((nuint)memoryKiB * 1024), crypto_pwhash_alg_argon2id13()) != 0)
                throw new InvalidOperationException("Could not prepare the backup key on WSL1.");
            return key;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException("Install libsodium23 to use passphrase protection on WSL1.", ex);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }
}
