using Avalonia.Controls;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed class AgentSettingsHost(Window owner, Account account)
{
    internal StackPanel Body { get; } = new() { Spacing = 12 };
    private AgentSettingsPage? page;
    private bool loading;
    internal async Task Load()
    {
        if (loading || page != null) return;
        Body.Children.Clear();
        if (account.Broker == null || !OperatingSystem.IsWindows())
        {
            Body.Children.Add(Section(Strings.Get("SSH agent")));
            Body.Children.Add(Label(account.Broker == null
                ? "SSH agent settings are available when BoostSSH is connected to its credential broker."
                : "Use a system SSH agent for individual connections through the connection editor’s forwarding options."));
            return;
        }
        loading = true;
        Body.Children.Add(Label(Strings.Get("Loading…")));
        try
        {
            page = await AgentWindows.CreateSettingsPage(owner, account);
            Body.Children.Clear();
            Body.Children.Add(page.Body);
        }
        catch (Exception error)
        {
            Body.Children.Clear();
            Body.Children.Add(Label(error.Message));
            Body.Children.Add(Action(Strings.Get("Try again"), "RetryAgentSettings", async () => await Load()));
        }
        finally { loading = false; }
    }
    internal Task Save() => page?.Save() ?? Task.CompletedTask;
}
