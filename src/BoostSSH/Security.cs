using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed record LockCode(byte[] Salt, byte[] Hash, int Tries = 0, long Until = 0)
{
    private static byte[] Derive(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, 600000, HashAlgorithmName.SHA256, 32);
    public static LockCode Create(string pin)
    {
        if (pin.Length is < 4 or > 64 || pin.Any(c => !char.IsAsciiDigit(c)))
            throw new ArgumentException("Use 4 to 64 digits.");
        var salt = RandomNumberGenerator.GetBytes(16);
        return new(salt, Derive(pin, salt));
    }

    public bool Verify(string pin, long now, out LockCode updated)
    {
        if (now < Until) { updated = this; return false; }
        var hash = Derive(pin, Salt);
        bool success = CryptographicOperations.FixedTimeEquals(Hash, hash);
        CryptographicOperations.ZeroMemory(hash);
        updated = success ? this with { Tries = 0, Until = 0 } :
            Tries >= 4 ? this with { Tries = 0, Until = now + 30 } : this with { Tries = Tries + 1, Until = 0 };
        return success;
    }
}

internal sealed partial class App
{
    private TaskCompletionSource? unlocking;
    private DateTime? inactive;
    private CancellationTokenSource? drivePrompts;
    internal CancellationToken DrivePromptToken => (drivePrompts ??= new()).Token;

    // A locked window is still visible to Avalonia. A dialog opened by a
    // completed Drive request would otherwise appear above the PIN prompt.
    internal async Task<bool> CanPrompt(Window owner)
    {
        if (unlocking != null) await unlocking.Task;
        return !quitting && owner.IsVisible;
    }

    private void WatchLock()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += async (_, _) =>
        {
            if (quitting) { timer.Stop(); return; }
            await CheckLock(DateTime.UtcNow, lifetime.Windows.Any(x => x.IsActive), lifetime.Windows);
        };
        timer.Start();
    }

    internal Task CheckLock(DateTime now, bool active, IReadOnlyList<Window> windows)
    {
        if (unlocking != null || active)
        {
            inactive = null;
            return Task.CompletedTask;
        }
        inactive ??= now;
        if (now - inactive.Value < TimeSpan.FromMinutes(1)) return Task.CompletedTask;
        inactive = null;
        return Unlock(windows);
    }

    internal bool ValidatePin(string pin)
    {
        if (Store.Broker != null) return Store.Broker.Call<bool>("unlock", pin);
        var code = Store.Get<LockCode>("pin");
        if (code == null) return true;
        bool accepted = code.Verify(pin, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out var next);
        Store.Set("pin", next);
        return accepted;
    }

    internal async Task Unlock(IReadOnlyList<Window>? windows = null)
    {
        if (Store.Get<LockCode>("pin") == null || unlocking != null) return;
        Assistant.Suspend();
        Store.Broker?.Call<bool>("lock");
        var wait = unlocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Lock revokes the broker's Drive operation. Discard its pending
        // vault choices too, including any still queued behind another sync.
        using (var pending = drivePrompts)
        {
            drivePrompts = null;
            pending?.Cancel();
        }
        // Hide the root content of each window, including owned dialogs, while preserving view state.
        var surfaces = (windows ?? lifetime.Windows).Select(x => x.Content).OfType<Control>().Where(c => c.IsVisible).ToArray();
        foreach (var c in surfaces) c.IsVisible = false;
        var gate = Panel("BoostSSH · Locked", out var body, 360);
        gate.ShowInTaskbar = true;
        gate.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var heading = Section(Strings.Get("Unlock BoostSSH"));
        var prompt = Field("PIN", "UnlockPin", secret: true);
        AutomationProperties.SetName(prompt, "PIN");
        var info = Label("Enter your PIN to continue.");
        AutomationProperties.SetLiveSetting(info, AutomationLiveSetting.Polite);
        var submit = Action(Strings.Get("Unlock"), "Unlock", () =>
        {
            if (ValidatePin(prompt.Text ?? ""))
            {
                // A sync may have committed while the projection was locked.
                // Refresh before queued prompts and worker requests resume.
                Account.RefreshBroker();
                wait.TrySetResult();
            }
            else
            {
                prompt.Text = "";
                info.Classes.Set("danger", true);
                prompt.Focus();
                info.Text = Store.Get<LockCode>("pin")?.Until > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    ? "Too many attempts. Wait 30 seconds." : "Incorrect PIN.";
            }
        }, true);
        submit.IsDefault = true;
        body.Children.Add(heading);
        body.Children.Add(info);
        body.Children.Add(prompt);
        var quit = Action("Exit and disconnect", "QuitLocked", () => { Exit(); wait.TrySetResult(); });
        quit.Classes.Add("danger");
        body.Children.Add(Actions(submit, quit));
        gate.Closing += (_,e) => { if (!quitting && !wait.Task.IsCompleted) e.Cancel = true; };
        gate.Opened += (_,_) => prompt.Focus();
        gate.Show();
        await wait.Task;
        if (!quitting)
        {
            foreach (var c in surfaces) c.IsVisible = true;
            gate.Close();
        }
        unlocking = null;
        if (!quitting) Assistant.Resume();
    }
}

internal sealed partial class Launcher
{
    private async Task Security(Window owner)
    {
        try
        {
            bool enabled = app.Store.Get<LockCode>("pin") != null;
            if (enabled)
            {
                var current = await Ask(owner, Strings.Get("App lock"), "Current PIN", true);
                if (current == null) return;
                if (!app.ValidatePin(current)) throw new InvalidOperationException("PIN incorrect or temporarily locked.");
                var action = await Choose(owner, "App lock", "Update the PIN for this PC?", "Change", "Remove", "Cancel");
                if (action == "Remove") { app.Store.Remove("pin"); return; }
                if (action != "Change") return;
            }
            string? pin = await Ask(owner, Strings.Get("App lock"), "Enter a PIN of 4 to 64 digits. BoostSSH will lock on launch and after one minute in the background.", true);
            if (pin == null) return;
            var code = LockCode.Create(pin);
            if (pin != await Ask(owner, Strings.Get("App lock"), "Repeat your PIN", true)) throw new FormatException("PINs did not match.");
            app.Store.Set("pin",code);
            await Warn(owner, "App lock enabled on this PC.");
        }
        catch (Exception e) { await Warn(owner, e.Message); }
    }

    private async void Logs()
    {
        var owner = OwnedWindows.LastOrDefault() ?? this;
        try
        {
            if (Account.Broker is not { } broker)
                await Transcripts.TranscriptWindow.OpenAsync(owner, Paths.Root, Account.TranscriptClient);
            else await new Transcripts.TranscriptWindow(Paths.Root, Account.TranscriptClient)
            {
                BrokerTransfer = (id, phrase, ct) => broker.Request<Transcripts.TranscriptDrive.Outcome>(
                    "transcript", new TransferRequest(id, phrase), ct)
            }.ShowDialog(owner);
        }
        catch (Exception e) { await Warn(owner, Account.Failure(e)); }
    }
}
