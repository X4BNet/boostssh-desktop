using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace BoostSSH.Transport;

// libssh's public C ABI. Windows ships a pinned DLL, Linux uses the distro's
// versioned runtime soname (no development symlink or PATH lookup required).
internal static unsafe partial class LibSsh
{
    private const string Library = "ssh.dll";
    private static readonly Lazy<nint> LinuxLibrary = new(() => NativeLibrary.Load("libssh.so.4"));
    private static readonly Lazy<bool> LinuxAgent = new(() =>
    {
        try { return HasAgentCallbacks(name => NativeLibrary.TryGetExport(LinuxLibrary.Value, name, out _)); }
        catch (DllNotFoundException) { return false; }
    });

    internal static bool AgentSupported => OperatingSystem.IsWindows() ||
        (OperatingSystem.IsLinux() && LinuxAgent.Value);

    // Stock libssh dispatches client agent opens only in builds with WITH_SERVER.
    // Check for its message dispatcher as well as the public client entry points.
    // No server is started and no local SSH agent environment is consulted.
    internal static bool HasAgentCallbacks(Func<string, bool> exports) =>
        exports("ssh_execute_message_callbacks") && exports("ssh_channel_request_auth_agent") &&
        exports("ssh_set_callbacks") && exports("ssh_set_channel_callbacks") &&
        exports("ssh_event_new") && exports("ssh_event_add_session") &&
        exports("ssh_event_dopoll") && exports("ssh_event_free");

    static LibSsh()
    {
        if (OperatingSystem.IsLinux())
            NativeLibrary.SetDllImportResolver(typeof(LibSsh).Assembly, static (name, _, _) =>
                name == Library ? LinuxLibrary.Value : 0);
    }

    internal const int Again = -2, Eof = -127;
    internal const int AuthDenied = 1, AuthPartial = 2, AuthInfo = 3, AuthAgain = 4;
    internal const int Password = 2, PublicKey = 4, Interactive = 16;
    internal const int Host = 0, Port = 1, User = 4, StrictHostKeyCheck = 21, Compression = 22,
        KeyExchange = 24, ProcessConfig = 38;

    [LibraryImport(Library)]
    internal static partial nint ssh_new();
    [LibraryImport(Library)]
    internal static partial void ssh_free(nint session);
    [LibraryImport(Library)]
    internal static partial void ssh_disconnect(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_error(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_kex_algo(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_cipher_in(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_cipher_out(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_hmac_in(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_hmac_out(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_serverbanner(nint session);
    [LibraryImport(Library)]
    internal static partial int ssh_options_set(nint session, int option, in int value);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_options_set(nint session, int option, string value);
    [LibraryImport(Library)]
    internal static partial void ssh_set_blocking(nint session, int blocking);
    [LibraryImport(Library)]
    internal static partial void ssh_set_counters(nint session, nint socketCounters, ulong* packetCounters);
    [LibraryImport(Library)]
    internal static partial int ssh_connect(nint session);
    // socket_t is a pointer-sized SOCKET on Windows and a signed int on Unix.
    [LibraryImport(Library, EntryPoint = "ssh_get_fd")]
    internal static partial nint WindowsSocket(nint session);
    [LibraryImport(Library, EntryPoint = "ssh_get_fd")]
    internal static partial int LinuxSocket(nint session);
    [LibraryImport(Library)]
    internal static partial int ssh_get_server_publickey(nint session, out nint key);
    [LibraryImport(Library)]
    internal static partial int ssh_pki_export_pubkey_base64(nint key, out nint value);
    [LibraryImport(Library)]
    internal static partial int ssh_key_type(nint key);
    [LibraryImport(Library)]
    internal static partial nint ssh_key_type_to_char(int type);
    [LibraryImport(Library)]
    internal static partial void ssh_string_free_char(nint value);
    [LibraryImport(Library)]
    internal static partial void ssh_key_free(nint key);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_none(nint session, nint user);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_list(nint session, nint user);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_password(nint session, nint user, nint password);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_publickey(nint session, nint user, nint key);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_agent(nint session, nint user);
    [LibraryImport(Library, EntryPoint = "ssh_set_agent_socket")]
    private static partial int WindowsAgentSocket(nint session, nint socket);
    [LibraryImport(Library, EntryPoint = "ssh_set_agent_socket")]
    private static partial int LinuxAgentSocket(nint session, int socket);
    internal static int SetAgentSocket(nint session, nint socket) => OperatingSystem.IsLinux()
        ? LinuxAgentSocket(session, checked((int)socket)) : WindowsAgentSocket(session, socket);
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int socketpair(int family, int type, int protocol, int* pair);
    [LibraryImport(Library)]
    internal static partial int ssh_set_callbacks(nint session, nint callbacks);
    [LibraryImport(Library)]
    internal static partial int ssh_set_channel_callbacks(nint channel, nint callbacks);
    [LibraryImport(Library)]
    internal static partial int ssh_pki_import_privkey_base64(nint data, nint passphrase, nint callback, nint state, out nint key);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_kbdint(nint session, nint user, nint submethods);
    [LibraryImport(Library)]
    internal static partial nint ssh_userauth_kbdint_getname(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_userauth_kbdint_getinstruction(nint session);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_kbdint_getnprompts(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_userauth_kbdint_getprompt(nint session, uint index, out byte echo);
    [LibraryImport(Library)]
    internal static partial int ssh_userauth_kbdint_setanswer(nint session, uint index, nint answer);
    [LibraryImport(Library)]
    internal static partial nint ssh_channel_new(nint session);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_open_session(nint channel);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_channel_open_forward(nint channel, string host, int port, string sourceHost, int sourcePort);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_channel_request_subsystem(nint channel, string subsystem);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_channel_request_pty_size(nint channel, string term, int columns, int rows);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_request_shell(nint channel);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_request_auth_agent(nint channel);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_poll(nint channel, int stderr);
    [LibraryImport(Library)]
    internal static partial nint ssh_event_new();
    [LibraryImport(Library)]
    internal static partial int ssh_event_add_session(nint events, nint session);
    [LibraryImport(Library)]
    internal static partial int ssh_event_dopoll(nint events, int timeout);
    [LibraryImport(Library)]
    internal static partial void ssh_event_free(nint events);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_channel_request_exec(nint channel, string command);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_change_pty_size(nint channel, int columns, int rows);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_read_nonblocking(nint channel, byte* buffer, uint size, int stderr);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_write(nint channel, byte* buffer, uint size);
    [LibraryImport(Library)]
    internal static partial int ssh_channel_send_eof(nint channel);
    [LibraryImport(Library)]
    internal static partial void ssh_channel_free(nint channel);
}
