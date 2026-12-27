using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static BoostSSH.Transport.LibSsh;

namespace BoostSSH.Transport;

/// <summary>A connected interactive shell. The SSH session survives changes of terminal view.
/// All calls on a libssh session are serialized, with no lock held during UI or network waits.</summary>
public sealed partial class SshShell : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly HashSet<LocalForward> forwards = [];
    private readonly TimeSpan timeout;
    private nint session;
    private Channel? terminal;
    private SshShell? upstream;
    private IPAddress address = IPAddress.None;

    private SshShell(TimeSpan timeout)
    {
        this.timeout = timeout;
        session = ssh_new();
        if (session == 0) throw new IOException("Could not create an SSH session.");
    }

    public static Task<SshShell> ConnectAsync(SshOptions options, ISshPrompts prompts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(prompts);
        options.Validate();
        if (options.ForwardedAgent != null && !SupportsAgentForwarding)
            throw new PlatformNotSupportedException("SSH agent forwarding requires a full libssh.so.4 build with " +
                "agent callbacks. Install the distribution's libssh-4 package or disable forwarding for this connection.");
        // Key file parsing and native setup should never run on a window's event thread.
        return Task.Run(async () =>
        {
            var shell = await ConnectRouteAsync(options, prompts, cancellationToken);
            try
            {
                await shell.StartShellAsync(options, cancellationToken);
                return shell;
            }
            catch
            {
                await shell.DisposeAsync();
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>Authenticate without opening a remote shell, for managed API tunnels.</summary>
    public static Task<SshShell> ConnectTunnelAsync(SshOptions options, ISshPrompts prompts, CancellationToken token)
    {
        options.Validate();
        return Task.Run(() => ConnectRouteAsync(options, prompts, token), token);
    }

    private static async Task<SshShell> ConnectRouteAsync(SshOptions options, ISshPrompts prompts,
        CancellationToken token)
    {
        var route = options.JumpHosts.ToArray();
        if (route.Length > 8) throw new ArgumentException("An SSH route supports at most eight jump hosts.");
        foreach (var hop in route)
        {
            hop.Options.Validate();
            if (hop.Options.JumpHosts.Count != 0) throw new ArgumentException("Use a flat list of jump hosts.");
        }
        SshShell? previous = null;
        try
        {
            foreach (var hop in route)
                previous = await ConnectCoreAsync(hop.Options, hop.Prompts, previous, token);
            return await ConnectCoreAsync(options, prompts, previous, token);
        }
        catch
        {
            if (previous is not null) await previous.DisposeAsync();
            throw;
        }
    }

    private static async Task<SshShell> ConnectCoreAsync(SshOptions options, ISshPrompts prompts,
        SshShell? previous, CancellationToken token)
    {
        await prompts.ReportPhaseAsync(SshConnectionPhase.Connecting, token);
        // Resolve outside libssh so that a blocked name lookup can be cancelled.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(options.Timeout);
        IPAddress[] addresses;
        try
        {
            // Private names behind a jump are resolved by the SSH server on that hop.
            addresses = previous == null ? await Dns.GetHostAddressesAsync(options.Host, deadline.Token) : [IPAddress.Loopback];
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("SSH host lookup timed out.");
        }
        if (addresses.Length == 0) throw new IOException("No addresses found for SSH host.");

        for (int i = 0; ; ++i)
        {
            token.ThrowIfCancellationRequested();
            var shell = new SshShell(options.Timeout) { upstream = previous, address = addresses[i] };
            try
            {
                int port = previous == null ? options.Port : previous.StartForward(0, options.Host, options.Port, default, shell).Port;
                shell.Configure(options, addresses[i].ToString(), port);
                try
                {
                    await shell.RequestAsync(() => ssh_connect(shell.session), "SSH handshake", token);
                }
                catch (IOException) when (i + 1 < addresses.Length)
                {
                    await shell.DisposeAsync();
                    continue;
                }

                await prompts.ReportPhaseAsync(SshConnectionPhase.VerifyingHost, token);
                var key = shell.GetHostKey(options);
                var trust = await prompts.VerifyHostKeyAsync(key, token).WaitAsync(token);
                if (trust is not (HostKeyDecision.Once or HostKeyDecision.Save))
                    throw new OperationCanceledException("SSH host key was not accepted.", token);

                await prompts.ReportPhaseAsync(SshConnectionPhase.Authenticating, token);
                await shell.AuthenticateAsync(options, prompts, key, token);
                await prompts.ReportPhaseAsync(SshConnectionPhase.Authenticated, token);
                shell.input = SocketReadiness.Create(shell);
                return shell;
            }
            catch
            {
                await shell.DisposeAsync();
                throw;
            }
        }
    }

    private void Configure(SshOptions options, string address, int port)
    {
        if (OperatingSystem.IsLinux() && SupportsAgentForwarding)
            AgentForwarding.RefuseUnsolicited(this);
        // Only the explicitly selected profile controls the transport and authentication.
        Check(ssh_options_set(session, ProcessConfig, 0), "Disable SSH config processing");
        Check(ssh_options_set(session, Host, address), "Set SSH host");
        Check(ssh_options_set(session, Port, port), "Set SSH port");
        Check(ssh_options_set(session, User, options.Username), "Set SSH username");
        Check(ssh_options_set(session, StrictHostKeyCheck, 1), "Set strict key checking");
        if (options.Compression)
            Check(ssh_options_set(session, Compression, "yes"), "Enable compression");
        if (options.RequirePostQuantum)
            Check(ssh_options_set(session, KeyExchange,
                "mlkem768x25519-sha256,mlkem768nistp256-sha256,mlkem1024nistp384-sha384," +
                "sntrup761x25519-sha512,sntrup761x25519-sha512@openssh.com"), "Require hybrid key exchange");
        ssh_set_blocking(session, 0);
    }

    private SshHostKey GetHostKey(SshOptions options)
    {
        Check(ssh_get_server_publickey(session, out nint key), "Read SSH host key");
        try
        {
            Check(ssh_pki_export_pubkey_base64(key, out nint encoded), "Export SSH host key");
            try
            {
                string keyData = Text(encoded);
                string algorithm = Text(ssh_key_type_to_char(ssh_key_type(key)));
                if (keyData.Length == 0 || algorithm.Length == 0)
                    throw new IOException("Invalid SSH host key.");
                // Android uses Base64.NO_WRAP, retaining the final padding character.
                string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(keyData)));
                return new(options.Host, options.Port, algorithm, fingerprint, keyData);
            }
            finally { ssh_string_free_char(encoded); }
        }
        finally { ssh_key_free(key); }
    }

    private async Task StartShellAsync(SshOptions options, CancellationToken token)
    {
        terminal = new Channel(this, terminal: true);
        nint channel = terminal.Handle;
        await RequestAsync(() => ssh_channel_open_session(channel), "Open SSH channel", token);
        if (options.ForwardedAgent is { } agent)
        {
            lock (gate)
            {
                forwarding = new AgentForwarding(this, agent);
                forwarding.Install();
            }
            await RequestAsync(() => ssh_channel_request_auth_agent(channel), "Request agent forwarding", token);
        }
        await RequestAsync(() => ssh_channel_request_pty_size(channel, options.TerminalType,
            options.Columns, options.Rows), "Request terminal", token);
        await RequestAsync(() => ssh_channel_request_shell(channel), "Start shell", token);
        // An agent channel may arrive before a view starts reading the terminal.
        if (forwarding != null)
        {
            lock (gate) input!.StartAgentWatch();
        }
    }

    private async Task<int> RetryAsync(Func<int> operation, int again, string label, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(session == 0, this);
                int result;
                try { result = operation(); }
                finally { input?.DispatchBufferedPackets(); }
                if (result != again)
                {
                    Check(result, label);
                    return result;
                }
            }
            if (Stopwatch.GetElapsedTime(start) >= timeout) throw new TimeoutException(label + " timed out.");
            await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    private Task RequestAsync(Func<int> operation, string label, CancellationToken token) =>
        RetryAsync(operation, Again, label, token);

    internal static string Text(nint value) => Marshal.PtrToStringUTF8(value) ?? string.Empty;

    private IOException Failure(string label) => new($"{label} failed. {Text(ssh_get_error(session))}");

    private void Check(int result, string label)
    {
        if (result < 0) throw Failure(label);
    }

    public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        terminal!.ReadAsync(buffer, cancellationToken);

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        terminal!.WriteAsync(data, cancellationToken);

    public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        SshOptions.ValidateSize(columns, rows);
        return RequestAsync(() => ssh_channel_change_pty_size(terminal!.Handle, columns, rows), "Resize terminal", cancellationToken);
    }

    public async Task<SshFiles> OpenSftpAsync(CancellationToken cancellationToken = default)
    {
        var channel = new Channel(this);
        try
        {
            await RequestAsync(() => ssh_channel_open_session(channel.Handle), "Open SFTP channel", cancellationToken);
            await RequestAsync(() => ssh_channel_request_subsystem(channel.Handle, "sftp"), "Start SFTP", cancellationToken);
            return await SshFiles.InitializeAsync(channel, timeout, cancellationToken);
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public Task<LocalForward> ForwardLocalAsync(int localPort, string host, int port,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SshOptions.ValidateText(host, nameof(host));
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return Task.FromResult(StartForward(localPort, host, port, cancellationToken, null));
    }

    private LocalForward StartForward(int localPort, string host, int port, CancellationToken token, SshShell? client)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(session == 0, this);
            var listener = new LocalForward(this, localPort, host, port, token, client);
            forwards.Add(listener);
            return listener;
        }
    }

    internal bool OwnsConnection(int localPort)
    {
        lock (gate)
        {
            // The only acceptable peer of an internal jump bridge is this libssh IPv4 socket.
            return session != 0 && SocketReadiness.OwnsPort(session, localPort);
        }
    }

    internal void RemoveForward(LocalForward listener)
    {
        lock (gate) forwards.Remove(listener);
    }

    internal async Task<Channel> OpenForwardAsync(string host, int port, IPEndPoint origin, CancellationToken token)
    {
        var channel = new Channel(this);
        try
        {
            await RequestAsync(() => ssh_channel_open_forward(channel.Handle, host, port, origin.Address.ToString(),
                origin.Port), "Open forwarded connection", token);
            return channel;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        LocalForward[] active;
        lock (gate)
        {
            if (session == 0) return;
            active = [.. forwards];
            forwarding?.Stop();
            terminal?.Dispose();
            input?.Dispose();
            ssh_disconnect(session);
            ssh_free(session);
            session = 0;
        }
        if (forwarding != null) await forwarding.ReleaseAsync().ConfigureAwait(false);
        foreach (var listener in active) await listener.DisposeAsync().ConfigureAwait(false);
        if (upstream is not null) await upstream.DisposeAsync().ConfigureAwait(false);
    }
}
