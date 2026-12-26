using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace BoostSSH;

internal enum Op
{
    Launch, Exit, Open, Attach, Attached, Layout, Close, Ended, Input, Resize,
    Scroll, Frame, Drawn, Ready, Files, Download, Upload, Forward, ListForwards, StopForward, ResumeFiles, Result, Notice, AskHost, Password, Challenge, Passphrase, Answer, Fail
}

internal sealed record ForwardTarget(int LocalPort, string Host, int RemotePort);
internal sealed record StartSpec(string Host, int Port, string User, string Protocol,
    string? KeyFile = null, string? PrivateKey = null, string? Startup = null, bool PqOnly = false, StartSpec[]? JumpHosts = null, string? MoshCommand = null,
    ForwardTarget[]? Forwards = null);
internal sealed record Placement(Guid Group, int Index = 0, bool Hidden = false,
    int X = 0, int Y = 0, double Width = 0, double Height = 0, bool Active = false);
internal sealed record SessionAddress(string Protocol, string Endpoint, Guid? ProfileId = null);
internal sealed record Packet(Op Kind, Guid Id = default, string? Text = null, byte[]? Data = null,
    int A = 0, int B = 0, StartSpec? Start = null, Placement? Place = null, Guid Request = default,
    SessionAddress? Address = null);

/// <summary>One ordered full-duplex pipe per child. A private channel incarnation identifies
/// the desktop generation. Commands from an obsolete generation are never forwarded.</summary>
internal sealed partial class Link : IDisposable
{
    internal const int Limit = 8 * 1024 * 1024;
    private readonly Stream pipe;
    private readonly Channel<Packet> messages = Channel.CreateBounded<Packet>(
        new BoundedChannelOptions(64) { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task writer;

    internal Link(Stream pipe)
    {
        this.pipe = pipe;
        writer = Pump();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    internal static Link Connect(string name, int expected, string? launchingImage = null)
    {
        var stream = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            stream.Connect(15000);
            if (!GetNamedPipeServerProcessId(stream.SafePipeHandle, out var pid) || pid != expected)
                throw new UnauthorizedAccessException();
            using var parent = Process.GetProcessById(pid);
            if (launchingImage != null && !WorkerHost.IsParent(expected))
                throw new UnauthorizedAccessException();
            if (!string.Equals(parent.MainModule?.FileName, launchingImage ?? Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException();
            return new Link(stream);
        }
        catch { stream.Dispose(); throw; }
    }

    internal ValueTask Send(Packet packet, CancellationToken token = default) =>
        messages.Writer.WriteAsync(packet, token);

    internal async Task Finish()
    {
        messages.Writer.TryComplete();
        await writer.WaitAsync(TimeSpan.FromSeconds(3));
    }

    private async Task Pump()
    {
        try
        {
            var size = new byte[4];
            await foreach (var packet in messages.Reader.ReadAllAsync())
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(packet, WorkerJson.Default.Packet);
                ValidateSize(bytes.Length);
                BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
                await pipe.WriteAsync(size);
                await pipe.WriteAsync(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
        {
            Dispose();
        }
    }

    internal static void ValidateSize(int length)
    {
        if (length is <= 0 or > Limit) throw new InvalidDataException("Invalid session message size.");
    }

    internal async Task<Packet> Read(CancellationToken token = default)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
        ValidateSize(count);
        byte[] data = GC.AllocateUninitializedArray<byte>(count);
        await pipe.ReadExactlyAsync(data, token);
        return JsonSerializer.Deserialize(data, WorkerJson.Default.Packet) ?? throw new InvalidDataException();
    }

    public void Dispose()
    {
        messages.Writer.TryComplete();
        pipe.Dispose();
    }
}
