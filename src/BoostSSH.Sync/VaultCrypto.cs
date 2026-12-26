using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Sync;

internal static class Wire
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    internal static T Decode<T>(ReadOnlySpan<byte> bytes) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options) ?? throw Invalid();
        }
        catch (JsonException)
        {
            // A JSON error can contain fields from a decrypted identity. Keep diagnostics generic.
            throw Invalid();
        }
    }

    internal static InvalidDataException Invalid() => new("Invalid or unsupported BoostSSH vault data.");

    internal static void RequireId(string? id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) throw Invalid();
    }
}

// Field names, encodings and line breaks follow Android's VaultCrypto.Envelope.
internal sealed record Envelope(int FormatVersion, string Purpose, string VaultId, long Epoch,
    string InstallationId, long Sequence, string SnapshotId, string Salt, string Nonce, string Ciphertext)
{
    internal void Validate()
    {
        if (FormatVersion != 3 || Purpose is not ("snapshot" or "key-wrap") || Epoch < 1 || Sequence < 1
            || Salt.Length != 24 || Nonce.Length != 16 || Ciphertext.Length > VaultCrypto.MaxEnvelope)
            throw Wire.Invalid();
        Wire.RequireId(VaultId);
        Wire.RequireId(InstallationId);
        Wire.RequireId(SnapshotId);
    }

    internal byte[] AdditionalData() => Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"BoostSSH Drive v3\n{Purpose}\n{VaultId}\n{Epoch}\n{InstallationId}\n{Sequence}\n{SnapshotId}\n{Salt}\n{Nonce}"));
}

internal static class VaultCrypto
{
    internal const int MaxEnvelope = 24 * 1024 * 1024;
    internal const int MaxClear = 16 * 1024 * 1024;
    private const int TagLength = 16;

    internal static string RecoveryCode(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw Wire.Invalid();
        Span<byte> packed = stackalloc byte[36];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            key.CopyTo(packed);
            SHA256.HashData(key, digest);
            digest[..4].CopyTo(packed[32..]);
            return "BSR1-" + Convert.ToHexString(packed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(packed);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal static byte[] RecoverySecret(string code)
    {
        Span<char> compact = stackalloc char[77];
        Span<byte> packed = stackalloc byte[36];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            int length = 0;
            foreach (char c in code)
            {
                if (char.IsWhiteSpace(c)) continue;
                if (length == compact.Length) throw InvalidCode();
                compact[length++] = c;
            }
            if (length != compact.Length || !compact[..5].Equals("BSR1-", StringComparison.OrdinalIgnoreCase)
                || Convert.FromHexString(compact[5..], packed, out _, out _) != System.Buffers.OperationStatus.Done)
                throw InvalidCode();
            SHA256.HashData(packed[..32], digest);
            if (!CryptographicOperations.FixedTimeEquals(digest[..4], packed[32..])) throw InvalidCode();
            return packed[..32].ToArray();
        }
        finally
        {
            compact.Clear();
            CryptographicOperations.ZeroMemory(packed);
            CryptographicOperations.ZeroMemory(digest);
        }

        static FormatException InvalidCode() => new("Enter a valid BSR1 recovery code.");
    }

    internal static Envelope Encrypt(ReadOnlySpan<byte> clear, byte[] root, string purpose, string vaultId,
        long epoch, string installationId, long sequence)
    {
        if (clear.Length > MaxClear) throw Wire.Invalid();
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        var envelope = new Envelope(3, purpose, vaultId, epoch, installationId, sequence,
            Guid.NewGuid().ToString(), Convert.ToBase64String(salt), Convert.ToBase64String(nonce), "");
        envelope.Validate();
        byte[] encrypted = new byte[clear.Length + TagLength];
        using var aes = CreateCipher(envelope, root, salt);
        aes.Encrypt(nonce, clear, encrypted.AsSpan(..clear.Length), encrypted.AsSpan(clear.Length),
            envelope.AdditionalData());
        return envelope with { Ciphertext = Convert.ToBase64String(encrypted) };
    }

    internal static byte[] Decrypt(Envelope envelope, byte[] root, string purpose, string vaultId, long epoch)
    {
        envelope.Validate();
        if (envelope.Purpose != purpose || envelope.VaultId != vaultId || envelope.Epoch != epoch)
            throw Wire.Invalid();
        byte[] salt = Convert.FromBase64String(envelope.Salt);
        byte[] nonce = Convert.FromBase64String(envelope.Nonce);
        byte[] encrypted = Convert.FromBase64String(envelope.Ciphertext);
        if (salt.Length != 16 || nonce.Length != 12 || encrypted.Length is < TagLength or > MaxClear + TagLength)
            throw Wire.Invalid();
        using var aes = CreateCipher(envelope, root, salt);
        byte[] clear = new byte[encrypted.Length - TagLength];
        aes.Decrypt(nonce, encrypted.AsSpan(..clear.Length), encrypted.AsSpan(clear.Length), clear,
            envelope.AdditionalData());
        return clear;
    }

    private static AesGcm CreateCipher(Envelope envelope, byte[] root, byte[] salt)
    {
        if (root.Length != 32) throw Wire.Invalid();
        byte[] info = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"BoostSSH Drive HKDF v3\n{envelope.Purpose}\n{envelope.VaultId}\n{envelope.Epoch}"));
        Span<byte> key = stackalloc byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, root, key, salt, info);
            return new AesGcm(key, TagLength);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
