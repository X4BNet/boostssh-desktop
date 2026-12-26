using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BoostSSH;

internal enum AgentSource { BoostSsh, System, Wsl }
internal sealed record AgentOrigin(AgentSource Source = AgentSource.BoostSsh, string? Distro = null, string? Socket = null);

// One connection to one local agent, owned exclusively by the broker. Never
// reconnect implicitly or let the remote server send raw requests to the agent.
internal sealed partial class NativeAgent : IDisposable
{
    private readonly Stream input, output;
    private readonly Process? relay;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly Lock gate = new();
    private AgentPublicKey[] keys = [];
    private int closed;

    private NativeAgent(Stream input, Stream output, Process? relay)
    {
        this.input = input;
        this.output = output;
        this.relay = relay;
    }

    internal IReadOnlyList<AgentPublicKey> Keys
    {
        get { lock (gate) return keys.Select(k => k with { Blob = k.Blob.ToArray() }).ToArray(); }
    }

    // Narrow the initial snapshot before installing this forward. Unknown,
    // removed and duplicate fingerprints must never widen the selection.
    internal void Select(IEnumerable<string> fingerprints)
    {
        lock (gate)
        {
            var requested = fingerprints.ToArray();
            var selected = keys.Where(k => requested.Contains(k.Id, StringComparer.Ordinal)).ToArray();
            if (selected.Length == 0 || selected.Length != requested.Length)
            {
                keys = [];
                throw new InvalidOperationException("Review the selected keys. A key is missing from the SSH agent.");
            }
            keys = selected;
        }
    }

    internal static async Task<NativeAgent> Connect(AgentOrigin origin, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (origin.Source == AgentSource.Wsl && OperatingSystem.IsWindows())
            {
                var bridge = Process.Start(WslCommand(origin)) ?? throw new IOException();
                return await Attach(bridge.StandardOutput.BaseStream, bridge.StandardInput.BaseStream,
                    timeout.Token, bridge).ConfigureAwait(false);
            }
            if (origin.Source != AgentSource.System || origin.Distro != null || origin.Socket != null)
                throw new InvalidOperationException("Choose a supported SSH agent on this computer.");
            Stream stream = OperatingSystem.IsWindows()
                ? await OpenLocalPipe("openssh-ssh-agent", ServicePid, timeout.Token).ConfigureAwait(false)
                : OperatingSystem.IsLinux() ? await LinuxAgent(timeout.Token).ConfigureAwait(false)
                : throw new PlatformNotSupportedException();
            return await Attach(stream, stream, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException
            or InvalidDataException or TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(origin.Source == AgentSource.Wsl
                ? "Could not reach the WSL agent. Check the distribution, Python 3 and Linux socket path."
                : "Could not reach the local OpenSSH agent. Check that it is running under the expected account.", e);
        }
    }

    internal static async Task<NativeAgent> Attach(Stream input, Stream output, CancellationToken ct, Process? relay = null)
    {
        var agent = new NativeAgent(input, output, relay);
        try
        {
            using var abort = ct.Register(agent.Dispose);
            var initial = ParseKeys(await agent.Exchange([11], ct).ConfigureAwait(false));
            ct.ThrowIfCancellationRequested();
            agent.keys = initial;
            return agent;
        }
        catch { agent.Dispose(); throw; }
    }

    private async Task<byte[]> Exchange(byte[] packet, CancellationToken ct)
    {
        await AgentEndpoint.Write(output, packet, ct).ConfigureAwait(false);
        return await AgentEndpoint.Read(input, AgentCodec.Limit, ct).ConfigureAwait(false);
    }

    internal async Task<byte[]> Reply(byte[] request, CancellationToken ct)
    {
        if (request is not [11] && request is not [13, ..] || request.Length > AgentCodec.Limit)
            return AgentCodec.Reject(request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref closed) != 0) return [5];
            // A cancelled exchange can leave an unread reply. Retire the
            // entire connection, including the WSL helper, before reuse.
            using var abort = token.Register(Dispose);
            if (request is [11])
            {
                var active = ParseKeys(await Exchange([11], token).ConfigureAwait(false));
                lock (gate)
                {
                    keys = keys.Where(old => active.Any(k => k.Blob.AsSpan().SequenceEqual(old.Blob))).ToArray();
                    return closed == 0 ? ListKeys(keys) : [5];
                }
            }
            // Send exactly the bytes that were checked, including the flags.
            var packet = request.ToArray();
            try
            {
                string? expected = AllowedSignature(packet);
                if (expected == null) return [5];
                var response = await Exchange(packet, token).ConfigureAwait(false);
                if (!ValidSignature(response, expected) || AllowedSignature(packet) != expected) return [5];
                return response;
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException
            or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            Dispose();
            ct.ThrowIfCancellationRequested();
            return [5];
        }
        finally { serial.Release(); }
    }

    private string? AllowedSignature(byte[] packet)
    {
        if (!AgentCodec.ParseSign(packet, out var blob, out _, out int flags)) return null;
        lock (gate)
        {
            foreach (var key in keys)
            {
                if (!blob.SequenceEqual(key.Blob)) continue;
                string type = Encoding.ASCII.GetString(Field(ref blob));
                return type == "ssh-rsa"
                    ? flags switch { 2 => "rsa-sha2-256", 4 or 6 => "rsa-sha2-512", _ => null }
                    : flags == 0 ? type : null;
            }
        }
        return null;
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new InvalidDataException();
        int length = BinaryPrimitives.ReadInt32BigEndian(data);
        if ((uint)length > data.Length - 4) throw new InvalidDataException();
        var field = data.Slice(4, length);
        data = data[(length + 4)..];
        return field;
    }

    private static bool Supported(ReadOnlySpan<byte> key)
    {
        var type = Encoding.ASCII.GetString(Field(ref key));
        bool valid = type switch
        {
            "ssh-ed25519" => Field(ref key).Length == 32,
            "ssh-rsa" => !Field(ref key).IsEmpty && !Field(ref key).IsEmpty,
            "ecdsa-sha2-nistp256" => Field(ref key).SequenceEqual("nistp256"u8) && Field(ref key).Length == 65,
            "ecdsa-sha2-nistp384" => Field(ref key).SequenceEqual("nistp384"u8) && Field(ref key).Length == 97,
            "ecdsa-sha2-nistp521" => Field(ref key).SequenceEqual("nistp521"u8) && Field(ref key).Length == 133,
            _ => false
        };
        return valid && key.IsEmpty;
    }

    private static AgentPublicKey[] ParseKeys(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5 || data[0] != 12) throw new InvalidDataException();
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[1..]);
        if (count > 128) throw new InvalidDataException();
        data = data[5..];
        var output = new List<AgentPublicKey>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var blob = Field(ref data);
            var comment = Field(ref data);
            if (!Supported(blob)) continue;
            string id = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
            if (!seen.Add(id)) continue;
            var label = string.Concat(Encoding.UTF8.GetString(comment).Take(256)
                .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim();
            if (label.Length == 0) label = "OpenSSH key";
            output.Add(new(id, label, blob.ToArray(), id));
        }
        if (!data.IsEmpty) throw new InvalidDataException();
        return output.ToArray();
    }

    private static bool ValidSignature(ReadOnlySpan<byte> data, string expected)
    {
        if (data is not [14, ..]) return false;
        data = data[1..];
        var signature = Field(ref data);
        return data.IsEmpty && Field(ref signature).SequenceEqual(Encoding.ASCII.GetBytes(expected)) &&
            !Field(ref signature).IsEmpty && signature.IsEmpty;
    }

    private static byte[] ListKeys(AgentPublicKey[] allowed)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(12);
        Number(allowed.Length);
        foreach (var key in allowed)
        {
            Number(key.Blob.Length);
            stream.Write(key.Blob);
            byte[] label = Encoding.UTF8.GetBytes(key.Label);
            Number(label.Length);
            stream.Write(label);
        }
        return stream.Length <= AgentCodec.Limit ? stream.ToArray() : [5];

        void Number(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            stream.Write(bytes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        lock (gate) keys = [];
        if (relay != null)
        {
            try { if (!relay.HasExited) relay.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            relay.Dispose();
        }
        input.Dispose();
        if (input != output) output.Dispose();
    }
}
