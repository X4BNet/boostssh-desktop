using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Threading;
using BoostSSH.TerminalView;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private async Task OpenBash(string ns)
    {
        var tool = new PodTool(this, $"Local Bash · {profile.Name} / {ns}");
        var terminal = new TerminalControl { FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetName(terminal, "Local Bash terminal");
        int columns = 80, rows = 24;
        void Remember(int width, int height) => (columns, rows) = (width, height);
        terminal.ResizeRequested += Remember;
        tool.DisplayTerminal(terminal, false);
        terminal.ResizeRequested -= Remember;
        using var active = TrackSession(tool, "Local Bash", $"{profile.Name}/{ns}", tool.Close);
        try
        {
            await using var shell = client.OpenBash(Approve);
            await PumpTerminal(tool, terminal, shell, columns, rows,
                "Local Bash · Each kubectl query requires your approval");
        }
        catch (FileNotFoundException)
        {
            tool.Report("Install Git for Windows (Git Bash) or /bin/bash on Linux to open a local shell.");
        }
        catch (Exception error) { tool.Failure(error); }
        finally { tool.EndTerminal(); }

        async Task<string> Approve(string command, CancellationToken token)
        {
            _ = KubectlConsoleCommands.Parse(command, ns);
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, tool.Stop);
                stop.Token.ThrowIfCancellationRequested();
                bool approved = await Alert(tool.OwnerWindow, "Share the result with local Bash?",
                    $"{profile.Name} · {profile.Context} · {ns}\n\nkubectl {command}\n\n" +
                    "Tools running in this shell can read and save the output. Approve only queries you requested.", true);
                if (!approved) throw new OperationCanceledException();
                stop.Token.ThrowIfCancellationRequested();
                var result = await client.Call("kubectl", new() { ["namespace"] = ns, ["line"] = command }, stop.Token);
                return KubectlConsoleCommands.PlainOutput(result?.ToString() ?? "").ReplaceLineEndings("\n");
            });
        }
    }
}
