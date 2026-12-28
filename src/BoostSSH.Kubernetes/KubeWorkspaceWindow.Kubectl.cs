using Avalonia.Automation;
using Avalonia.Media;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using System.Text;
using System.Text.Json.Nodes;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private Task KubectlConsole()
    {
        string ns = Namespace.Length == 0 ? profile.Namespace : Namespace;
        var tool = new PodTool(this, $"kubectl · {profile.Name} / {ns}");
        var terminal = new TerminalControl { FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetName(terminal, "kubectl console");
        var engine = new TerminalEngine();
        var prompt = new KubectlPrompt();
        bool ready = false;
        string hint = $"{profile.Context} · {ns} · Tab to complete · Ctrl+C to cancel";
        CancellationTokenSource? active = null;
        void Refresh(int offset) => terminal.Snapshot = engine.Snapshot(offset);
        void Display(string text)
        {
            engine.Feed(Encoding.UTF8.GetBytes(text));
            Refresh(0);
        }
        void Prompt()
        {
            if (tool.SessionStatus != hint) tool.Report(hint);
            Display(prompt.Render(terminal.Snapshot?.Columns ?? 80));
        }
        void Resize(int columns, int rows)
        {
            // Clear the draft before terminal reflow so shrinking or detaching
            // a tab cannot leave a wrapped copy in the scrollback.
            bool redraw = ready && active == null;
            if (redraw) engine.Feed("\r\e[2K"u8);
            engine.Resize(columns, rows);
            if (redraw) engine.Feed(Encoding.UTF8.GetBytes(prompt.Render(columns)));
            Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
        }
        void ChangeTheme(int scheme)
        {
            engine.SetTheme(scheme);
            Refresh(terminal.Snapshot?.ScrollOffset ?? 0);
        }
        async Task Execute(string command)
        {
            using var running = active = CancellationTokenSource.CreateLinkedTokenSource(tool.Stop);
            try
            {
                if (command == "exit") { tool.Close(); return; }
                if (command == "clear") { Display("\e[2J\e[H"); return; }
                if (command == "help") { Display(KubectlConsoleCommands.Help.ReplaceLineEndings("\r\n") + "\r\n"); return; }
                var words = KubectlConsoleCommands.Words(command);
                if (words[0] is "exec" or "attach")
                {
                    var action = KubectlConsoleCommands.Interactive(words);
                    var pod = await client.Call("get", new JsonObject
                    {
                        ["version"] = "v1", ["resource"] = "pods", ["namespace"] = ns, ["name"] = action.Pod
                    }, running.Token);
                    var container = pod == null ? null : PodContainer.From(pod)
                        .FirstOrDefault(c => action.Container == "" || c.Name == action.Container);
                    if (container == null) throw new InvalidDataException("Select a current pod and container.");
                    running.Token.ThrowIfCancellationRequested();
                    if (!await Alert(tool.OwnerWindow, action.Attach ? "Attach to the running process?" : "Start container terminal?",
                        $"{profile.Name} · {ns}\n{container}\n{action.Program}\n{action.Arguments}", true)) return;
                    running.Token.ThrowIfCancellationRequested();
                    // The new session owns its own lifetime and input stream.
                    _ = Safe(() => OpenTerminal(container, action.Attach, action.Program, action.Arguments));
                    return;
                }
                _ = KubectlConsoleCommands.Parse(command, ns);
                prompt.Remember(command);
                var result = await client.Call("kubectl", new JsonObject { ["namespace"] = ns, ["line"] = command }, running.Token);
                running.Token.ThrowIfCancellationRequested();
                Display(KubectlConsoleCommands.PlainOutput(result?.ToString() ?? "") + "\r\n");
            }
            catch (Exception error)
            {
                if (!tool.Stop.IsCancellationRequested)
                    Display(error switch
                    {
                        OperationCanceledException => "^C\r\n",
                        InvalidDataException safe => KubectlConsoleCommands.PlainOutput(safe.Message) + "\r\n",
                        _ => "The command did not complete. Check the connection and try again.\r\n"
                    });
            }
            finally
            {
                active = null;
                if (!tool.Stop.IsCancellationRequested) Prompt();
            }
        }
        void Submit(string command)
        {
            Display(KubectlPrompt.Prefix + command + "\r\n");
            prompt.Reset();
            command = command.Trim();
            if (command.Length == 0) Prompt();
            else _ = Execute(command);
        }

        void RunSnippet(string command)
        {
            if (tool.Stop.IsCancellationRequested) return;
            if (active != null || prompt.Text.Length != 0)
            {
                tool.Report("Finish the current command before running a snippet.");
                return;
            }
            if (!KubectlPrompt.CanInsert(command))
            {
                tool.Report("Choose a single kubectl command of up to 2,048 characters.");
                return;
            }
            Submit(command);
        }

        void Input(byte[] bytes)
        {
            if (tool.Stop.IsCancellationRequested) return;
            string input = Encoding.UTF8.GetString(bytes);
            if (input == "\u0003")
            {
                if (active != null) active.Cancel();
                else
                {
                    Display(KubectlPrompt.Prefix + prompt.Text + "^C\r\n");
                    prompt.Reset();
                    Prompt();
                }
                return;
            }
            if (active != null) return;
            switch (input)
            {
                case "\r": case "\n":
                    Submit(prompt.Text);
                    return;
                case "\u0004" when prompt.Text.Length == 0:
                    tool.Close();
                    return;
                case "\u000c":
                    Display("\e[2J\e[H");
                    break;
                case "\t":
                    if (prompt.Complete() is string suggestions)
                        Display("\r\n" + suggestions + "\r\n");
                    break;
                default:
                    if (!prompt.Edit(input))
                    {
                        if (input.StartsWith("\e[200~", StringComparison.Ordinal))
                            tool.Report("Paste one printable kubectl command of up to 2,048 characters.");
                        return;
                    }
                    break;
            }
            Prompt();
        }

        terminal.Input += Input;
        terminal.ScrollRequested += Refresh;
        terminal.ResizeRequested += Resize;
        tool.RunSnippet = RunSnippet;
        tool.ThemeChanged += ChangeTheme;
        var session = TrackSession(tool, "kubectl", $"{profile.Name}/{ns}", tool.Close);
        tool.Closed += (_, _) =>
        {
            session.Dispose();
            terminal.Input -= Input;
            terminal.ScrollRequested -= Refresh;
            terminal.ResizeRequested -= Resize;
            tool.RunSnippet = null;
            tool.ThemeChanged -= ChangeTheme;
            engine.Dispose();
        };
        const string bash = "Open local Bash…";
        if (client.SupportsBash && tool.Hosted) tool.AddCommand(bash, "Kube.OpenBash", () => OpenBash(ns));
        if (client.SupportsBash && !tool.Hosted)
            tool.DisplayTerminal(terminal, false, PodTool.Row(tool.Button(bash, () => OpenBash(ns))));
        else tool.DisplayTerminal(terminal, false);
        ready = true;
        // Separate paste from Enter even when the clipboard contains just a newline.
        Display("\e[?2004hLocal kubectl console · selected cluster only\r\n" +
            "Try get pods, describe pod NAME, logs NAME, or help. Local shell commands are disabled.\r\n");
        Prompt();
        terminal.Focus();
        return Task.CompletedTask;
    }
}

// kubectl's command grammar is ASCII. A character is always one terminal cell.
internal sealed class KubectlPrompt
{
    internal const string Prefix = "\r\e[2K\e[1;33mkubectl\e[0m> ";
    private const int MaxLength = 2048;
    private readonly List<string> history = [];
    private int index, cursor;
    private string draft = "";
    internal string Text { get; private set; } = "";

    internal void Reset()
    {
        draft = Text = "";
        cursor = 0;
        index = history.Count;
    }

    internal void Remember(string command)
    {
        if (history.Count == 64) history.RemoveAt(0);
        history.Add(command);
        index = history.Count;
    }

    internal string Render(int columns)
    {
        // Keep the command on one physical line while editing. On submission
        // echo it in full for the terminal's normal wrapping and scrollback.
        bool narrow = columns < 16;
        int prefix = narrow ? 1 : 9;
        int width = Math.Max(1, columns - prefix - 1);
        int start = Math.Clamp(cursor - width * 3 / 4, 0, Math.Max(0, Text.Length - width));
        string visible = Text.Substring(start, Math.Min(width, Text.Length - start));
        return (narrow ? "\r\e[2K>" : Prefix) + visible + $"\e[{prefix + cursor - start + 1}G";
    }

    internal string? Complete()
    {
        string[] matches = KubectlConsoleCommands.Suggestions.Where(s => s.StartsWith(Text, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1) return string.Join("  ", matches);
        Text = matches[0] + " ";
        cursor = Text.Length;
        return null;
    }

    internal static bool CanInsert(string input) =>
        input.Length is > 0 and <= MaxLength && input.All(c => c is >= ' ' and <= '~');

    private int PreviousWord()
    {
        int p = cursor;
        while (p > 0 && Text[p - 1] == ' ') p--;
        while (p > 0 && Text[p - 1] != ' ') p--;
        return p;
    }

    internal bool Edit(string input)
    {
        switch (input)
        {
            case "\e[D": case "\u0002": cursor = Math.Max(0, cursor - 1); break;
            case "\e[C": case "\u0006": cursor = Math.Min(Text.Length, cursor + 1); break;
            case "\e[1;5D": cursor = PreviousWord(); break;
            case "\e[1;5C":
                while (cursor < Text.Length && Text[cursor] != ' ') cursor++;
                while (cursor < Text.Length && Text[cursor] == ' ') cursor++;
                break;
            case "\e[1~": case "\eOH": case "\u0001": cursor = 0; break;
            case "\e[4~": case "\eOF": case "\u0005": cursor = Text.Length; break;
            case "\b": case "\u007f":
                if (cursor > 0) Text = Text.Remove(--cursor, 1);
                break;
            case "\e[3~": case "\u0004":
                if (cursor < Text.Length) Text = Text.Remove(cursor, 1);
                break;
            case "\u000b": Text = Text[..cursor]; break;
            case "\u0015": Text = Text[cursor..]; cursor = 0; break;
            case "\u0017":
                int start = PreviousWord();
                Text = Text.Remove(start, cursor - start);
                cursor = start;
                break;
            case "\e[A": case "\e[B": case "\u0010": case "\u000e":
                if (index == history.Count) draft = Text;
                index = Math.Clamp(index + (input is "\e[A" or "\u0010" ? -1 : 1), 0, history.Count);
                Text = index == history.Count ? draft : history[index];
                cursor = Text.Length;
                break;
            default:
                if (input.StartsWith("\e[200~", StringComparison.Ordinal) && input.EndsWith("\e[201~", StringComparison.Ordinal))
                    input = input[6..^6];
                // Pasted lines are never interpreted as keystrokes or executed.
                if (!CanInsert(input) || Text.Length + input.Length > MaxLength) return false;
                Text = Text.Insert(cursor, input);
                cursor += input.Length;
                break;
        }
        return true;
    }
}
