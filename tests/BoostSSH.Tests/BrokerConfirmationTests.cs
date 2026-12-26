using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Protection;

namespace BoostSSH.Tests;

public sealed class BrokerConfirmationTests
{
    private static CancellationTokenSource Deadline()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(8));
        return source;
    }

    [Fact]
    public void KeyringRequiresExplicitRetryAndOtherFailuresPropagate()
    {
        // Trigger the actual exception type without touching a user's keyring.
        var locked = (ProfileKeyException)Activator.CreateInstance(typeof(ProfileKeyException), nonPublic: true)!;
        string? question = null;
        Assert.Null(BrokerConfirmation.Open(() => throw locked, text => { question = text; return false; }));
        Assert.Equal(locked.Message, question);
        using var data = new ProfileFixture();
        int attempts = 0;
        using var broker = BrokerConfirmation.Open(() => ++attempts == 1 ? throw locked : data.Store, _ => true);
        Assert.NotNull(broker);
        Assert.Equal(2, attempts);
        Assert.Throws<IOException>(() => BrokerConfirmation.Open(() => throw new IOException()));
    }

    [Fact]
    public async Task RequestRejectsUnrelatedRepliesAndMissingApproval()
    {
        using var deadline = Deadline();
        var ct = deadline.Token;
        foreach (var variant in new[] { "wrong kind", "old", "decline", "other", "extra", "disconnect" })
        {
            using var pair = new PipePair();
            var pending = BrokerConfirmation.Request(pair.A, "Sample", true, ct);
            var packet = await pair.B.Read(ct);
            Assert.NotEqual(Guid.Empty, packet.Request);
            Assert.Equal(new Packet(Op.Notice, Text: "Sample", A: 1, Request: packet.Request), packet);
            var positive = new Packet(Op.Answer, A: 1, Request: packet.Request);
            if (variant == "disconnect") pair.B.Dispose();
            else await pair.B.Send(variant switch
            {
                "wrong kind" => positive with { Kind = Op.Notice },
                "old" => positive with { Request = Guid.NewGuid() },
                "decline" => positive with { A = 0 },
                "other" => positive with { A = 2 },
                _ => positive with { Text = "extra" }
            }, ct);
            Assert.False(await pending.WaitAsync(ct));
        }
        using var expired = new PipePair();
        deadline.Cancel();
        Assert.False(await BrokerConfirmation.Request(expired.A, "Sample", false, ct));
    }

    [Fact]
    public async Task MalformedQuestionNeverShowsAWindow()
    {
        using var deadline = Deadline();
        var valid = new Packet(Op.Notice, Text: "Review this change?", Request: Guid.NewGuid());
        foreach (var packet in new[] { valid with { Kind = Op.Exit }, valid with { Request = Guid.Empty },
            valid with { A = 2 }, valid with { Text = " " } })
        {
            using var pair = new PipePair();
            bool shown = false;
            await pair.A.Send(packet, deadline.Token);
            Assert.Equal(1, await BrokerConfirmation.Respond(pair.B, _ => shown = true, deadline.Token));
            Assert.False(shown);
        }
    }

    private static T Find<T>(Window dialog, string id) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);

    private static async Task<Window> Shown(TaskCompletionSource<Window> ready, CancellationToken token)
    {
        var window = await ready.Task.WaitAsync(token);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public async Task OnlyExplicitApprovalOrRetrySucceeds()
    {
        foreach (var action in new[] { "Allow", "RetryProfile", "Cancel", "Enter", "Escape", "close" })
        {
            using var deadline = Deadline();
            var ct = deadline.Token;
            using var pair = new PipePair();
            var ready = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool retry = action == "RetryProfile";
            var serve = BrokerConfirmation.Respond(pair.B, w => { w.Show(); ready.SetResult(w); }, ct);
            var request = BrokerConfirmation.Request(pair.A, "Question\nExample\u202e", retry, ct);
            var window = await Shown(ready, ct);
            Assert.True(window.ShowInTaskbar);
            Assert.False(window.CanResize);
            Assert.Equal("Question\nExample�", Find<TextBlock>(window, "ConfirmationMessage").Text);
            var decline = Find<Button>(window, "Cancel");
            Assert.True(decline.IsDefault && decline.IsCancel);
            Assert.Equal(retry ? "Exit" : "Cancel", decline.Content);
            Assert.False(Find<Button>(window, retry ? "RetryProfile" : "Allow").IsDefault);
            switch (action)
            {
                case "Enter": window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null); break;
                case "Escape": window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); break;
                case "close": window.Close(); break;
                default: Find<Button>(window, action).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); break;
            }
            Assert.Equal(0, await serve.WaitAsync(ct));
            Assert.Equal(action is "Allow" or "RetryProfile", await request.WaitAsync(ct));
            Assert.False(window.IsVisible);
        }
    }

    [AvaloniaFact]
    public async Task TimeoutOrBrokerDisconnectDismissesAnUnansweredQuestion()
    {
        foreach (var failure in new[] { "timeout", "closed", "second packet" })
        {
            using var deadline = Deadline();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            using var pair = new PipePair();
            var ready = new TaskCompletionSource<Window>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serve = BrokerConfirmation.Respond(pair.B, w => { w.Show(); ready.SetResult(w); }, timeout.Token);
            await pair.A.Send(new(Op.Notice, Text: "Question", Request: Guid.NewGuid()), deadline.Token);
            var window = await Shown(ready, deadline.Token);
            if (failure == "timeout") timeout.Cancel();
            else if (failure == "closed") pair.A.Dispose();
            else await pair.A.Send(new(Op.Notice, Text: "Second question"), deadline.Token);
            Assert.Equal(1, await serve.WaitAsync(deadline.Token));
            Assert.False(window.IsVisible);
        }
    }
}
