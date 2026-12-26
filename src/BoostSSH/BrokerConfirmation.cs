using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using BoostSSH.Protection;
using static BoostSSH.Ui;

namespace BoostSSH;

// A fresh, broker-owned process for one decision. It never initializes the
// desktop, opens a profile, or accepts a question from a desktop window.
internal sealed class BrokerConfirmation(Link link) : Application
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(90);

    internal static CredentialBroker? Open(Func<Profiles> open) =>
        Open(open, message => Ask(message, retry: true));

    internal static CredentialBroker? Open(Func<Profiles> open, Func<string, bool> retry)
    {
        while (true)
        {
            Profiles? store = null;
            try
            {
                store = open();
                return new CredentialBroker(store);
            }
            catch (ProfileKeyException e)
            {
                store?.Dispose();
                if (!retry(e.Message)) return null;
            }
            catch { store?.Dispose(); throw; }
        }
    }

    internal static bool Ask(string message) => Ask(message, retry: false);

    private static bool Ask(string message, bool retry)
    {
        using var deadline = new CancellationTokenSource(Lifetime);
        try { return Launch(message, retry, deadline.Token).GetAwaiter().GetResult(); }
        catch (Exception e) { Paths.Log(e); return false; }
    }

    private static async Task<bool> Launch(string message, bool retry, CancellationToken token)
    {
        var (process, pipe) = await Link.Start("--confirm", token).ConfigureAwait(false);
        using (process)
        using (pipe)
        {
            if (!await Request(pipe, message, retry, token).ConfigureAwait(false)) return false;
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return process.ExitCode == 0 && !token.IsCancellationRequested;
        }
    }

    internal static async Task<bool> Request(Link pipe, string message, bool retry, CancellationToken token)
    {
        var id = Guid.NewGuid();
        try
        {
            await pipe.Send(new(Op.Notice, Text: message, A: retry ? 1 : 0, Request: id), token).ConfigureAwait(false);
            var reply = await pipe.Read(token).ConfigureAwait(false);
            return !token.IsCancellationRequested && reply == new Packet(Op.Answer, A: 1, Request: id);
        }
        catch (Exception) { return false; }
    }

    internal static int Run(Link pipe) => AppBuilder.Configure(() => new BrokerConfirmation(pipe))
        .UsePlatformDetect().StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        var source = new Uri("avares://BoostSSH/Styles.axaml");
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(source) { Source = source });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        base.OnFrameworkInitializationCompleted();
        Dispatcher.UIThread.Post(async () =>
        {
            using var deadline = new CancellationTokenSource(Lifetime);
            desktop.Shutdown(await Respond(link, window => window.Show(), deadline.Token));
        });
    }

    // A second message or a closed pipe both invalidate the pending question.
    private static async Task WatchParent(Link pipe, CancellationToken token)
    {
        try { await pipe.Read(token).ConfigureAwait(false); }
        catch (Exception) { }
    }

    internal static async Task<int> Respond(Link pipe, Action<Window> present, CancellationToken token)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
        Window? window = null;
        try
        {
            var question = await pipe.Read(token);
            if (question.Kind != Op.Notice || question.Request == Guid.Empty || question.A is not (0 or 1)
                || string.IsNullOrWhiteSpace(question.Text)) return 1;
            var disconnected = WatchParent(pipe, watch.Token);
            if (disconnected.IsCompleted) return 1;
            var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window = Dialog(question.Text, question.A == 1, choice);
            present(window);
            await Task.WhenAny(choice.Task, disconnected).WaitAsync(token);
            if (disconnected.IsCompleted || token.IsCancellationRequested) return 1;
            await pipe.Send(new(Op.Answer, A: await choice.Task ? 1 : 0, Request: question.Request), token);
            await pipe.Finish();
            return 0;
        }
        catch (Exception) { return 1; }
        finally
        {
            watch.Cancel();
            if (window?.IsVisible == true) window.Close();
        }
    }

    private static Window Dialog(string message, bool retry, TaskCompletionSource<bool> choice)
    {
        var dialog = Panel(retry ? "BoostSSH · Unlock saved data" : "BoostSSH · Credential access", out var body);
        dialog.ShowInTaskbar = true;
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        body.Children.Add(Section(retry ? "Unlock the desktop keyring" : "Review credential access"));
        string text = string.Join('\n', message.ReplaceLineEndings("\n").Split('\n').Select(AgentPrompt.Display));
        body.Children.Add(Label(text).Id("ConfirmationMessage"));
        bool allowed = false;
        var cancel = Action(Strings.Get(retry ? "Exit" : "Cancel"), "Cancel", dialog.Close);
        cancel.IsDefault = cancel.IsCancel = true;
        var accept = Action(retry ? "Try again" : "Allow", retry ? "RetryProfile" : "Allow", () =>
        {
            allowed = true;
            dialog.Close();
        }, true);
        body.Children.Add(Actions(accept, cancel));
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.Closed += (_, _) => choice.TrySetResult(allowed);
        return dialog;
    }
}
