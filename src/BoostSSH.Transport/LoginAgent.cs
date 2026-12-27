using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

public sealed partial class SshShell
{
    // libssh speaks to its agent using blocking send/recv, even on
    // a nonblocking SSH session. Only an already connected, private pair is used.
    // Neither a named pipe handle nor an ambient SSH_AUTH_SOCK is suitable here.
    private async Task<int> AuthenticateAgentAsync(IForwardedAgent broker, string user, string hostKey, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        CancellationToken ct = deadline.Token;
        try
        {
            var pair = OperatingSystem.IsLinux() ? LinuxPair() : await WindowsPairAsync(ct);
            using var local = pair.Local;
            using var peer = pair.Peer;
            using var interrupt = ct.UnsafeRegister(static state => ((Socket)state!).Dispose(), peer);
            Task pump = ServeLoginAsync(peer, broker, user, hostKey, ct);
            try
            {
                Check(SetAgentSocket(session, local.Handle), "Attach private agent");
                var result = await AuthAsync(() => ssh_userauth_agent(session, 0), ct);
                // libssh translates a closed agent socket into SSH_AUTH_DENIED.
                // Preserve caller cancellation and timeouts instead of misreporting a bad key.
                ct.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                // The session must not retain a borrowed socket descriptor after the
                // final libssh call. A rejected public key never produces a sign request.
                SetAgentSocket(session, -1);
                await deadline.CancelAsync();
                try { await pump; }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or SocketException) { }
            }
        }
        catch (Exception e) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException("SSH login was cancelled.", e, token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("SSH login agent timed out.");
        }
    }

    private static unsafe (Socket Local, Socket Peer) LinuxPair()
    {
        const int Unix = 1, Stream = 1, CloseOnExec = 0x80000;
        int* descriptors = stackalloc int[2];
        if (socketpair(Unix, Stream | CloseOnExec, 0, descriptors) != 0)
            throw new IOException("Could not establish a private SSH login channel.");
        var local = new SafeSocketHandle(descriptors[0], ownsHandle: true);
        var peer = new SafeSocketHandle(descriptors[1], ownsHandle: true);
        try { return (new Socket(local), new Socket(peer)); }
        catch { peer.Dispose(); local.Dispose(); throw; }
    }

    private static async Task<(Socket Local, Socket Peer)> WindowsPairAsync(CancellationToken token)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true
        };
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var local = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Socket? peer = null;
        try
        {
            local.ExclusiveAddressUse = true;
            local.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            await local.ConnectAsync(listener.LocalEndPoint!, token);
            peer = await listener.AcceptAsync(token);
            // Both ports are exclusively bound. Refuse a mismatched connection before
            // reading anything or invoking the broker. No listener survives this method.
            if (!Equals(local.LocalEndPoint, peer.RemoteEndPoint) || !Equals(local.RemoteEndPoint, peer.LocalEndPoint))
                throw new IOException("Could not establish a private SSH login channel.");
            local.NoDelay = peer.NoDelay = true;
            return (local, peer);
        }
        catch { peer?.Dispose(); local.Dispose(); throw; }
    }

    private static async Task ServeLoginAsync(Socket peer, IForwardedAgent broker, string user, string hostKey, CancellationToken token)
    {
        // Unnamed AF_UNIX socket pairs do not report Socket.Connected on all Linux
        // hosts. Use send/receive directly and close on any failure to unblock libssh.
        using var io = peer;
        byte[] header = new byte[4];
        byte[]? selected = null;
        for (int i = 0; i < 2; i++)
        {
            await TransferAsync(header, send: false);
            byte[] request = new byte[AgentPacketSize(BinaryPrimitives.ReadInt32BigEndian(header))];
            try
            {
                await TransferAsync(request, send: false);
                if (selected == null) ValidateLoginQuery(request);
                else ValidateLoginRequest(request, user, selected, hostKey);
                byte[] response = await broker.ReplyAsync(request, token).WaitAsync(token);
                try
                {
                    BinaryPrimitives.WriteInt32BigEndian(header, AgentPacketSize(response.Length));
                    if (selected == null) selected = ReadLoginIdentity(response);
                    await TransferAsync(header, send: true);
                    await TransferAsync(response, send: true);
                }
                finally { CryptographicOperations.ZeroMemory(response); }
            }
            finally { CryptographicOperations.ZeroMemory(request); }
        }

        async ValueTask TransferAsync(Memory<byte> buffer, bool send)
        {
            while (!buffer.IsEmpty)
            {
                int count = send ? await io.SendAsync(buffer, SocketFlags.None, token)
                    : await io.ReceiveAsync(buffer, SocketFlags.None, token);
                if (count == 0) throw new EndOfStreamException();
                buffer = buffer[count..];
            }
        }
    }

    internal static void ValidateLoginQuery(ReadOnlySpan<byte> request)
    {
        if (request is not [11]) throw new InvalidDataException("Expected an identity query.");
    }

    internal static byte[] ReadLoginIdentity(ReadOnlySpan<byte> reply)
    {
        ReadOnlySpan<byte> oneKey = [12, 0, 0, 0, 1];
        if (!reply.StartsWith(oneKey)) throw new InvalidDataException("Expected one login key.");
        var fields = reply[5..];
        var key = Field(ref fields);
        _ = Field(ref fields); // public comment
        if (key.IsEmpty || !fields.IsEmpty) throw new InvalidDataException("Invalid login identity.");
        return key.ToArray();
    }

    /// <summary>Validate an unframed signature request against the approved username and
    /// SSH public key blob. The caller must separately enforce host trust and single use.
    /// Forwarded agent traffic uses a different authorization.</summary>
    /// <exception cref="InvalidDataException">The packet is not a matching public-key login.</exception>
    public static void ValidateLoginRequest(ReadOnlySpan<byte> request, string user, ReadOnlySpan<byte> key)
        => ValidateLoginRequest(request, user, key, null);

    /// <summary>Also accept OpenSSH host-bound authentication when its server key matches
    /// the Base64 public host key already verified by the caller.</summary>
    public static void ValidateLoginRequest(ReadOnlySpan<byte> request, string user, ReadOnlySpan<byte> key,
        string? serverHostKeyBase64)
    {
        if (request is not [13, ..]) throw new InvalidDataException("Expected a login signature.");
        request = request[1..];
        if (!Field(ref request).SequenceEqual(key)) throw new InvalidDataException("Login identity changed.");
        var data = Field(ref request);
        if (request.Length != 4 || Field(ref data).Length is < 20 or > 64 ||
            data is not [50, ..]) // SSH_MSG_USERAUTH_REQUEST
            throw new InvalidDataException("Invalid login signature request.");
        data = data[1..];
        if (!Field(ref data).SequenceEqual(Encoding.UTF8.GetBytes(user)) ||
            !Field(ref data).SequenceEqual("ssh-connection"u8))
            throw new InvalidDataException("Login request does not match the approved account.");
        var method = Field(ref data);
        bool hostbound = method.SequenceEqual("publickey-hostbound-v00@openssh.com"u8);
        if ((!hostbound && !method.SequenceEqual("publickey"u8)) || data is not [1, ..])
            throw new InvalidDataException("Invalid login authentication method.");
        data = data[1..];
        var algorithm = Field(ref data);
        var keyFields = key;
        var keyType = Field(ref keyFields);
        bool validAlgorithm = BinaryPrimitives.ReadUInt32BigEndian(request) switch
        {
            2 => keyType.SequenceEqual("ssh-rsa"u8) && algorithm.SequenceEqual("rsa-sha2-256"u8),
            4 => keyType.SequenceEqual("ssh-rsa"u8) && algorithm.SequenceEqual("rsa-sha2-512"u8),
            0 => !keyType.SequenceEqual("ssh-rsa"u8) && algorithm.SequenceEqual(keyType),
            _ => false
        };
        if (!validAlgorithm || !Field(ref data).SequenceEqual(key))
            throw new InvalidDataException("Invalid login key binding.");
        if (hostbound && (serverHostKeyBase64 == null ||
            Convert.ToBase64String(Field(ref data)) != serverHostKeyBase64))
            throw new InvalidDataException("Login request does not match the verified server host key.");
        if (!data.IsEmpty) throw new InvalidDataException("Unexpected login signature fields.");
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> bytes)
    {
        if (!BinaryPrimitives.TryReadUInt32BigEndian(bytes, out uint n) || n > bytes.Length - 4)
            throw new InvalidDataException("Invalid login signature field.");
        var value = bytes.Slice(4, (int)n);
        bytes = bytes[(4 + (int)n)..];
        return value;
    }
}
