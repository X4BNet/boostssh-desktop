using System.IO.Pipes;
using System.Text;
using BoostSSH.Kubernetes;

namespace BoostSSH.Tests;

public sealed class KubernetesBashTests
{
    private sealed class Shell : IShell
    {
        internal bool Disposed;
        internal byte[] Input = [];
        internal (int, int) Size;
        internal int Length = 2;
        public Task<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            "ok"u8.CopyTo(buffer.Span);
            return Task.FromResult(Length);
        }
        public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            Input = bytes.ToArray();
            return Task.CompletedTask;
        }
        public Task ResizeAsync(int columns, int rows, CancellationToken token)
        {
            Size = (columns, rows);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    private static string[] Args(KubernetesBash shell, params string[] words) =>
        ["--kube-query", shell.Channel, Environment.ProcessId.ToString(), .. words];

    [Fact]
    public async Task BootstrapAndPtyAreScopedToOneTerminal()
    {
        string path = "";
        var fake = new Shell();
        var token = TestContext.Current.CancellationToken;
        await using (var shell = new KubernetesBash((_, _) => throw new Exception(), file => { path = file; return fake; }))
        {
            string script = await File.ReadAllTextAsync(path, token);
            Assert.Contains($"--kube-query {shell.Channel} {Environment.ProcessId} \"$@\"", script);
            Assert.DoesNotContain('\r', script);
            Assert.DoesNotContain("kubeconfig", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"a'\''b", KubernetesBash.Bootstrap("a'b", shell.Channel));
            Assert.Throws<InvalidDataException>(() => KubernetesBash.Bootstrap("a\nb", shell.Channel));
            await shell.Write([65, 66], token);
            await shell.Resize(128, 36, token);
            Assert.Equal("AB"u8.ToArray(), fake.Input);
            Assert.Equal((128, 36), fake.Size);
            Assert.Equal("ok"u8.ToArray(), (await shell.Next(token)).Data);
            fake.Length = 0;
            Assert.True((await shell.Next(token)).Complete);
        }
        Assert.False(File.Exists(path));
        Assert.True(fake.Disposed);
    }

    [Fact]
    public void MissingBashRemovesBootstrap()
    {
        string path = "";
        Assert.Throws<FileNotFoundException>(() => new KubernetesBash((_, _) => throw new Exception(), file =>
        {
            path = file;
            throw new FileNotFoundException();
        }));
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public async Task LocalClientMustReceiveApprovalForEveryRequestAndNeverGetsExceptionText()
    {
        List<string> commands = [];
        await using var shell = new KubernetesBash((line, _) =>
        {
            commands.Add(line);
            return line switch
            {
                "get pods" => Task.FromResult("pod · test\n"),
                "get nodes" => Task.FromResult(new string('a', ClusterProtocol.MaxResponse + 1)),
                "events" => throw new OperationCanceledException(),
                _ => throw new InvalidOperationException("private failure")
            };
        }, _ => new Shell());
        using var output = new MemoryStream();
        foreach (string[] bad in new string[][]
        {
            [], ["--kube-query", "bad", "1", "version"],
            ["--kube-query", shell.Channel, "bad", "version"],
            ["--kube-query", shell.Channel, "0", "version"],
            Args(shell), Args(shell, "get", ""), Args(shell, "get pods"), Args(shell, new string[33])
        }) Assert.Equal(2, await KubernetesBash.QueryAsync(bad, output));
        Assert.Equal(1, await KubernetesBash.QueryAsync(Args(shell, "config", "view"), output));
        Assert.Empty(commands);
        foreach (string line in new[] { "get pods", "events", "get nodes", "version", "get pods" })
            Assert.Equal(line == "get pods" ? 0 : 1, await KubernetesBash.QueryAsync(Args(shell, line.Split(' ')), output));
        Assert.Equal(new[] { "get pods", "events", "get nodes", "version", "get pods" }, commands);
        Assert.Equal("pod · test\npod · test\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task PipeRejectsInvalidRequestsAndRemainsUsable()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        List<string> accepted = [];
        await using var shell = new KubernetesBash((line, _) =>
        {
            accepted.Add(line);
            return Task.FromResult("ok");
        }, _ => new Shell());
        foreach (var packet in new Packet[] { new(Op.Result), new(Op.Call, Text: "version", A: 0),
            new(Op.Call, Text: "config view", A: Environment.ProcessId) })
        {
            using var pipe = new NamedPipeClientStream(".", "BoostSSH.Kube." + shell.Channel, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            using var link = new Link(pipe);
            await link.Send(packet, timeout.Token);
            try { Assert.Equal(Op.Fail, (await link.Read(timeout.Token)).Kind); }
            catch (IOException) when (packet.A == 0) { }
        }
        Assert.Empty(accepted);
        using var output = new MemoryStream();
        Assert.Equal(0, await KubernetesBash.QueryAsync(Args(shell, "version"), output));
        Assert.Equal("version", Assert.Single(accepted));
    }
}
