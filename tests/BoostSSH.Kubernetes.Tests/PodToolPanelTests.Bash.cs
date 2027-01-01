using System.Text;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using BoostSSH.TerminalView;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    private sealed class FakeBash : IWorkspaceTerminal
    {
        internal readonly Channel<WorkspaceFrame> Frames = Channel.CreateUnbounded<WorkspaceFrame>();
        internal readonly List<string> Writes = [];
        internal readonly List<(int Columns, int Rows)> Sizes = [];
        internal Func<string, CancellationToken, Task<string>> Query = null!;
        internal bool Disposed;

        internal IWorkspaceTerminal Open(Func<string, CancellationToken, Task<string>> query)
        {
            Query = query;
            return this;
        }

        public Task<WorkspaceFrame> Next(CancellationToken token) => Frames.Reader.ReadAsync(token).AsTask();

        public Task Write(byte[] data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Writes.Add(Encoding.UTF8.GetString(data));
            return Task.CompletedTask;
        }

        public Task Resize(int columns, int rows, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Sizes.Add((columns, rows));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Frames.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private static Window LaunchBash(Host host)
    {
        Click(host.Window, "kubectl…");
        var console = Assert.Single(host.Window.OwnedWindows);
        Click(console, "Open local Bash…");
        return host.Window.OwnedWindows.Single(w => w != console);
    }

    [AvaloniaFact]
    public async Task HostedBashOpensFromTheSessionMenuAndKeepsItsOwnQueryApproval()
    {
        using var tabs = new FakeTabs();
        var fake = new FakeBash();
        using var host = new Host(terminalHost: tabs.Open) { Bash = fake.Open };
        Click(host.Window, "kubectl…");
        var console = Assert.Single(tabs.Opened);
        Assert.Same(console.Session.View, console.Session.Content);
        var action = Assert.Single(console.Session.Commands, command => command.Id == "Kube.OpenBash");
        var running = action.Run();
        await Until(() => tabs.Opened.Count == 2);
        var bash = tabs.Opened[1];
        Assert.Same(bash.Session.View, bash.Session.Content);
        Assert.Contains("approval", bash.Status);
        var query = fake.Query("get pods", TestContext.Current.CancellationToken);
        await Until(() => bash.Owner.OwnedWindows.Any());
        Assert.Empty(console.Owner.OwnedWindows);
        Answer(bash.Owner, false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
        Assert.Empty(host.Sent("kubectl"));
        fake.Frames.Writer.TryWrite(new("result"));
        await running.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(fake.Disposed);
        Assert.True(bash.Ended);
        Assert.False(console.Ended);
    }

    [AvaloniaFact]
    public async Task LocalBashTerminalResizesShowsOutputAndReleasesItsSessionOnExit()
    {
        var fake = new FakeBash();
        using var host = new Host { Bash = fake.Open };
        var window = LaunchBash(host);
        var terminal = Find<TerminalControl>(window).Single();
        Assert.True(HasText(window, "approval"));
        await Until(() => fake.Sizes.Count > 0);
        Assert.All(fake.Sizes, size =>
        {
            Assert.InRange(size.Columns, 2, 400);
            Assert.InRange(size.Rows, 2, 200);
        });
        fake.Frames.Writer.TryWrite(new("data", Data: "test \e[32mready\e[0m"u8.ToArray()));
        await Until(() => terminal.Snapshot?.VisibleText().Contains("test ready") == true);
        terminal.Focus();
        window.KeyTextInput("shell input");
        await Until(() => fake.Writes.Count > 0);
        Assert.Equal("shell input", string.Concat(fake.Writes));
        var sessions = Sessions(host);
        Assert.Equal(2, Active(sessions).ItemCount);
        Assert.Contains(Active(sessions).Items, item => item!.ToString()!.StartsWith("Local Bash", StringComparison.Ordinal));
        fake.Frames.Writer.TryWrite(new("result"));
        await Until(() => fake.Disposed && Active(sessions).ItemCount == 1);
        Assert.StartsWith("kubectl", Assert.Single(Active(sessions).Items)!.ToString());
        terminal.SelectAll();
        terminal.SendUserInput("ignored"u8.ToArray());
        Assert.Contains("test ready", terminal.SelectedText);
        Assert.True(terminal.IsReadOnly);
        Assert.True(HasText(window, "Session ended"));
        Assert.Empty(host.Sent("kubectl"));
        Assert.Empty(host.Sent("exec"));
        Assert.Empty(host.Saved);
    }

    [AvaloniaFact]
    public async Task BashRequiresNewApprovalForEveryQueryAndOnlySharesTheRequestedResult()
    {
        var fake = new FakeBash();
        using var host = new Host { Bash = fake.Open };
        host.Reply = message => message.Operation == "kubectl" ? new("result", "pod\tready\r\nok\0") : null;
        var window = LaunchBash(host);
        const string command = "get pods -o wide";
        var token = TestContext.Current.CancellationToken;
        var pending = Task.Run(() => fake.Query(command, token), token);
        await Until(() => window.OwnedWindows.Any());
        var prompt = Assert.Single(window.OwnedWindows);
        var note = Find<TextBox>(prompt).Single().Text;
        Assert.Contains("kubectl " + command, note);
        Assert.Contains("sample · local · demo", note);
        Assert.Empty(host.Sent("kubectl"));
        Answer(window, true);
        Assert.Equal("pod\tready\nok", await pending.WaitAsync(TimeSpan.FromSeconds(5), token));
        var sent = Assert.Single(host.Sent("kubectl"));
        Assert.Equal(command, sent.Args.Str("line"));
        Assert.Equal("demo", sent.Args.Str("namespace"));
        Assert.Equal(2, sent.Args.Count);

        var rejected = fake.Query(command, token);
        await Until(() => window.OwnedWindows.Any());
        Answer(window, false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rejected);
        Assert.Single(host.Sent("kubectl"));
        host.Reply = message => message.Operation == "kubectl" ? new("result") : null;
        var empty = fake.Query("events", token);
        await Until(() => window.OwnedWindows.Any());
        Answer(window, true);
        Assert.Empty(await empty.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(2, host.Sent("kubectl").Count());
        Assert.Empty(host.Saved);
        window.Close();
        await Until(() => fake.Disposed);
    }

    [AvaloniaFact]
    public async Task InvalidOrCancelledBashRequestsNeverReachTheBroker()
    {
        var fake = new FakeBash();
        using var host = new Host { Bash = fake.Open };
        var window = LaunchBash(host);
        var token = TestContext.Current.CancellationToken;
        foreach (var line in new[] { "", "get pods\nversion", "config view", "get pods --kubeconfig other", "delete pod demo" })
            await Assert.ThrowsAsync<InvalidDataException>(() => fake.Query(line, token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.Query("version", new CancellationToken(true)));
        Assert.Empty(window.OwnedWindows);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stale = fake.Query("version", stop.Token);
        await Until(() => window.OwnedWindows.Any());
        stop.Cancel();
        Answer(window, true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stale);
        Assert.Empty(host.Sent("kubectl"));
        window.Close();
        await Until(() => fake.Disposed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.Query("get pods", token));
        Assert.Empty(host.Sent("kubectl"));
    }

    [AvaloniaFact]
    public async Task ClosingBashCancelsAnApprovedQueryAlreadyInFlight()
    {
        var fake = new FakeBash();
        using var host = new Host { Bash = fake.Open };
        var result = new TaskCompletionSource<WorkspaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DelayReply = (request, ct) => request.Operation == "kubectl" ? result.Task.WaitAsync(ct) : null;
        var window = LaunchBash(host);
        var pending = fake.Query("version", TestContext.Current.CancellationToken);
        await Until(() => window.OwnedWindows.Any());
        Answer(window, true);
        await Until(() => host.Sent("kubectl").Any());
        window.Close();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Until(() => fake.Disposed);
        Assert.Equal(Assert.Single(host.Sent("kubectl")).Request, Assert.Single(host.Sent("cancel")).Request);
    }

    [AvaloniaFact]
    public void MissingBashGivesInstallationAdviceAndOtherFailuresHideDiagnostics()
    {
        using (var unsupported = new Host())
        {
            Click(unsupported.Window, "kubectl…");
            var console = Assert.Single(unsupported.Window.OwnedWindows);
            Assert.DoesNotContain(Find<Button>(console), button => button.Content?.ToString() == "Open local Bash…");
        }
        using (var missing = new Host { Bash = _ => throw new FileNotFoundException("internal path") })
        {
            var window = LaunchBash(missing);
            Assert.True(HasText(window, "Git Bash"));
            Assert.True(HasText(window, "/bin/bash"));
            Assert.False(HasText(window, "internal path"));
            Assert.StartsWith("kubectl", Assert.Single(Active(Sessions(missing)).Items)!.ToString());
        }
        using var failed = new Host { Bash = _ => throw new IOException("private error detail") };
        var failure = LaunchBash(failed);
        Assert.True(HasText(failure, "operation ended unexpectedly"));
        Assert.False(HasText(failure, "private error detail"));
        Assert.Empty(failed.Sent("kubectl"));
    }
}
