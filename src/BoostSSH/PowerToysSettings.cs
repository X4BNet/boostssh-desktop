using Avalonia.Automation;
using Avalonia.Controls;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Launcher
{
    internal Func<Window, CancellationToken, Task<PowerToysInstallResult>> InstallPowerToys { get; set; } =
        PowerToysInstallation.Install;

    private void PowerToysSettings(Window dialog, StackPanel body, CheckBox search)
    {
        var status = Label("", 13).Id("PowerToysInstallStatus");
        status.Classes.Add("muted");
        status.IsVisible = false;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var pending = new CancellationTokenSource();
        dialog.Closed += (_, _) => { pending.Cancel(); pending.Dispose(); };
        var install = new Button { Content = "Install into PowerToys…",
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center }.Id("InstallPowerToys");
        install.IsVisible = OperatingSystem.IsWindows();
        ToolTip.SetTip(install, "Set up BoostSSH connection search in PowerToys Command Palette.");
        install.Click += async (_, _) =>
        {
            if (!install.IsEnabled) return;
            install.IsEnabled = false;
            status.Classes.Set("danger", false);
            status.Text = "Opening PowerToys setup…";
            status.IsVisible = true;
            try
            {
                var result = await InstallPowerToys(dialog, pending.Token);
                if (!dialog.IsVisible) return;
                switch (result)
                {
                    case PowerToysInstallResult.Included:
                        search.IsChecked = true;
                        status.Text = "Included with this BoostSSH installation. Save settings, then reload PowerToys Command Palette.";
                        break;
                    case PowerToysInstallResult.InstallerOpened:
                        search.IsChecked = true;
                        status.Text = "Finish installation in Windows App Installer. Save settings, then reload PowerToys Command Palette.";
                        break;
                    default:
                        status.Text = "";
                        status.IsVisible = false;
                        break;
                }
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!dialog.IsVisible) return;
                status.Classes.Set("danger", true);
                status.Text = "Could not open PowerToys setup. " + error.Message;
            }
            finally { if (dialog.IsVisible) install.IsEnabled = true; }
        };
        body.Children.Add(install);
        body.Children.Add(status);
    }
}
