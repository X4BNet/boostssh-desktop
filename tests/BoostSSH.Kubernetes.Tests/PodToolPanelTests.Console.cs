using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class PodToolPanelTests
{
    private sealed class FakeTabs : IDisposable
    {
        internal List<Tab> Opened { get; } = [];

        internal IKubeTerminalHost Open(KubeTerminal session)
        {
            var tab = new Tab(session);
            Opened.Add(tab);
            return tab;
        }

        public void Dispose()
        {
            foreach (var tab in Opened) tab.Close();
        }

        internal sealed class Tab : IKubeTerminalHost
        {
            internal KubeTerminal Session { get; }
            internal string Status { get; private set; } = "";
            internal bool Ended { get; private set; }
            public Window Owner { get; }
            internal Tab(KubeTerminal session)
            {
                Session = session;
                Owner = new Window { Width = 900, Height = 500, Content = session.Content };
                Owner.Closed += (_, _) => session.Closed();
                Owner.Show();
            }
            public void Activate() => Owner.Activate();
            public void Report(string status) => Status = status;
            public void End() => Ended = true;
            public void Close()
            {
                if (Owner.IsVisible) Owner.Close();
            }
        }
    }

    [AvaloniaFact]
    public async Task HostedConsoleAcceptsOneReviewedCommandAndConfirmsInteractiveSnippetsInTheTabOwner()
    {
        using var tabs = new FakeTabs();
        using var host = new Host(terminalHost: tabs.Open);
        host.Reply = message => message.Operation == "kubectl" ? new("result", "ready") : null;
        Click(host.Window, "kubectl…");
        var tab = Assert.Single(tabs.Opened);
        var terminal = tab.Session.View;
        Assert.Empty(host.Window.OwnedWindows);
        var run = Assert.IsType<Action<string>>(tab.Session.RunSnippet);
        tab.Session.SetTheme(3);
        Assert.Equal(TerminalCatalog.Scheme(3).Background, terminal.Snapshot!.Background);
        run("get pods\r\nversion");
        Assert.Contains("single kubectl command", tab.Status);
        run("config view");
        Assert.Contains("Unsupported", terminal.Snapshot.VisibleText());
        terminal.SendUserInput("get"u8.ToArray());
        run("version");
        Assert.Contains("Finish the current command", tab.Status);
        Assert.Empty(host.Sent("kubectl"));
        terminal.SendUserInput("\u0003"u8.ToArray());
        run("exec -it server -- sh");
        await Until(() => tab.Owner.OwnedWindows.Any());
        Assert.Empty(host.Sent("exec"));
        Answer(tab.Owner, true);
        await Until(() => host.Sent("exec").Any());
        var exec = Assert.Single(host.Sent("exec"));
        Assert.Equal(2, tabs.Opened.Count);
        run("get pods");
        Assert.Equal("get pods", Assert.Single(host.Sent("kubectl")).Args.Str("line"));
        Assert.Contains("ready", terminal.Snapshot.VisibleText());
        host.Send(exec.Request, new("result"));
        await Until(() => tabs.Opened[1].Ended);
        tab.Close();
        run("version");
        Assert.Single(host.Sent("kubectl"));
    }

    [Fact]
    public void KubectlPromptSupportsWordEditingAndRestoresTheUnsubmittedLineAfterHistory()
    {
        var prompt = new KubectlPrompt();
        for (int i = 0; i < 65; i++) prompt.Remember("get pod p" + i);
        Assert.True(prompt.Edit("get "));
        Assert.Contains("get services", prompt.Complete());
        prompt.Edit("po");
        Assert.Null(prompt.Complete());
        Assert.Equal("get pods ", prompt.Text);
        prompt.Edit("\u0010"); // Ctrl+P
        Assert.Equal("get pod p64", prompt.Text);
        for (int i = 0; i < 65; i++) prompt.Edit("\e[A");
        Assert.Equal("get pod p1", prompt.Text);
        prompt.Edit("\u000e"); // Ctrl+N
        Assert.Equal("get pod p2", prompt.Text);
        for (int i = 0; i < 65; i++) prompt.Edit("\e[B");
        Assert.Equal("get pods ", prompt.Text);
        prompt.Edit("-o yaml");
        prompt.Edit("\e[1;5D"); // Ctrl+Left
        prompt.Edit("\u000b"); // Ctrl+K
        prompt.Edit("wide");
        Assert.Equal("get pods -o wide", prompt.Text);
        prompt.Edit("\eOH");
        prompt.Edit("\e[1;5C"); // Ctrl+Right
        prompt.Edit("\u0015"); // Ctrl+U
        Assert.Equal("pods -o wide", prompt.Text);
        prompt.Edit("\eOF");
        prompt.Edit("\u0017"); // Ctrl+W
        prompt.Edit("\u0017");
        Assert.Equal("pods ", prompt.Text);
        prompt.Edit("\u0002"); // Ctrl+B
        prompt.Edit("\u0004"); // Ctrl+D
        prompt.Edit("\u0001"); // Ctrl+A
        prompt.Edit("\b");
        prompt.Edit("\u0006"); // Ctrl+F
        prompt.Edit("\e[3~");
        prompt.Edit("\u0005"); // Ctrl+E
        prompt.Edit("\u007f");
        Assert.Equal("pd", prompt.Text);
        prompt.Reset();
        Assert.Empty(prompt.Text);
    }

    [Fact]
    public void KubectlPromptRefusesControlSequencesAndOversizedPastesWithoutTruncatingTheDraft()
    {
        var prompt = new KubectlPrompt();
        Assert.True(prompt.Edit("get "));
        foreach (string invalid in new[] { "", "\0", "\e", "\t", "\r", "pods\nversion", "\e[A", "\e[201~\r", "π", new string('x', 2049) })
        {
            Assert.False(KubectlPrompt.CanInsert(invalid));
            Assert.False(prompt.Edit("\e[200~" + invalid + "\e[201~"));
        }
        Assert.False(prompt.Edit(new string('x', 2045)));
        Assert.Equal("get ", prompt.Text);
        Assert.True(prompt.Edit(new string('x', 2044)));
        Assert.Equal(2048, prompt.Text.Length);
        Assert.False(prompt.Edit("x"));
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(36, 9)]
    public void KubectlPromptKeepsLongDraftsEditableOnOneRow(int columns, int prefix)
    {
        var prompt = new KubectlPrompt();
        using var engine = new TerminalEngine(columns, 5);
        TerminalSnapshot Render()
        {
            engine.Feed(Encoding.UTF8.GetBytes(prompt.Render(columns)));
            return engine.Snapshot();
        }
        prompt.Edit("get pods " + new string('p', 90) + "last");
        var end = Render();
        Assert.Equal(columns - 1, end.CursorX);
        Assert.Contains("last", end.VisibleText());
        prompt.Edit("\e[1~");
        var start = Render();
        Assert.Equal(prefix, start.CursorX);
        Assert.Contains("get p", start.VisibleText());
        prompt.Edit("\e[4~");
        for (int i = 0; i < 45; i++)
        {
            prompt.Edit("\e[D");
            var line = Render();
            Assert.Equal(0, line.CursorY);
            Assert.InRange(line.CursorX, prefix, columns - 1);
        }
        Assert.Equal("get pods " + new string('p', 90) + "last", prompt.Text);
    }

    [AvaloniaFact]
    public void ConsoleUsesTerminalEditingAndBracketedPasteNeverSubmits()
    {
        using var host = new Host();
        host.Reply = message => message.Operation == "kubectl" ? new("result", "ready") : null;
        Click(host.Window, "kubectl…");
        var console = Assert.Single(host.Window.OwnedWindows);
        var terminal = Find<TerminalControl>(console).Single();
        terminal.Focus();
        void KeyPress(Key key, RawInputModifiers modifiers = RawInputModifiers.None) =>
            console.KeyPress(key, modifiers, PhysicalKey.None, null);
        void Paste(string text) =>
            terminal.SendUserInput(Encoding.UTF8.GetBytes(TerminalInput.Paste(text, terminal.Snapshot!.BracketedPaste)));
        Assert.True(terminal.Snapshot!.BracketedPaste);
        Paste("get pds");
        Paste("\r");
        Paste("version\r\nget pods");
        Assert.True(HasText(console, "Paste one"));
        Assert.Empty(host.Sent("kubectl"));
        KeyPress(Key.Left);
        KeyPress(Key.Left);
        console.Width = 640;
        Pump();
        console.KeyTextInput("o");
        KeyPress(Key.Right);
        KeyPress(Key.Enter);
        Assert.Equal("get pods", Assert.Single(host.Sent("kubectl")).Args.Str("line"));
        Assert.Contains("ready", terminal.Snapshot.VisibleText());
        KeyPress(Key.Up);
        KeyPress(Key.C, RawInputModifiers.Control);
        Assert.Contains("get pods^C", terminal.Snapshot.VisibleText());
        KeyPress(Key.L, RawInputModifiers.Control);
        Assert.DoesNotContain("ready", terminal.Snapshot.VisibleText());
        KeyPress(Key.D, RawInputModifiers.Control);
        Pump();
        Assert.Empty(host.Window.OwnedWindows);
        Assert.Single(host.Sent("kubectl"));
    }

    [AvaloniaFact]
    public async Task ConsoleInterruptCancelsOnlyTheQueryAndSessionStopReleasesTheConsole()
    {
        using var host = new Host();
        var pending = new TaskCompletionSource<WorkspaceFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DelayReply = (message, token) => message.Operation == "kubectl" ? pending.Task.WaitAsync(token) : null;
        Click(host.Window, "kubectl…");
        var console = Assert.Single(host.Window.OwnedWindows);
        var terminal = Find<TerminalControl>(console).Single();
        void Submit()
        {
            terminal.SendUserInput("version"u8.ToArray());
            terminal.SendUserInput("\r"u8.ToArray());
        }
        Submit();
        Submit();
        var first = Assert.Single(host.Sent("kubectl"));
        terminal.SendUserInput("\u0003"u8.ToArray());
        await Until(() => terminal.Snapshot!.VisibleText().Contains("^C"));
        Assert.Equal(first.Request, Assert.Single(host.Sent("cancel")).Request);
        Submit();
        Assert.Equal(2, host.Sent("kubectl").Count());
        var sessions = Sessions(host);
        Assert.StartsWith("kubectl", Assert.Single(Active(sessions).Items)!.ToString());
        Click(sessions, "Stop…");
        Answer(sessions, true);
        await Until(() => Active(sessions).ItemCount == 0 && host.Sent("cancel").Count() == 2);
        Assert.False(console.IsVisible);
        Assert.Equal(host.Sent("kubectl").Last().Request, host.Sent("cancel").Last().Request);
    }
}
