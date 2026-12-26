using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

/// <summary>Peer identity is supplied by Windows, never by the agent client.
/// WslInfo is advisory text from the Linux relay and cannot establish trust.</summary>
internal sealed class AgentPeer(SafeProcessHandle process, int pid, long created, bool wsl, string? wslInfo = null) : IDisposable
{
    internal int Pid => pid;
    internal long Created => created;
    internal bool Wsl => wsl;
    internal string? WslInfo => wslInfo;
    internal IDisposable? Cache { get; set; }
    private bool closed;
    internal bool IsAlive => !closed && AgentEndpoint.Created(process) == Created;

    internal static AgentPeer Open(SafeProcessHandle client, int pid, bool wsl, string? info)
    {
        long created = AgentEndpoint.Created(client);
        if (created <= 0) throw new UnauthorizedAccessException();
        return new(client, pid, created, wsl, info);
    }

    public void Dispose()
    {
        closed = true;
        Cache?.Dispose();
    }
}

/// <summary>One private endpoint per Windows logon, profile and transport. No global
/// OpenSSH service changes, network listener or ticket redemption on this protocol.</summary>
internal sealed partial class AgentEndpoint : IDisposable
{
    private const int MaxClients = 16;
    private readonly CancellationTokenSource stop = new();
    private readonly HashSet<NamedPipeServerStream> handles = [];
    private readonly Func<AgentPeer, byte[], CancellationToken, Task<byte[]>> reply;
    private readonly bool wsl;
    internal string Name { get; }
    internal string Path => @"\\.\pipe\" + Name;
    internal Task Completion { get; }

    internal static string PipeName(bool wsl, string? profileId = null) =>
        $"BoostSSH.{profileId ?? Paths.ProfileId}.{SessionId}.{(wsl ? "WSL" : "Agent")}";

    private static int SessionId
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return self.SessionId;
        }
    }

    internal AgentEndpoint(bool wsl, Func<AgentPeer, byte[], CancellationToken, Task<byte[]>> reply,
        string? name = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        this.wsl = wsl;
        this.reply = reply;
        Name = name ?? PipeName(wsl);
        if (!Name.StartsWith("BoostSSH.", StringComparison.Ordinal) || Name.Contains('\\') || Name.Contains('/'))
            throw new ArgumentException("Invalid BoostSSH agent endpoint.");
        var first = Listen(true);
        Completion = Accept(first, stop.Token);
    }

    // The supervisor may immediately reopen the same pipe after a lock or UI restart.
    // Release every kernel instance before returning, without awaiting user approval.
    public void Dispose()
    {
        stop.Cancel();
        lock (handles)
        {
            foreach (var stream in handles) stream.Dispose();
            handles.Clear();
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task Accept(NamedPipeServerStream next, CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                await next.WaitForConnectionAsync(token).ConfigureAwait(false);
                clients.RemoveAll(t => t.IsCompleted);
                if (clients.Count == MaxClients)
                {
                    var completed = await Task.WhenAny(clients).WaitAsync(token);
                    clients.Remove(completed);
                }
                var current = next;
                // Keep one server handle open even between clients, including
                // when the first request is malformed or disconnected early.
                next = Listen(false);
                clients.Add(Task.Run(() => Serve(current, token)));
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            Dispose();
            await Task.WhenAll(clients);
        }
    }

    private async Task Serve(NamedPipeServerStream stream, CancellationToken token)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(stream.SafePipeHandle, out var pid) ||
                !GetNamedPipeClientSessionId(stream.SafePipeHandle, out var session) || session != SessionId)
                return;
            using var client = OpenProcess(0x1000, false, pid);
            if (client.IsInvalid) return;
            string? info = wsl ? await AgentWsl.ReadInfo(stream, pid, token) : null;
            using var peer = AgentPeer.Open(client, pid, wsl, info);
            while (peer.IsAlive)
            {
                var request = await Read(stream, AgentCodec.Limit, token);
                byte[]? response = null;
                try
                {
                    if (!peer.IsAlive) return;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(2));
                    response = await reply(peer, request, deadline.Token);
                    if (!peer.IsAlive) return;
                    await Write(stream, response, deadline.Token);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(request);
                    if (response != null) CryptographicOperations.ZeroMemory(response);
                }
            }
        }
        catch (Exception) { /* A refused or interrupted peer cannot affect the listener. */ }
        finally
        {
            stream.Dispose();
            lock (handles) handles.Remove(stream);
        }
    }

    internal static async Task<byte[]> Read(Stream stream, int limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, deadline.Token);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size < 1 || size > limit) throw new InvalidDataException("Invalid SSH agent frame.");
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var data = GC.AllocateUninitializedArray<byte>(size);
        try
        {
            await stream.ReadExactlyAsync(data, deadline.Token);
            return data;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(data);
            throw;
        }
    }

    internal static async Task Write(Stream stream, byte[] message, CancellationToken token)
    {
        if (message.Length is < 1 or > AgentCodec.Limit) throw new InvalidDataException("Invalid SSH agent frame.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, message.Length);
        await stream.WriteAsync(header, token);
        await stream.WriteAsync(message, token);
        await stream.FlushAsync(token);
    }

    // Use an explicit logon SID and PIPE_REJECT_REMOTE_CLIENTS. CurrentUserOnly alone
    // also permits other interactive sessions running under the same account.
    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream Listen(bool first)
    {
        lock (handles)
        {
            stop.Token.ThrowIfCancellationRequested();
            var stream = Bind(first);
            handles.Add(stream);
            return stream;
        }
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream Bind(bool first)
    {
        using var identity = WindowsIdentity.GetCurrent();
        const int tokenLogonSid = 28;
        if (!GetTokenInformation(identity.AccessToken, tokenLogonSid, 0, 0, out int length)
            && Marshal.GetLastWin32Error() != 122)
            throw new Win32Exception();
        nint info = Marshal.AllocHGlobal(length);
        nint descriptor = 0;
        try
        {
            if (!GetTokenInformation(identity.AccessToken, tokenLogonSid, info, length, out _) ||
                Marshal.ReadInt32(info) != 1)
                throw new UnauthorizedAccessException();
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(info, IntPtr.Size));
            // Match NamedPipeClientStream(CurrentUserOnly), which compares the token's
            // default Owner SID. An elevated token can have a distinct User SID.
            // Admission is still restricted to this logon by the protected ACL.
            var owner = identity.Owner ?? throw new UnauthorizedAccessException();
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                $"O:{owner.Value}D:P(A;;GA;;;{sid.Value})", 1, out descriptor, 0))
                throw new Win32Exception();
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const int overlapped = 0x40000000, duplex = 3, firstInstance = 0x80000, rejectRemote = 8;
            var handle = CreateNamedPipe(Path, duplex | overlapped | (first ? firstInstance : 0), rejectRemote,
                MaxClients + 2, 4096, 4096, 0, ref security);
            if (handle.IsInvalid) throw new Win32Exception();
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        finally
        {
            if (descriptor != 0) LocalFree(descriptor);
            Marshal.FreeHGlobal(info);
        }
    }

    internal static long Created(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out long born, out long exited, out _, out _) && exited == 0 ? born : 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Length; internal nint Descriptor; internal int Inherit; }

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafePipeHandle CreateNamedPipe(string path, int mode, int flags, int count, int output,
        int input, int timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint handle);
    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, int revision,
        out nint descriptor, nint length);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, nint info,
        int length, out int size);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);
}
