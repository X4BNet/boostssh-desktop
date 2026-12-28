using Avalonia.Controls;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class SessionWindow
{
    private async Task EditTerminalSettings(Session session)
    {
        var dialog = Panel("Terminal settings", out var body, 780, resizable: true).Id("SessionSettingsDialog");
        var source = app.Account.State;
        string? connection = session.Address?.ProfileId?.ToString();
        string? before = connection == null ? null : source.GetPreference(ConnectionTerminalProfile.Key(connection));
        bool specific = !ConnectionTerminalProfile.Read(source, connection).UseGlobal;
        body.Children.Add(Label(specific ? "Changes are saved in this connection." : "Changes update global terminal settings.", 13));
        using var settings = new TerminalSettingsPage(app.TerminalFor(session), dialog);
        body.Children.Add(settings.Body);
        var save = Action(Strings.Get("Save"), "SaveTerminalSettings", () =>
        {
            try
            {
                app.Account.Edit(state =>
                {
                    new EditGuard(source, state).Vault();
                    if (connection != null && (state.GetPreference(ConnectionTerminalProfile.Key(connection)) != before
                        || !state.Connections.Any(c => c.Id == connection)))
                        throw new InvalidOperationException("This connection's terminal settings changed. Reopen settings to review them.");
                    settings.Draft.ApplyChanges(state, settings.Original, connection);
                });
                dialog.Close();
            }
            catch (Exception error) { _ = Warn(dialog, error.Message); }
        }, true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        body.Children.Add(Actions(save, cancel));
        await dialog.ShowDialog(this);
    }
}
