using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BoostSSH.Sync;
using Renci.SshNet;

namespace BoostSSH;

internal sealed record AgentPublicKey(string Id, string Label, byte[] Blob, string Fingerprint);

/// <summary>One frozen selection of public keys. The broker owns the resolver and
/// checks connection permissions, collection membership and lock state on every use.</summary>
internal sealed class AgentCodec
{
    internal const int Limit = 256 * 1024;
    private const int MaxKeys = 128;
    private sealed record Entry(AgentPublicKey Public, byte[] Revision);
    private readonly List<Entry> entries = [];
    private readonly Func<string, SyncedIdentity?> resolve;
    private readonly byte[] revisionKey = RandomNumberGenerator.GetBytes(32);
    private AgentCodec(Func<string, SyncedIdentity?> resolve) => this.resolve = resolve;

    internal IReadOnlyList<AgentPublicKey> Keys => entries.Select(x => x.Public).ToArray();

    internal static AgentCodec Create(IEnumerable<SyncedIdentity> candidates,
        Func<string, SyncedIdentity?> resolve, bool all = false)
    {
        var codec = new AgentCodec(resolve);
        var keys = candidates.Where(key => !all || !string.IsNullOrWhiteSpace(key.PrivateKey))
            .Take(MaxKeys + 1).ToArray();
        if (keys.Length > MaxKeys)
            throw new InvalidOperationException("At most 128 identities can be used by an SSH agent.");
        if (!all && keys.Length == 0)
            throw new InvalidOperationException("Select at least one SSH key.");
        foreach (var identity in keys)
        {
            try
            {
                using var key = Open(identity);
                var algorithm = key.HostKeyAlgorithms.First();
                if (algorithm.Name is not ("ssh-ed25519" or "ssh-rsa" or "ecdsa-sha2-nistp256"
                    or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521"))
                    throw new NotSupportedException();
                var blob = algorithm.Data;
                var label = string.Concat(identity.Name.Take(256).Where(c => !char.IsControl(c)));
                codec.entries.Add(new Entry(new(identity.Id, label, blob, Fingerprint(blob)), codec.Revision(identity)));
            }
            catch (Exception)
            {
                // All means all usable keys. Explicit selections fail as a unit.
                if (all) continue;
                // Do not propagate provider messages, key contents or passphrases to a window.
                throw new InvalidOperationException("Cannot unlock an agent key. Check its format and saved passphrase.");
            }
        }
        if (keys.Length != 0 && codec.entries.Count == 0)
            throw new InvalidOperationException("No keys could be unlocked. Check the saved formats and passphrases.");
        return codec;
    }

    private static PrivateKeyFile Open(SyncedIdentity identity)
    {
        var raw = identity.PrivateKey;
        if (raw.Length > 1024 * 1024)
            throw new InvalidDataException();
        var header = raw.AsSpan().TrimStart();
        if (!header.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal) &&
            !header.StartsWith("-----BEGIN RSA PRIVATE KEY-----", StringComparison.Ordinal) &&
            !header.StartsWith("-----BEGIN EC PRIVATE KEY-----", StringComparison.Ordinal) &&
            !header.StartsWith("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal) &&
            !header.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal))
            throw new NotSupportedException();
        byte[] input = Encoding.UTF8.GetBytes(raw);
        try
        {
            using var stream = new MemoryStream(input, writable: false);
            return new PrivateKeyFile(stream, identity.Passphrase);
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    // The running agent may lose access after an edit. It can never acquire a new identity
    // until the user starts a new selection. Store a keyed revision, not a password verifier.
    private byte[] Revision(SyncedIdentity identity)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, revisionKey);
        void Append(string field)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
            hash.AppendData(length);
            hash.AppendData(MemoryMarshal.AsBytes(field.AsSpan()));
        }
        Append(identity.Id);
        Append(identity.Name);
        Append(identity.Username);
        Append(identity.Password);
        Append(identity.PrivateKey);
        Append(identity.Passphrase);
        Append(identity.SnippetId ?? "");
        return hash.GetHashAndReset();
    }

    private SyncedIdentity? Current(Entry entry)
    {
        var identity = resolve(entry.Public.Id);
        return identity != null && CryptographicOperations.FixedTimeEquals(entry.Revision, Revision(identity))
            ? identity : null;
    }

    private static string Fingerprint(ReadOnlySpan<byte> blob) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');

    // Match Android's bounded AgentProtocol. Reject unsupported extensions distinctly.
    internal static byte[] Reject(byte[] packet) => packet is [27, ..] ? [(byte)28] : [(byte)5];

    internal static (string Operation, string Fingerprint) Operation(byte[] packet)
    {
        if (packet is [11]) return ("List keys", "");
        return ParseSign(packet, out var key, out _, out _) ? ("Sign", Fingerprint(key)) : ("", "");
    }

    internal static bool ParseSign(ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> key,
        out ReadOnlySpan<byte> data, out int flags)
    {
        key = data = default;
        flags = 0;
        if (packet.Length is < 14 or > Limit || packet[0] != 13)
            return false;
        int keySize = BinaryPrimitives.ReadInt32BigEndian(packet[1..]);
        if (keySize < 1 || keySize > packet.Length - 13) return false;
        key = packet.Slice(5, keySize);
        var rest = packet[(5 + keySize)..];
        if (BinaryPrimitives.ReadInt32BigEndian(rest) != rest.Length - 8) return false;
        data = rest[4..^4];
        flags = BinaryPrimitives.ReadInt32BigEndian(rest[^4..]);
        return (flags & ~6) == 0;
    }

    internal byte[] Reply(byte[] packet)
    {
        try
        {
            if (packet is [11]) return ListKeys();
            if (ParseSign(packet, out var key, out var data, out int flags))
            {
                foreach (var entry in entries)
                {
                    if (!key.SequenceEqual(entry.Public.Blob) || Current(entry) is not { } current)
                        continue;
                    using var loaded = Open(current);
                    var method = loaded.HostKeyAlgorithms.First();
                    if (!key.SequenceEqual(method.Data)) break;
                    if (method.Name == "ssh-rsa")
                    {
                        if (flags == 0) break; // RSA SHA-1 is forbidden.
                        var name = (flags & 4) != 0 ? "rsa-sha2-512" : "rsa-sha2-256";
                        method = loaded.HostKeyAlgorithms.First(algorithm => algorithm.Name == name);
                    }
                    else if (flags != 0) break;
                    var input = data.ToArray();
                    byte[]? signature = null;
                    try
                    {
                        signature = method.Sign(input);
                        if (Current(entry) == null) break;
                        byte[] result = new byte[5 + signature.Length];
                        result[0] = 14;
                        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1), signature.Length);
                        signature.CopyTo(result, 5);
                        return result;
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(input);
                        if (signature != null) CryptographicOperations.ZeroMemory(signature);
                    }
                }
            }
        }
        catch (Exception) { /* Resolve, parse and provider failures all deny this operation. */ }
        return Reject(packet);
    }

    private byte[] ListKeys()
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 12, 0, 0, 0, 0 });
        var seen = new HashSet<string>();
        foreach (var entry in entries)
        {
            if (Current(entry) == null || !seen.Add(entry.Public.Fingerprint)) continue;
            Write(entry.Public.Blob);
            Write(Encoding.UTF8.GetBytes(entry.Public.Label));
            if (stream.Length > Limit) return [5];
        }
        var result = stream.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(1), seen.Count);
        return result;

        void Write(byte[] field)
        {
            Span<byte> count = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(count, field.Length);
            stream.Write(count);
            stream.Write(field);
        }
    }
}
