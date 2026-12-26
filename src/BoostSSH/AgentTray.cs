using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace BoostSSH;

internal sealed partial class App
{
    private TrayIcon? agentTray;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string? title);

    // Explorer may be absent on a custom shell. Never leave an invisible
    // desktop process behind when there is no notification area to return to.
    private static bool HasNotificationArea => OperatingSystem.IsWindows() && Environment.UserInteractive &&
        FindWindowW("Shell_TrayWnd", null) != 0;
    internal bool AgentTrayActive => agentTray is { IsVisible: true } && HasNotificationArea;

    private void RemoveAgentTray()
    {
        agentTray?.Dispose();
        agentTray = null;
    }

    internal void UpdateAgentTray(AgentSettings config)
    {
        if (quitting || lifetime == null || !config.WantsTray() || !HasNotificationArea)
        {
            RemoveAgentTray();
            return;
        }
        if (AgentTrayActive) return;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://BoostSSH/AppIcon.ico"));
            agentTray = new TrayIcon { IsVisible = false };
            agentTray.Icon = new WindowIcon(stream);
            agentTray.ToolTipText = "BoostSSH · SSH agent";
            agentTray.Menu = AgentTrayMenu();
            agentTray.Clicked += (_, _) => OpenFromTray();
            agentTray.IsVisible = true;
        }
        catch (Exception e)
        {
            RemoveAgentTray();
            Paths.Log(e);
        }
    }

    internal NativeMenu AgentTrayMenu()
    {
        var menu = new NativeMenu();
        var open = new NativeMenuItem { Header = "Open BoostSSH" };
        var protect = new NativeMenuItem { Header = "Lock BoostSSH" };
        var exit = new NativeMenuItem { Header = Strings.Get("Exit BoostSSH") };
        open.Click += (_, _) => OpenFromTray();
        protect.Click += async (_, _) =>
        {
            if (quitting) return;
            try { await Unlock(); }
            catch (Exception e) { Paths.Log(e); }
        };
        exit.Click += (_, _) => OpenFromTray(exit: true);
        void Refresh()
        {
            try { protect.IsVisible = !quitting && unlocking == null && Store.Get<LockCode>("pin") != null; }
            catch (Exception e) { protect.IsVisible = false; Paths.Log(e); }
        }
        menu.Items.Add(open);
        menu.Items.Add(protect);
        menu.Items.Add(exit);
        menu.NeedsUpdate += (_, _) => Refresh();
        Refresh();
        return menu;
    }

    internal void OpenFromTray(bool exit = false)
    {
        if (quitting) return;
        if (unlocking != null)
        {
            // The lock dialog already offers both unlock and exit. Never
            // create an uncovered launcher while existing windows are locked.
            lifetime.Windows.LastOrDefault(w => w.IsVisible)?.Activate();
            return;
        }
        ShowLauncher();
        Window top = launcher!;
        while (top.OwnedWindows.LastOrDefault(w => w.IsVisible) is { } child) top = child;
        if (top != launcher) top.Activate();
        else if (exit) launcher!.ExitFromTray();
    }
}

internal sealed partial class Launcher
{
    // Reuse the launcher's disconnect preference and confirmation dialog.
    internal void ExitFromTray() => ExitAll();
}
