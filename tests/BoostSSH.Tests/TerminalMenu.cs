using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoostSSH.Tests;

internal static class TerminalMenu
{
    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    internal static ContextMenu Open(SessionWindow window)
    {
        window.Activate();
        Pump();
        window.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.None, null);
        Pump();
        return Assert.IsType<ContextMenu>(window.ContextMenu);
    }

    internal static MenuItem Item(SessionWindow window, string id)
    {
        var menu = Open(window);
        var item = menu.Items.OfType<MenuItem>().Single(i => AutomationProperties.GetAutomationId(i) == id);
        menu.Close();
        Pump();
        return item;
    }

    internal static void Invoke(SessionWindow window, string id)
    {
        var item = Item(window, id);
        Assert.True(item.IsEnabled, id);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Pump();
    }
}
