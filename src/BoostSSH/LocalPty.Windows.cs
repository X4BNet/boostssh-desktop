using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

internal sealed class WindowsPty : IShell
{
    private readonly FileStream input, output;
    private nint console;

    internal static string Resolve(string shell)
    {
        if (shell.Equals("cmd", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.SystemDirectory, "cmd.exe");
        if (shell.Equals("powershell", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var bash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\bin\bash.exe");
        if (File.Exists(bash)) return bash;
        throw new FileNotFoundException("Install Git for Windows for Bash, or choose PowerShell or cmd.");
    }

    internal WindowsPty(string file, BoostSSH.Transport.MoshLaunch? mosh, string? startupFile = null)
    {
        if (!CreatePipe(out var reader, out var writer, 0, 0)) throw new Win32Exception();
        using var terminalIn = reader;
        input = new FileStream(writer, FileAccess.Write, 4096, false);
        try
        {
            if (!CreatePipe(out reader, out writer, 0, 0)) throw new Win32Exception();
            using var terminalOut = writer;
            output = new FileStream(reader, FileAccess.Read, 4096, false);
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(Size(90, 28), terminalIn, terminalOut, 0, out console));
            StartShell(file, mosh, startupFile);
        }
        catch
        {
            input.Dispose();
            output?.Dispose();
            if (console != 0) ClosePseudoConsole(console);
            throw;
        }
    }

    private void StartShell(string file, BoostSSH.Transport.MoshLaunch? mosh, string? startupFile)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!UpdateProcThreadAttribute(list, 0, 0x20016, console, (nuint)IntPtr.Size, 0, 0))
                    throw new Win32Exception();
                // Keep redirected worker streams out of the shell. With the standard handles
                // explicitly null, Windows connects the child to the pseudoconsole instead.
                const int StartfUseStdHandles = 0x100;
                var info = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfo>(), Attributes = list, Flags = StartfUseStdHandles
                };
                var args = new StringBuilder('"' + file + '"');
                // CreateProcess takes a command line. The validated filename
                // is one quoted argument to Git Bash, never a command string.
                if (startupFile != null)
                    args.Append(" --noprofile --rcfile \"").Append(startupFile.Replace('\\', '/')).Append("\" -i");
                else if (file.EndsWith("bash.exe", StringComparison.OrdinalIgnoreCase)) args.Append(" --login -i");
                if (mosh != null) args.Append(' ').Append(mosh.Arguments);
                var environment = startupFile != null ? LocalPty.BashEnvironment(startupFile) : mosh?.CreateEnvironmentBlock();
                var pinned = default(GCHandle);
                try
                {
                    if (environment != null) pinned = GCHandle.Alloc(environment, GCHandleType.Pinned);
                    if (!CreateProcess(file, args, 0, 0, false, 0x80000 | 0x400,
                        pinned.IsAllocated ? pinned.AddrOfPinnedObject() : 0,
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ref info, out var process))
                        throw new Win32Exception();
                    CloseHandle(process.Thread);
                    CloseHandle(process.Process);
                }
                finally
                {
                    if (pinned.IsAllocated) pinned.Free();
                    if (environment != null) Array.Clear(environment);
                }
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally { Marshal.FreeHGlobal(list); }
    }

    private static int Size(int columns, int rows) => columns | (rows << 16);
    public Task<int> ReadAsync(Memory<byte> bytes, CancellationToken ct) => output.ReadAsync(bytes, ct).AsTask();
    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await input.WriteAsync(bytes, ct);
        await input.FlushAsync(ct);
    }

    public Task ResizeAsync(int columns, int rows, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Marshal.ThrowExceptionForHR(ResizePseudoConsole(console, Size(columns, rows)));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        input.Dispose();
        output.Dispose();
        var handle = Interlocked.Exchange(ref console, 0);
        if (handle != 0) ClosePseudoConsole(handle);
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public nint Reserved2, StdIn, StdOut, StdError, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChildInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    private const string Kernel = "kernel32.dll";
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint security, int size);
    [DllImport(Kernel)]
    private static extern int CreatePseudoConsole(int size, SafeFileHandle input, SafeFileHandle output, int flags, out nint pty);
    [DllImport(Kernel)] private static extern int ResizePseudoConsole(nint pty, int size);
    [DllImport(Kernel)] private static extern void ClosePseudoConsole(nint pty);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attr, nint value, nuint size, nint old, nint result);
    [DllImport(Kernel)] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport(Kernel, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string path, StringBuilder args, nint processAttr, nint threadAttr,
        bool inherit, int flags, nint env, string folder, ref StartupInfo info, out ChildInfo process);
    [DllImport(Kernel)] private static extern bool CloseHandle(nint handle);
}
