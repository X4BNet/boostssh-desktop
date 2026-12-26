using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace BoostSSH.Tests;

public sealed class LinkTests
{
    [Fact]
    public void ProcessIdentityBindsTheLocalProfileAndTheExecutingImage()
    {
        var platform = ProcessPlatform.Current;
        string first = platform.Instance("first");
        Assert.Equal(first, platform.Instance("first"));
        Assert.NotEqual(first, platform.Instance("second"));
        string scope = platform.Instance(Guid.NewGuid().ToString("N"));
        using var original = platform.ClaimInstance(scope, out bool created);
        Assert.True(created);
        try
        {
            using var existing = platform.ClaimInstance(scope, out bool duplicate);
            Assert.False(duplicate);
        }
        finally { original.ReleaseMutex(); }
        Assert.True(platform.MatchesImage(Environment.ProcessId, Environment.ProcessPath!));
        Assert.False(platform.MatchesImage(Environment.ProcessId, Environment.ProcessPath + ".other"));
        Assert.False(platform.IsParent(Environment.ProcessId));
        if (OperatingSystem.IsLinux())
        {
            Assert.False(platform.MatchesImage(Environment.ProcessId, Environment.ProcessPath!.ToUpperInvariant()));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyConnectToExpectedParent(bool matches)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var connecting = server.WaitForConnectionAsync(stop.Token);
        if (!matches)
        {
            Assert.Throws<UnauthorizedAccessException>(() => Link.Connect(name,-1));
            await connecting;
            return;
        }
        using var child = Link.Connect(name,Environment.ProcessId);
        await connecting;
        Assert.True(ProcessPlatform.Current.IsPeer(server, Environment.ProcessId));
        Assert.False(ProcessPlatform.Current.IsPeer(server, -1));
        using var parent = new Link(server);
        await parent.Send(new(Op.Ready),stop.Token);
        Assert.Equal(Op.Ready,(await child.Read(stop.Token)).Kind);
        await child.Send(new(Op.Close),stop.Token);
        Assert.Equal(Op.Close,(await parent.Read(stop.Token)).Kind);
        await parent.Finish();
        await child.Finish();
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(Link.Limit + 1, "")]
    [InlineData(4, "null")]
    public async Task InvalidEnvelopeCannotCreateSession(int length, string data)
    {
        using var input = new MemoryStream([..BitConverter.GetBytes(length),..Encoding.UTF8.GetBytes(data)]);
        using var link = new Link(input);
        await Assert.ThrowsAsync<InvalidDataException>(() => link.Read(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IncompleteFrameFailsAndBrokenWriterShutsDown()
    {
        using var input = new MemoryStream([5,0,0,0,0]);
        using var link = new Link(input);
        await Assert.ThrowsAsync<EndOfStreamException>(() => link.Read(TestContext.Current.CancellationToken));
        input.Close();
        await link.Send(new(Op.Launch), TestContext.Current.CancellationToken);
        await link.Finish();
        await Assert.ThrowsAsync<System.Threading.Channels.ChannelClosedException>(
            () => link.Send(new(Op.Close),TestContext.Current.CancellationToken).AsTask());
    }
}
