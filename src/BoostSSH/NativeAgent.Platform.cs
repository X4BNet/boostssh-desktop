using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

internal sealed partial class NativeAgent
{
    internal static async Task<Stream> OpenLocalPipe(string name, Func<int> serverPid, CancellationToken ct)
    {
        int expected = serverPid();
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try
        {
            await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
            // The Windows service runs under a different user. Check the
            // running service PID on both sides of connect before any write.
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) ||
                pid != expected || pid != serverPid()) throw new UnauthorizedAccessException();
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    private static int ServicePid()
    {
        const int connect = 1, queryStatus = 4, running = 4;
        nint manager = OpenSCManager(null, null, connect);
        if (manager == 0) throw new UnauthorizedAccessException();
        try
        {
            nint service = OpenService(manager, "ssh-agent", queryStatus);
            if (service == 0) throw new UnauthorizedAccessException();
            try
            {
                if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) ||
                    status.State != running || status.Pid <= 0) throw new UnauthorizedAccessException();
                return status.Pid;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal int Type, State, Controls, Win32Code, ServiceCode, Checkpoint, WaitHint, Pid, Flags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenSCManager(string? machine, string? database, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenService(nint manager, string name, int access);
    [DllImport("advapi32.dll")]
    private static extern bool QueryServiceStatusEx(nint service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    internal static string SocketPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Contains("//", StringComparison.Ordinal)
            || path.Split('/').Any(part => part is "." or "..") || path.Any(char.IsControl)
            || Encoding.UTF8.GetByteCount(path) > 107 || path.StartsWith("/tmp/boostssh-", StringComparison.Ordinal))
            throw new InvalidOperationException("Choose an absolute Linux path to a local OpenSSH agent socket.");
        return path;
    }

    private static Task<Stream> LinuxAgent(CancellationToken ct) =>
        LinuxAgent(Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"), ct);

    internal static async Task<Stream> LinuxAgent(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("SSH_AUTH_SOCK is missing. Exit BoostSSH completely and start it from a shell with an active SSH agent.");
        var address = new UnixDomainSocketEndPoint(SocketPath(path));
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(address, ct).ConfigureAwait(false);
            const int solSocket = 1, soPeerCred = 17;
            uint size = (uint)Marshal.SizeOf<Credentials>(), length = size;
            if (getsockopt(socket.SafeHandle, solSocket, soPeerCred, out var peer, ref length) != 0 ||
                size != length || peer.Uid != geteuid() || peer.Pid <= 0 || peer.Pid == Environment.ProcessId)
                throw new UnauthorizedAccessException();
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { internal int Pid; internal uint Uid, Gid; }

    [DllImport("libc")]
    private static extern uint geteuid();
    [DllImport("libc")]
    private static extern int getsockopt(SafeSocketHandle descriptor, int level, int option,
        out Credentials credentials, ref uint length);

    internal static ProcessStartInfo WslCommand(AgentOrigin origin)
    {
        var distro = origin.Distro;
        if (origin.Source != AgentSource.Wsl || string.IsNullOrWhiteSpace(distro) || distro.Length > 128 ||
            !char.IsAsciiLetterOrDigit(distro[0]) ||
            distro.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or ' ')))
            throw new InvalidOperationException("Enter the installed WSL distribution name.");
        return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                "--distribution", distro, "--exec", "/usr/bin/python3", "-I", "-B", "-c",
                Bridge.Replace("\r\n", "\n"), SocketPath(origin.Socket)
            }
        };
    }

    // No shell or user-provided source code. Process cancellation closes
    // stdin, which must also interrupt a pending agent response inside WSL.
    private const string Bridge = """
        import os, select, socket, struct, sys
        path = os.path.realpath(sys.argv[1])
        if path.startswith('/tmp/boostssh-'):
            sys.exit(1)
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as agent:
            agent.settimeout(5)
            agent.connect(path)
            pid, uid, _ = struct.unpack('3i', agent.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            if uid != os.geteuid() or pid <= 0:
                sys.exit(1)

            def read(count):
                data = bytearray()
                while len(data) < count:
                    ready, _, _ = select.select([agent, 0], [], [], 90)
                    if 0 in ready or agent not in ready:
                        sys.exit(1)
                    part = agent.recv(count - len(data))
                    if not part:
                        sys.exit(1)
                    data.extend(part)
                return data

            def size(header):
                length, = struct.unpack('>I', header)
                if not 0 < length <= 262144:
                    sys.exit(1)
                return length

            while True:
                header = sys.stdin.buffer.read(4)
                if not header:
                    break
                length = size(header)
                request = sys.stdin.buffer.read(length)
                if len(request) != length or (request != b'\x0b' and request[0] != 13):
                    sys.exit(1)
                agent.sendall(header + request)
                header = read(4)
                sys.stdout.buffer.write(header + read(size(header)))
                sys.stdout.buffer.flush()
        """;
}
