using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class SessionInformationBoundaryTests
{
    private static string Row(string label, string value) => Strings.Get(label) + ": " + Strings.Get(value);

    [Fact]
    public void MissingSshNegotiationIsUnavailableAndExternalTextCannotForgeInformationRows()
    {
        var pending = new SessionDetails("ssh", "Connecting");
        var text = SessionInformation.Format("ssh://fixture\nEncryption in: forged\u202e", pending, true);
        foreach (string field in new[] { "Encryption in", "Encryption out", "Integrity in", "Integrity out",
            "Key exchange", "Post-quantum key exchange", "SSH server" })
            Assert.Contains(Row(field, "Unavailable"), text);
        Assert.Contains(Row("Connection status", "Connecting"), text);
        Assert.Contains(Row("Terminal bytes received", "0"), text);
        Assert.Contains(Row("Terminal bytes sent", "0"), text);
        Assert.DoesNotContain('\u202e', text);
        Assert.Equal(1, text.Split('\n').Count(line => line.StartsWith(Strings.Get("Encryption in") + ": ", StringComparison.Ordinal)));

        var server = new BoostSSH.Transport.SshConnectionInfo("curve25519-sha256", "aes256-ctr", "aes256-ctr",
            "hmac-sha2-256", "hmac-sha2-256", "SSH-2.0-fixture\nEncryption out: forged\u001b[2J");
        text = SessionInformation.Format("fixture", pending with { Ssh = server }, true);
        Assert.DoesNotContain('\u001b', text);
        Assert.Equal(1, text.Split('\n').Count(line => line.StartsWith(Strings.Get("Encryption out") + ": ", StringComparison.Ordinal)));
        Assert.Contains(Row("Post-quantum key exchange", "No"), text);
    }

    [Fact]
    public void MissingMoshBootstrapAndNonSshProtocolsDoNotInventNegotiatedSecurity()
    {
        var mosh = new SessionDetails("mosh", "Connecting", 1234, 5678);
        string text = SessionInformation.Format("fixture", mosh, true);
        Assert.Contains(Row("UDP server", "Unavailable"), text);
        Assert.Contains(Row("SSH bootstrap key exchange", "Unavailable"), text);
        Assert.Contains(Row("SSH bootstrap post-quantum", "Unavailable"), text);
        Assert.Contains(Row("Terminal bytes received", 1234L.ToString("N0", CultureInfo.CurrentCulture)), text);
        Assert.Contains(Row("Terminal bytes sent", 5678L.ToString("N0", CultureInfo.CurrentCulture)), text);
        Assert.Contains(Row("Encryption", "Not applicable (local terminal)"),
            SessionInformation.Format("local", mosh with { Protocol = "local" }, true));
        Assert.Contains(Row("Encryption", "Unavailable"),
            SessionInformation.Format("future transport", mosh with { Protocol = "future" }, true));
    }

    private static T Find<T>(Window window, string id) where T : Control => window.GetVisualDescendants()
        .OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (!condition()) { await Task.Delay(10, timeout.Token); Pump(); }
    }

    [AvaloniaFact]
    public async Task FailedRefreshRendersTheLastPublicSnapshotWithoutDisplayingProtocolErrors()
    {
        using var desktop = new WindowTests.Desktop();
        var session = desktop.Add("Information owner");
        var original = new SessionDetails("local", "Connected", 123, 45);
        session.Details = original;
        var shown = SessionInformation.Show(session);
        Window? dialog = null;
        try
        {
            var request = await desktop.Read(Op.Info);
            Assert.Equal(session.Id, request.Id);
            dialog = Assert.Single(session.Window.OwnedWindows);
            var content = Find<TextBox>(dialog, "SessionInfoDetails");
            Assert.True(content.IsReadOnly);
            // Repeated clicks while a request is pending must not replace its
            // correlation or leave another refresh behind the first one.
            Find<Button>(dialog, "RefreshSessionInfo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            desktop.App.Handle(session, new(Op.Info, session.Id, Details: original with { BytesReceived = 999 }));
            desktop.App.Handle(session, new(Op.Result, session.Id, "synthetic-private-protocol-error", A: -1, Request: request.Request));
            await Until(() => content.Text?.Contains(Row("Terminal bytes received", "999"), StringComparison.Ordinal) == true);
            Assert.DoesNotContain("synthetic-private-protocol-error", content.Text);
            Assert.Equal(999, session.Details!.BytesReceived);
        }
        finally
        {
            (dialog ?? session.Window.OwnedWindows.SingleOrDefault())?.Close();
            await shown.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaFact]
    public async Task ClosingInformationCancelsItsPendingRefreshAndIgnoresLateDisplayUpdates()
    {
        using var desktop = new WindowTests.Desktop();
        var session = desktop.Add("Closing information");
        session.Details = new("local", "Connected", 12, 3);
        var shown = SessionInformation.Show(session);
        Window? dialog = null;
        try
        {
            var request = await desktop.Read(Op.Info);
            dialog = Assert.Single(session.Window.OwnedWindows);
            var content = Find<TextBox>(dialog, "SessionInfoDetails");
            string? before = content.Text;
            dialog.Close();
            await shown;
            // A reply already queued by the worker can arrive after cancellation.
            desktop.App.Handle(session, new(Op.Result, session.Id, Request: request.Request,
                Details: new("local", "Disconnected", 424242, 3)));
            await Task.Yield();
            Pump();
            Assert.Empty(session.Window.OwnedWindows);
            Assert.Equal(before, content.Text);
        }
        finally
        {
            if (dialog?.IsVisible == true) dialog.Close();
            await shown.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaFact]
    public async Task AClosingSessionCanRefreshCachedCountersAfterItsTransportDisconnects()
    {
        using var desktop = new WindowTests.Desktop();
        var session = desktop.Add("Disconnecting information");
        session.Closing = true;
        session.Details = new("local", "Connected", 17, 19);
        var shown = SessionInformation.Show(session);
        var dialog = Assert.Single(session.Window.OwnedWindows);
        try
        {
            var content = Find<TextBox>(dialog, "SessionInfoDetails");
            Assert.Contains(Row("Terminal bytes received", "17"), content.Text);
            session.Alive = false;
            Find<Button>(dialog, "RefreshSessionInfo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.Contains(Row("Connection status", "Disconnected"), content.Text);
            Assert.Contains(Row("Terminal bytes sent", "19"), content.Text);
        }
        finally
        {
            dialog.Close();
            await shown.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }
}
