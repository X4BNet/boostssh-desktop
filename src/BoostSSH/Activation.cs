using BoostSSH.Launching;
using BoostSSH.Sync;

namespace BoostSSH;

internal sealed partial class App
{
    private readonly SemaphoreSlim activationGate = new(1, 1);

    internal async Task Activate(Packet message)
    {
        await activationGate.WaitAsync();
        try
        {
            if (quitting) return;
            if (unlocking != null) { OpenFromTray(); await unlocking.Task; }
            if (quitting) return;
            if (message.Data == null) { ShowLauncher(); return; }
            var request = LaunchRequest.Decode(message.Data);
            if (request.ProfileId != null && request.ProfileId != Paths.ProfileId)
                throw new InvalidOperationException("This result belongs to another BoostSSH profile.");
            if (request.VaultId != null && request.VaultId != Account.State.VaultId)
                throw new InvalidOperationException("The address book changed. Search for this connection again.");
            if (request.Agent)
            {
                if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("The notification-area agent requires Windows.");
                var config = Control?.Call<AgentSettings>("agent.get") ?? AgentSettings.Default;
                UpdateAgentTray(config with { KeepInTray = true });
                if (!AgentTrayActive)
                {
                    ShowLauncher();
                    if (Control != null) await AgentWindows.Settings(launcher!, Account);
                }
                return;
            }
            ShowLauncher();
            await launcher!.Launch(request);
        }
        catch (Exception error)
        {
            if (!quitting) { ShowLauncher(); await Ui.Warn(launcher!, error.Message); }
        }
        finally
        {
            if (message.Request != Guid.Empty && !quitting) Send(new(Op.Activated, Request: message.Request));
            activationGate.Release();
        }
    }
}

internal sealed partial class Launcher
{
    internal Task Launch(LaunchRequest request)
    {
        SyncedConnection target;
        bool quick = request.ConnectionId == null;
        if (!quick)
            target = Account.State.Connections.SingleOrDefault(c => c.Id == request.ConnectionId)
                ?? throw new InvalidOperationException("This saved connection was removed. Search for it again.");
        else if (request.Destination != null)
        {
            var endpoint = request.Protocol == "local" ? new Endpoint("", request.Destination, 22) :
                Endpoint.Parse(request.Destination, request.Protocol == "telnet" ? 23 : 22);
            target = new(Guid.NewGuid().ToString(), request.Name ?? "", endpoint.Host,
                request.Port ?? endpoint.Port, request.Username ?? endpoint.User, request.Protocol);
        }
        else return Task.CompletedTask;
        return Connect(target, quick, request);
    }
}
