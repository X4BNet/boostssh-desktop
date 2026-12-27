using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Transport;

namespace BoostSSH.Tests;

public sealed class SessionInformationTests
{
    [Theory]
    [InlineData("mlkem768x25519-sha256", true)]
    [InlineData("sntrup761x25519-sha512@openssh.com", true)]
    [InlineData("curve25519-sha256", false)]
    [InlineData("not-mlkem", false)]
    public void PqcUsesTheNegotiatedAlgorithm(string algorithm, bool expected) =>
        Assert.Equal(expected, new SshConnectionInfo(algorithm, "aes256-gcm@openssh.com", "aes256-gcm@openssh.com",
            "aead-gcm", "aead-gcm", "SSH-2.0-fixture").PostQuantum);

    [Fact]
    public void MoshSeparatesBootstrapPqcAndPayloadEncryptionAndTelnetWarnsAboutPlaintext()
    {
        var ssh = new SshConnectionInfo("mlkem768x25519-sha256", "aes256-gcm", "aes256-gcm", "", "", "fixture");
        var info = new SessionDetails("mosh", "Connected", 10, 20, ssh, "127.0.0.1:60001");
        var text = SessionInformation.Format("mosh://fixture", info, true);
        Assert.Contains("AES-128-OCB", text);
        Assert.Contains("Not applicable (Mosh data transport)", text);
        Assert.Contains("SSH bootstrap post-quantum: Yes", text);
        Assert.Contains("127.0.0.1:60001", text);
        Assert.Contains("payload only", text);
        Assert.Contains("None (unencrypted)", SessionInformation.Format("telnet://fixture", info with { Protocol = "telnet" }, true));
        Assert.Contains("Disconnected", SessionInformation.Format("fixture", info, false));
        Assert.DoesNotContain("local terminal", SessionInformation.Format("fixture", null, true));
        var packet = new Packet(Op.Result, Details: info);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(packet, WorkerJson.Default.Packet);
        Assert.Equal(packet, JsonSerializer.Deserialize(bytes, WorkerJson.Default.Packet));
    }

    [AvaloniaFact]
    public async Task DialogRequestsOnlyItsCapturedSessionAndKeepsTheLastSnapshotAfterDisconnect()
    {
        using var desktop = new WindowTests.Desktop();
        var session = desktop.Add("Info target");
        TerminalMenu.Invoke(session.Window, "SessionInfo");
        var request = await desktop.Read(Op.Info);
        Assert.Equal(session.Id, request.Id);
        var details = new SessionDetails("ssh", "Connected", 123, 45,
            new("curve25519-sha256", "aes256-ctr", "aes128-ctr", "hmac-sha2-256", "hmac-sha2-256", "SSH-2.0-fixture"));
        desktop.App.Handle(session, new(Op.Result, session.Id, Request: request.Request, Details: details));
        Dispatcher.UIThread.RunJobs();
        var dialog = Assert.Single(session.Window.OwnedWindows);
        var text = dialog.GetVisualDescendants().OfType<TextBox>().Single(control =>
            AutomationProperties.GetAutomationId(control) == "SessionInfoDetails");
        Assert.True(text.IsReadOnly);
        using var rendered = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        rendered.CancelAfter(TimeSpan.FromSeconds(3));
        while (text.Text?.Contains("aes256-ctr") != true)
        {
            await Task.Delay(10, rendered.Token);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Contains("aes256-ctr", text.Text);
        Assert.Same(details, session.Details);
        session.Alive = false;
        session.FailPending();
        Assert.Contains("Disconnected", SessionInformation.Format(session.Destination, session.Details, session.Alive));
        dialog.Close();
    }

    [Fact]
    public async Task WorkerCountsSuccessfulTerminalPayloadAndPreservesItAcrossAttach()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var pair = new PipePair();
        var worker = Worker.Run(pair.A);
        await pair.B.Send(new(Op.Open, Start: new("127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, "", "telnet")), ct);
        using var client = await server.AcceptTcpClientAsync(ct);
        while ((await pair.B.Read(ct)).Kind != Op.Ready) { }
        await client.GetStream().WriteAsync("hello"u8.ToArray(), ct);
        await pair.B.Send(new(Op.Input, Data: "abc"u8.ToArray()), ct);
        byte[] input = new byte[3];
        await client.GetStream().ReadExactlyAsync(input, ct);
        Assert.Equal("abc"u8.ToArray(), input);
        SessionDetails? details = null;
        while (details?.BytesReceived != 5 || details.BytesSent != 3)
        {
            await pair.B.Send(new(Op.Info, Request: Guid.NewGuid()), ct);
            var packet = await pair.B.Read(ct);
            if (packet.Kind == Op.Frame) await pair.B.Send(new(Op.Drawn), ct);
            if (packet.Details != null) details = packet.Details;
        }
        await pair.B.Send(new(Op.Attach), ct);
        Packet ready;
        do { ready = await pair.B.Read(ct); } while (ready.Kind != Op.Ready);
        Assert.Equal(5, ready.Details!.BytesReceived);
        Assert.Equal(3, ready.Details.BytesSent);
        Assert.Equal("telnet", ready.Details.Protocol);
        await pair.B.Send(new(Op.Close), ct);
        await worker.WaitAsync(ct);
    }

    [AvaloniaFact]
    public async Task RefreshKeepsTheLanguageInWhichTheDialogWasOpened()
    {
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        var malayalam = System.Globalization.CultureInfo.GetCultureInfo("ml");
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = malayalam;
            using var desktop = new WindowTests.Desktop();
            var session = desktop.Add();
            session.Alive = false;
            var showing = SessionInformation.Show(session);
            var dialog = Assert.Single(session.Window.OwnedWindows);
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
            var refresh = dialog.GetVisualDescendants().OfType<Button>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "RefreshSessionInfo");
            refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var text = dialog.GetVisualDescendants().OfType<TextBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "SessionInfoDetails");
            Assert.Contains(Strings.Get("Disconnected", malayalam), text.Text);
            dialog.Close();
            await showing;
        }
        finally { System.Globalization.CultureInfo.CurrentUICulture = previous; }
    }
}
