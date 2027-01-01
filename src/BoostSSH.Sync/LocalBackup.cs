using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.IO;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace BoostSSH.Sync;

/// <summary>
/// Android CloudSyncCrypto format 2, independent of the Drive recovery key. The caller owns the
/// stream and must only publish the output file after a successful export.
/// </summary>
public static class LocalBackup
{
    // Transcript and backup operations can overlap. Keep a single 64 MiB
    // derivation active at a time while allowing stream I/O to proceed in parallel.
    private static readonly Lock DerivationGate = new();
    private const int MaxCiphertext = 128 * 1024 * 1024;
    private sealed record Kdf(string Name, string Salt, int MemoryKiB, int Iterations, int Parallelism);
    private sealed record CipherData(string Name, string Nonce, string Ciphertext);
    private sealed record Header(int FormatVersion, int SchemaVersion, string BackupId, string DeviceId,
        string CreatedAt, Kdf Kdf, CipherData Cipher)
    {
        internal byte[] AdditionalData => Encoding.UTF8.GetBytes($"2\n1\n{BackupId}\n{DeviceId}\n{CreatedAt}");

        internal byte[] Derive(string password)
        {
            Wire.RequireId(BackupId);
            if (FormatVersion != 2 || SchemaVersion != 1 || Kdf.Name != "argon2id" || Kdf.MemoryKiB != 65536
                || Kdf.Iterations != 3 || Kdf.Parallelism != 1 || Cipher.Name != "AES-256-GCM"
                || !CreatedAt.Contains('T') || !CreatedAt.EndsWith('Z')
                || !DateTimeOffset.TryParse(CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw Wire.Invalid();
            byte[] salt = Decode(Kdf.Salt);
            if (salt.Length != 16 || Decode(Cipher.Nonce).Length != 12) throw Wire.Invalid();
            byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                lock (DerivationGate)
                {
                    if (WslBackup.Required)
                        return WslBackup.Derive(passwordBytes, salt, Kdf.Iterations, Kdf.MemoryKiB);

                    var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                        .WithVersion(Argon2Parameters.Version13)
                        .WithSalt(salt).WithMemoryAsKB(Kdf.MemoryKiB).WithIterations(Kdf.Iterations)
                        .WithParallelism(Kdf.Parallelism).Build();
                    var generator = new Argon2BytesGenerator();
                    generator.Init(parameters);
                    byte[] key = new byte[32];
                    generator.GenerateBytes(passwordBytes, key);
                    return key;
                }
            }
            finally { CryptographicOperations.ZeroMemory(passwordBytes); }
        }

        internal GcmBlockCipher Open(byte[] key, bool encrypt)
        {
            var cipher = new GcmBlockCipher(new AesEngine());
            cipher.Init(encrypt, new AeadParameters(new KeyParameter(key), 128, Decode(Cipher.Nonce), AdditionalData));
            return cipher;
        }
    }

    private static byte[] Decode(string value) =>
        Convert.FromBase64String(value.PadRight((value.Length + 3) / 4 * 4, '='));

    private static Header NewHeader(string device) => new(2, 1, Guid.NewGuid().ToString(), device,
        DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        new("argon2id", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('='), 65536, 3, 1),
        new("AES-256-GCM", Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)), ""));

    /// <summary>Wrap an Android transcript epoch key in the CloudSyncCrypto v2 envelope.</summary>
    public static byte[] WrapKey(ReadOnlySpan<byte> key, string passphrase, string deviceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        if (key.Length != 32) throw Wire.Invalid();
        var header = NewHeader(deviceId);
        byte[] derived = header.Derive(passphrase);
        try
        {
            using var aes = new AesGcm(derived, 16);
            Span<byte> packet = stackalloc byte[48];
            aes.Encrypt(Decode(header.Cipher.Nonce), key, packet[..32], packet[32..], header.AdditionalData);
            return Wire.Encode(header with { Cipher = header.Cipher with { Ciphertext = Convert.ToBase64String(packet) } });
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    /// <summary>Authenticate the epoch binding and unwrap exactly one 256-bit transcript key.</summary>
    public static byte[] UnwrapKey(ReadOnlySpan<byte> envelope, string passphrase, string expectedDeviceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        ArgumentException.ThrowIfNullOrEmpty(expectedDeviceId);
        if (envelope.Length > 64 * 1024) throw Wire.Invalid();
        var header = Wire.Decode<Header>(envelope);
        if (header.DeviceId != expectedDeviceId) throw Wire.Invalid();
        byte[] packet = Decode(header.Cipher.Ciphertext);
        if (packet.Length != 48) throw Wire.Invalid();
        byte[] derived = header.Derive(passphrase);
        try
        {
            using var aes = new AesGcm(derived, 16);
            var root = new byte[32];
            aes.Decrypt(Decode(header.Cipher.Nonce), packet.AsSpan(0, 32), packet.AsSpan(32), root, header.AdditionalData);
            return root;
        }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    /// <summary>Write an encrypted personal backup without copying the entire payload into a string.</summary>
    public static Task ExportAsync(SyncState state, Stream destination, string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        return Task.Run(() =>
        {
            if (state.Conflicts.Count > 0) throw new InvalidOperationException("Resolve conflicts before making a backup.");
            var header = NewHeader(state.Data.Device);
            byte[] metadata = Wire.Encode(header);
            ReadOnlySpan<byte> marker = "\"ciphertext\":\""u8;
            int split = metadata.AsSpan().IndexOf(marker) + marker.Length;
            byte[] key = header.Derive(passphrase);
            try
            {
                destination.Write(metadata.AsSpan(0, split));
                using (var encoded = new CryptoStream(destination, new ToBase64Transform(), CryptoStreamMode.Write, leaveOpen: true))
                using (var encrypted = new CipherStream(encoded, null, new BufferedAeadBlockCipher(header.Open(key, true))))
                using (var json = new Utf8JsonWriter(encrypted))
                {
                    BackupRows.Write(state, json, MaxCiphertext - 16, cancellationToken);
                }
                destination.Write(metadata.AsSpan(split));
                destination.Flush();
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }, cancellationToken);
    }

    /// <summary>Verify before parsing. A failed or cancelled import leaves the caller's state unchanged.</summary>
    public static Task<SyncState> ImportAsync(SyncState state, Stream source, string passphrase,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        return Task.Run(() =>
        {
            using var spool = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 32768, FileOptions.DeleteOnClose);
            var header = ReadEnvelope(source, spool, cancellationToken);
            byte[] key = header.Derive(passphrase);
            try
            {
                Verify(header.Open(key, false), spool, cancellationToken);
                spool.Position = 0;
                using var clear = new CipherStream(spool, new BufferedAeadBlockCipher(header.Open(key, false)), null);
                return BackupRows.Merge(state, clear, cancellationToken);
            }
            catch (InvalidCipherTextException)
            {
                throw new InvalidDataException("Incorrect backup passphrase or damaged backup.");
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }, cancellationToken);
    }

    private static void Verify(GcmBlockCipher cipher, Stream spool, CancellationToken cancellation)
    {
        byte[] input = new byte[32768], scratch = new byte[32768 + 16];
        try
        {
            spool.Position = 0;
            int length;
            while ((length = spool.Read(input)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                cipher.ProcessBytes(input.AsSpan(0, length), scratch);
            }
            cipher.DoFinal(scratch);
        }
        finally { CryptographicOperations.ZeroMemory(scratch); }
    }

    // The ciphertext is a single potentially 170 MiB JSON string. Stream it to a private,
    // delete-on-close file while retaining only the bounded metadata for strict JSON parsing.
    private static Header ReadEnvelope(Stream input, Stream spool, CancellationToken cancellation)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), false, 32768, leaveOpen: true);
        var metadata = new StringBuilder();
        bool found = false;
        int Next()
        {
            if (metadata.Length >= 64 * 1024) throw Wire.Invalid();
            int c = reader.Read();
            if (c == -1) throw Wire.Invalid();
            metadata.Append((char)c);
            return c;
        }
        int NonSpace()
        {
            int c;
            do { c = Next(); } while (c is '\r' or '\n' or '\t' or ' ');
            return c;
        }

        while (reader.Peek() != -1)
        {
            if (Next() != '"') continue;
            int start = metadata.Length - 1;
            int c;
            while ((c = Next()) != '"')
                if (c == '\\') Next();
            var name = Wire.Decode<string>(Encoding.UTF8.GetBytes(metadata.ToString(start, metadata.Length - start)));
            if (name != "ciphertext" || reader.Peek() is ',' or '}') continue;
            if (found || NonSpace() != ':' || NonSpace() != '"') throw Wire.Invalid();
            ReadBase64(reader, spool, cancellation);
            metadata.Append('"');
            found = true;
        }
        if (!found || spool.Length is < 16 or > MaxCiphertext) throw Wire.Invalid();
        return Wire.Decode<Header>(Encoding.UTF8.GetBytes(metadata.ToString()));
    }

    private static void ReadBase64(TextReader reader, Stream spool, CancellationToken cancellation)
    {
        char[] chars = new char[32768];
        byte[] bytes = new byte[24576];
        int count = 0;
        bool padding = false;
        char[] digits = new char[4];
        while (true)
        {
            int c = reader.Read();
            if (c == '\\')
            {
                c = reader.Read();
                if (c == 'u')
                {
                    // Unicode escapes occur in older Gson exports.
                    if (reader.ReadBlock(digits, 0, 4) != 4 ||
                        !int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out c))
                        throw Wire.Invalid();
                }
                else if (c != '/') throw Wire.Invalid();
                if (c == '"') throw Wire.Invalid();
            }
            if (c == '"')
            {
                if (count == 0) return;
                while (count % 4 != 0) chars[count++] = '=';
            }
            else
            {
                if (c < 0 || c > 127 || char.IsWhiteSpace((char)c) || padding && c != '=') throw Wire.Invalid();
                padding = c == '=';
                chars[count++] = (char)c;
                if (count < chars.Length) continue;
            }
            cancellation.ThrowIfCancellationRequested();
            if (!Convert.TryFromBase64Chars(chars.AsSpan(0, count), bytes, out var n)
                || n > MaxCiphertext - spool.Length) throw Wire.Invalid();
            spool.Write(bytes.AsSpan(0, n));
            count = 0;
            if (c == '"') return;
        }
    }
}
