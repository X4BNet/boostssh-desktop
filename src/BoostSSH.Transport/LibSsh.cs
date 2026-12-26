using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace BoostSSH.Transport;

// libssh 0.12.2 public C ABI. Windows x64 and ARM64 use their platform calling convention.
internal static unsafe partial class LibSsh
{
    private const string Library = "ssh.dll";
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
    internal static partial int ssh_options_set(nint session, int option, in int value);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ssh_options_set(nint session, int option, string value);
    [LibraryImport(Library)]
    internal static partial void ssh_set_blocking(nint session, int blocking);
    [LibraryImport(Library)]
    internal static partial int ssh_connect(nint session);
    [LibraryImport(Library)]
    internal static partial nint ssh_get_fd(nint session);
    [LibraryImport("ws2_32.dll")]
    internal static partial int getsockname(nint socket, byte* address, ref int length);
    [LibraryImport("ws2_32.dll", SetLastError = true)]
    internal static partial int WSAEventSelect(nint socket, Microsoft.Win32.SafeHandles.SafeWaitHandle handle, int mask);
    [LibraryImport("ws2_32.dll")]
    internal static partial int WSAEnumNetworkEvents(nint socket, Microsoft.Win32.SafeHandles.SafeWaitHandle handle, int* events);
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
