using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using BoostSSH.Transport;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

internal sealed class LinuxPty : IShell
{
    private const int Interrupted = 4, IoError = 5, WouldBlock = 11;
    private readonly SafeFileHandle master;
    private readonly CancellationTokenSource closed = new();
    private int pid;

    internal LinuxPty(string file, MoshLaunch? mosh, string? startupFile = null)
    {
        // The PTY supplies stdin and stderr, so Bash's --rcfile invocation
        // is interactive without an extra -i argument. Never use bash -c.
        string[]? args = startupFile != null ? ["--rcfile", startupFile] : mosh?.Arguments.Split(' ');
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var block = startupFile != null ? LocalPty.BashEnvironment(startupFile) :
            mosh?.CreateEnvironmentBlock() ?? ShellEnvironment();
        byte[] environment = Encoding.UTF8.GetBytes(block);
        try
        {
            int error = pty_start(file, home, args?[0] ?? "-i", args?[1], environment, out int fd, out pid);
            if (error != 0) throw new Win32Exception(error);
            master = new SafeFileHandle(fd, true);
        }
        finally
        {
            Array.Clear(block);
            Array.Clear(environment);
        }
    }

    private static char[] ShellEnvironment()
    {
        var block = new StringBuilder("TERM=xterm-256color\0COLORTERM=truecolor\0");
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
        {
            if (pair.Key is "TERM" or "COLORTERM" or "COLUMNS" or "LINES" or "MOSH_KEY") continue;
            block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }
        return block.Append('\0').ToString().ToCharArray();
    }

    public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            int count = (int)read(master, ref MemoryMarshal.GetReference(buffer.Span), (nuint)buffer.Length);
            if (count >= 0) return count;
            int error = Marshal.GetLastPInvokeError();
            if (error == IoError) return 0; // Linux reports EIO when the last slave closes.
            if (error == WouldBlock) await WaitAsync(false, token);
            else if (error != Interrupted) throw new Win32Exception(error);
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)write(master, ref MemoryMarshal.GetReference(bytes.Span), (nuint)bytes.Length);
            if (count > 0) { bytes = bytes[count..]; continue; }
            // WSL1 reports zero rather than EAGAIN while a nonblocking PTY is full.
            int error = count == 0 ? WouldBlock : Marshal.GetLastPInvokeError();
            if (error == WouldBlock) await WaitAsync(true, token);
            else if (error != Interrupted) throw new Win32Exception(error);
        }
    }

    // Poll only under backpressure. Each blocked direction has its own wake-up
    // descriptor, so cancellation never consumes input or wakes the wrong call.
    private async Task WaitAsync(bool writing, CancellationToken token)
    {
        using var wake = new SafeFileHandle(eventfd(0, 0x80000 /* EFD_CLOEXEC */), true);
        if (wake.IsInvalid) throw new Win32Exception();
        using var cancel = token.UnsafeRegister(Wake, wake);
        using var close = closed.Token.UnsafeRegister(Wake, wake);
        int error;
        try { error = await Task.Run(() => pty_wait(master, wake, writing ? 1 : 0)); }
        catch (ObjectDisposedException) when (closed.IsCancellationRequested)
        {
            throw new OperationCanceledException(closed.Token);
        }
        token.ThrowIfCancellationRequested();
        closed.Token.ThrowIfCancellationRequested();
        if (error != 0) throw new Win32Exception(error);

        static void Wake(object? state)
        {
            while (eventfd_write((SafeFileHandle)state!, 1) < 0 && Marshal.GetLastPInvokeError() == Interrupted) { }
        }
    }

    public Task ResizeAsync(int columns, int rows, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var size = new WindowSize(checked((ushort)rows), checked((ushort)columns));
        if (ioctl(master, 0x5414 /* TIOCSWINSZ */, ref size) < 0) throw new Win32Exception();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        int child = Interlocked.Exchange(ref pid, 0);
        if (child <= 0) return ValueTask.CompletedTask;
        closed.Cancel();
        master.Dispose();
        return new ValueTask(Task.Run(() => pty_reap(child)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowSize(ushort rows, ushort columns)
    {
        internal ushort Rows = rows, Columns = columns, Width = 0, Height = 0;
    }

    private const string Native = "libboostssh-pty.so";
    [DllImport(Native, CharSet = CharSet.Ansi)]
    private static extern int pty_start(string file, string home, string arg1, string? arg2,
        byte[] environment, out int fd, out int pid);
    [DllImport(Native)] private static extern int pty_wait(SafeFileHandle fd, SafeFileHandle cancel, int writing);
    [DllImport(Native)] private static extern void pty_reap(int pid);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd(uint value, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int eventfd_write(SafeFileHandle fd, ulong value);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(SafeFileHandle fd, nuint op, ref WindowSize size);
    [DllImport("libc", SetLastError = true)] private static extern nint read(SafeFileHandle fd, ref byte buffer, nuint length);
    [DllImport("libc", SetLastError = true)] private static extern nint write(SafeFileHandle fd, ref byte buffer, nuint length);
}
