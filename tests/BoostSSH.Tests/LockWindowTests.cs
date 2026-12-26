using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class LockWindowTests
{
    private const string Pin = "629413";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class Gates : IDisposable
    {
        private readonly List<Window> opened = [];
        private readonly IDisposable subscription;
        public Gates()
        {
            subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
            {
                if (window.Title == "BoostSSH · Locked") opened.Add(window);
            });
        }
        internal Window Single()
        {
            Pump();
            return Assert.Single(opened);
        }
        internal void AssertNone() => Assert.Empty(opened);
        public void Dispose() => subscription.Dispose();
    }

    private static T Find<T>(Window gate, string id) where T : Control =>
        gate.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static void Submit(Window gate, string text)
    {
        Find<TextBox>(gate, "UnlockPin").Text = text;
        Find<Button>(gate, "Unlock").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    [AvaloniaFact]
    public async Task LockProtectsLauncherAndOwnedDialogUntilPinAccepted()
    {
        using var desktop = new WindowTests.Desktop();
        using var gates = new Gates();
        var visible = Assert.IsAssignableFrom<Control>(desktop.Main.Content);
        var draft = new TextBox { Text = "unsaved edit" };
        var dialog = new Window { Content = draft };
        var hidden = new TextBlock { IsVisible = false };
        var other = new Window { Content = hidden };
        dialog.Show(desktop.Main);
        other.Show(desktop.Main);
        Window[] windows = [desktop.Main, dialog, other];
        Assert.True(desktop.App.Unlock(windows).IsCompletedSuccessfully);
        gates.AssertNone();
        Assert.True(visible.IsVisible);

        desktop.Store.Set("pin", LockCode.Create(Pin));
        var pending = desktop.App.Unlock(windows);
        var gate = gates.Single();
        Assert.False(visible.IsVisible);
        Assert.False(draft.IsVisible);
        Assert.False(hidden.IsVisible);
        Assert.True(gate.IsVisible);
        Assert.True(gate.ShowInTaskbar);
        Assert.True(Find<Button>(gate, "Unlock").IsDefault);
        Assert.Contains("danger", Find<Button>(gate, "QuitLocked").Classes);
        var prompt = Find<TextBox>(gate, "UnlockPin");
        Assert.NotEqual('\0', prompt.PasswordChar);
        Assert.Equal("PIN", AutomationProperties.GetName(prompt));
        gate.Close();
        Assert.True(gate.IsVisible);
        Assert.True(desktop.App.Unlock(windows).IsCompletedSuccessfully);
        Assert.Same(gate, gates.Single());
        Submit(gate, "1111");
        Assert.False(pending.IsCompleted);
        Assert.False(visible.IsVisible);
        Assert.Empty(prompt.Text!);
        Assert.Contains(gate.GetVisualDescendants().OfType<TextBlock>(),
            x => x.Text == "Incorrect PIN." && x.Classes.Contains("danger"));

        Submit(gate, Pin);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(gate.IsVisible);
        Assert.True(visible.IsVisible);
        Assert.True(draft.IsVisible);
        Assert.Equal("unsaved edit", draft.Text);
        Assert.False(hidden.IsVisible);
        dialog.Close();
        other.Close();
    }

    [AvaloniaFact]
    public async Task ReturningToTheAppResetsTheFullMinuteOfInactivity()
    {
        using var desktop = new WindowTests.Desktop();
        using var gates = new Gates();
        desktop.Store.Set("pin", LockCode.Create(Pin));
        DateTime start = DateTime.UnixEpoch;
        Task Tick(int seconds, bool active = false) =>
            desktop.App.CheckLock(start.AddSeconds(seconds), active, [desktop.Main]);
        Assert.True(Tick(0).IsCompletedSuccessfully);
        Assert.True(Tick(59).IsCompletedSuccessfully);
        Assert.True(Tick(60, active: true).IsCompletedSuccessfully);
        Assert.True(Tick(61).IsCompletedSuccessfully);
        Assert.True(Tick(120).IsCompletedSuccessfully);
        gates.AssertNone();
        var pending = Tick(121);
        var gate = gates.Single();
        Assert.True(Tick(181).IsCompletedSuccessfully);
        Assert.Same(gate, gates.Single());
        Submit(gate, Pin);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(Tick(241).IsCompletedSuccessfully);
        Assert.Same(gate, gates.Single());
        Assert.True(Tick(242, active: true).IsCompletedSuccessfully);
    }

    [AvaloniaFact]
    public async Task LockedBrokerBlocksProfileAccessAndGateDisplaysRetryDelay()
    {
        using var profile = new ProfileFixture();
        // Synchronous UI requests must have independent pipe writers.
        using var pair = await Task.Run(() => new PipePair(), Ct);
        using var broker = new CredentialBroker(profile.Store);
        broker.Attach(new BrokerChannel(pair.A));
        using var client = new BrokerChannel(pair.B);
        client.Listen((_, _) => throw new InvalidOperationException());
        using var store = new Profiles(client);
        var app = (App)Application.Current!;
        app.InitializeProfile(store);
        using var account = app.Account;
        using var gates = new Gates();
        var code = LockCode.Create(Pin);
        profile.Store.Set("pin", code with { Tries = 4 });
        var pending = app.Unlock([]);
        var gate = gates.Single();
        Assert.Throws<InvalidOperationException>(() => client.Call<AccountView>("view"));
        Submit(gate, "0000");
        Assert.Contains(gate.GetVisualDescendants().OfType<TextBlock>(),
            x => x.Text == "Too many attempts. Wait 30 seconds.");
        // Even the correct PIN must wait for the broker's lockout to expire.
        Submit(gate, Pin);
        Assert.False(pending.IsCompleted);
        Assert.True(gate.IsVisible);
        Assert.Throws<InvalidOperationException>(() => client.Call<AccountView>("view"));
        profile.Store.Set("pin", code with { Until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1 });
        Submit(gate, Pin);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(gate.IsVisible);
        Assert.NotNull(client.Call<AccountView>("view"));
    }
}
