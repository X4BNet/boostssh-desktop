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
        var history = new List<string>();
        int index = 0;
        var line = new StringBuilder();
        CancellationTokenSource? active = null;
        void Refresh(int offset) => terminal.Snapshot = engine.Snapshot(offset);
        void Display(string text)
        {
            engine.Feed(Encoding.UTF8.GetBytes(text));
            Refresh(0);
        }
        void Prompt() => Display("\r\e[2K\e[1;33mkubectl\e[0m> " + line);
        void Resize(int columns, int rows)
        {
            engine.Resize(columns, rows);
            Refresh(0);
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
                    if (!await Alert(tool, action.Attach ? "Attach to the running process?" : "Start container terminal?",
                        $"{profile.Name} · {ns}\n{container}\n{action.Program}\n{action.Arguments}", true)) return;
                    running.Token.ThrowIfCancellationRequested();
                    await OpenTerminal(container, action.Attach, action.Program, action.Arguments);
                    return;
                }
                _ = KubectlConsoleCommands.Parse(command, ns);
                if (history.Count == 64) history.RemoveAt(0);
                history.Add(command);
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
                index = history.Count;
                if (!tool.Stop.IsCancellationRequested) Prompt();
            }
        }
        void Input(byte[] bytes)
        {
            if (tool.Stop.IsCancellationRequested) return;
            string input = Encoding.UTF8.GetString(bytes);
            if (input == "\u0003")
            {
                if (active != null) active.Cancel();
                else { line.Clear(); Display("^C\r\n"); Prompt(); }
                return;
            }
            if (active != null) return;
            switch (input)
            {
                case "\r": case "\n":
                    string command = line.ToString().Trim();
                    line.Clear();
                    Display("\r\n");
                    if (command.Length == 0) Prompt();
                    else _ = Execute(command);
                    break;
                case "\u0004" when line.Length == 0: tool.Close(); break;
                case "\b": case "\u007f":
                    if (line.Length > 0) { line.Length--; Display("\b \b"); }
                    break;
                case "\u0015": line.Clear(); Prompt(); break;
                case "\e[A": case "\e[B":
                    index = Math.Clamp(index + (input == "\e[A" ? -1 : 1), 0, history.Count);
                    line.Clear();
                    if (index < history.Count) line.Append(history[index]);
                    Prompt();
                    break;
                case "\t":
                    string prefix = line.ToString();
                    string[] matches = KubectlConsoleCommands.Suggestions.Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                    if (matches.Length == 1) line.Clear().Append(matches[0]).Append(' ');
                    else Display("\r\n" + string.Join("  ", matches) + "\r\n");
                    Prompt();
                    break;
                default:
                    // Pasting multiline text can never trigger execution.
                    if (line.Length + input.Length <= 2048 && input.All(c => c is >= ' ' and <= '~'))
                    {
                        line.Append(input);
                        Display(input);
                    }
                    break;
            }
        }

        terminal.Input += Input;
        terminal.ScrollRequested += Refresh;
        terminal.ResizeRequested += Resize;
        tool.Closed += (_, _) =>
        {
            terminal.Input -= Input;
            terminal.ScrollRequested -= Refresh;
            terminal.ResizeRequested -= Resize;
            engine.Dispose();
        };
        if (client.SupportsBash) tool.Display(terminal, PodTool.Row(tool.Button("Open local Bash…", () => OpenBash(ns))));
        else tool.Display(terminal);
        tool.Report($"{profile.Context} · {ns} · Tab to complete · Ctrl+C to cancel");
        Display("Local kubectl console · selected cluster only\r\n" +
            "Try get pods, describe pod NAME, logs NAME, or help. Local shell commands are disabled.\r\n");
        Prompt();
        terminal.Focus();
        return Task.CompletedTask;
    }
}
