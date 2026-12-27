using System.Buffers.Binary;
using System.Text.Json;

namespace BoostSSH.Launching;

// No credentials, arbitrary command text, filesystem paths, or worker controls.
public sealed record LaunchRequest(Guid RequestId, string? ConnectionId = null, string? Destination = null,
    string Protocol = "ssh", string? Username = null, int? Port = null, string? Name = null,
    string? SnippetId = null, bool NewWindow = false, bool Tab = false, bool Agent = false,
    string? ProfileId = null, string? VaultId = null)
{
    public void Validate()
    {
        if (RequestId == Guid.Empty || NewWindow && Tab || Port is < 1 or > 65535 ||
            Protocol is not ("ssh" or "mosh" or "telnet" or "local"))
            throw new ArgumentException("Invalid launch options.");
        foreach (var text in new[] { ConnectionId, Destination, Username, Name, SnippetId, ProfileId, VaultId })
            if (text != null && (string.IsNullOrWhiteSpace(text) || text.Length > 1024 || text.Any(char.IsControl)))
                throw new ArgumentException("Launch values must be nonempty text without control characters.");
        if (ConnectionId != null && Destination != null ||
            Agent && (ConnectionId != null || Destination != null || NewWindow || Tab || SnippetId != null) ||
            Destination == null && (Username != null || Port != null || Name != null || Protocol != "ssh") ||
            ConnectionId == null && Destination == null && (NewWindow || Tab || SnippetId != null))
            throw new ArgumentException("Choose a saved connection, a destination, or the agent. Destination overrides require --destination.");
    }

    public byte[] Encode()
    {
        Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        if (bytes.Length > Limit) throw new ArgumentException("Launch request is too large.");
        return bytes;
    }

    public const int Limit = 16 * 1024;
    public static LaunchRequest Decode(byte[] bytes)
    {
        if (bytes.Length is 0 or > Limit) throw new InvalidDataException("Invalid launch request size.");
        var request = JsonSerializer.Deserialize<LaunchRequest>(bytes) ?? throw new InvalidDataException("Missing launch request.");
        request.Validate();
        return request;
    }

    public static async Task Write(Stream stream, LaunchRequest request, CancellationToken token)
    {
        var bytes = request.Encode();
        var size = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        await stream.WriteAsync(size, token);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    // EOF before the header preserves activation by older clients.
    public static async Task<LaunchRequest?> Read(Stream stream, CancellationToken token)
    {
        var size = new byte[4];
        if (await stream.ReadAsync(size.AsMemory(0, 1), token) == 0) return null;
        await stream.ReadExactlyAsync(size.AsMemory(1), token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length is <= 0 or > Limit) throw new InvalidDataException("Invalid launch request size.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return Decode(bytes);
    }
}
