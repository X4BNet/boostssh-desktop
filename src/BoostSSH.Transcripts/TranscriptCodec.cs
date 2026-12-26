using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BoostSSH.Transcripts;

internal sealed record TranscriptPayload(string Destination, string State, long Started, long Ended, TranscriptEvent[] Lines);
internal sealed record PartId(Guid Session, Guid Part, int Sequence);
internal sealed record Segment(int Version, Guid Session, Guid Part, int Sequence, string Previous,
    byte[] Data, string? Epoch = null, string? Wrapped = null, byte[]? Nonce = null)
{
    [JsonIgnore]
    internal PartId Id => new(Session, Part, Sequence);

    // Never reserialize Wrapped for AAD. Android binds the exact header string, including JSON escapes.
    internal byte[] AdditionalData() => Encoding.UTF8.GetBytes(FormattableString.Invariant(
        $"boostssh-transcript-v1\n{Session}\n{Part}\n{Sequence}\n{Previous}\n{Epoch}\n{Wrapped}"));
}

[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(Segment))]
[JsonSerializable(typeof(TranscriptPayload))]
internal partial class TranscriptJson : JsonSerializerContext { }

internal static class TranscriptCodec
{
    internal const int MaxFile = 512 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    // The NativeAOT recorder and the desktop reader use the same strict wire options.
    internal static readonly TranscriptJson RecordingJson = new(new JsonSerializerOptions(Json));

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static byte[] Encode(Segment header, TranscriptPayload payload, byte[]? key)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(payload, RecordingJson.TranscriptPayload);
        try
        {
            var packet = header with { Data = plain };
            if (key != null)
            {
                byte[] nonce = RandomNumberGenerator.GetBytes(12);
                byte[] data = new byte[plain.Length + 16];
                using var cipher = new AesGcm(key, 16);
                cipher.Encrypt(nonce, plain, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), header.AdditionalData());
                packet = header with { Data = data, Nonce = nonce };
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, RecordingJson.Segment);
            if (bytes.Length > MaxFile) throw Invalid();
            return bytes;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static Segment Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxFile) throw Invalid();
        var p = JsonSerializer.Deserialize(bytes, RecordingJson.Segment) ?? throw Invalid();
        if (p.Version != 1 || p.Sequence is < 0 or > 100000 ||
            (p.Sequence == 0 ? p.Previous != "" : p.Previous.Length != 64 || p.Previous.Any(c => !char.IsAsciiHexDigitLower(c))))
            throw Invalid();
        if (p.Epoch is null)
        {
            if (p.Nonce != null || p.Wrapped != null) throw Invalid();
        }
        else if (!Guid.TryParseExact(p.Epoch, "D", out _) || p.Wrapped is null || p.Nonce is not { Length: 12 } ||
            p.Data.Length < 16) throw Invalid();
        return p;
    }

    internal static TranscriptPayload Decode(Segment packet, byte[]? key)
    {
        byte[] clear = packet.Data;
        if (packet.Epoch != null)
        {
            if (key == null) throw new CryptographicException("A transcript passphrase is required.");
            var encrypted = packet.Data.AsSpan();
            clear = new byte[encrypted.Length - 16];
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(packet.Nonce, encrypted[..^16], encrypted[^16..], clear, packet.AdditionalData());
        }
        try
        {
            var result = JsonSerializer.Deserialize(clear, RecordingJson.TranscriptPayload) ?? throw Invalid();
            if (result.Destination.Length > 2048 || result.Started is < 1 or > 253402300799999 ||
                result.State.Length > 32 || result.Lines.Length > 4096 ||
                result.Lines.Any(e => e == null || e.Time < 1 || e.Kind.Length > 32 || e.Text.Length > 8192))
                throw Invalid();
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal static InvalidDataException Invalid() => new("The transcript is incomplete or invalid.");
}
