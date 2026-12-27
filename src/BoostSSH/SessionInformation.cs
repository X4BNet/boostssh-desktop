using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using static BoostSSH.Ui;

namespace BoostSSH;

internal static class SessionInformation
{
    internal static string Format(string destination, SessionDetails? info, bool alive, CultureInfo? culture = null)
    {
        var text = new StringBuilder();
        string Translate(string value) => Strings.Get(value, culture ?? CultureInfo.CurrentUICulture);
        // Sanitize external values before translation, preserving joining
        // characters in the reviewed UI strings.
        string? Safe(string? value) => string.IsNullOrEmpty(value) ? null : AgentPrompt.Display(value);
        void Row(string label, string? value) => text.Append(Translate(label)).Append(": ")
            .AppendLine(value ?? Translate("Unavailable"));
        string? Pq(bool? value) => value is { } yes ? Translate(yes ? "Yes (hybrid key exchange)" : "No") : null;
        Row("Destination", Safe(destination));
        Row("Protocol", Safe(info?.Protocol.ToUpperInvariant()));
        Row("Connection status", !alive ? Translate("Disconnected") : Translate(Safe(info?.State) ?? "Connecting"));
        if (info?.Protocol == "ssh")
        {
            Row("Encryption in", Safe(info.Ssh?.CipherIn));
            Row("Encryption out", Safe(info.Ssh?.CipherOut));
            Row("Integrity in", Safe(info.Ssh?.MacIn));
            Row("Integrity out", Safe(info.Ssh?.MacOut));
            Row("Key exchange", Safe(info.Ssh?.KeyExchange));
            Row("Post-quantum key exchange", Pq(info.Ssh?.PostQuantum));
            Row("SSH server", Safe(info.Ssh?.ServerVersion));
        }
        else if (info?.Protocol == "mosh")
        {
            Row("Encryption", "AES-128-OCB");
            Row("Transport", "UDP · roaming");
            Row("UDP server", Safe(info.MoshEndpoint));
            Row("Post-quantum key exchange", Translate("Not applicable (Mosh data transport)"));
            Row("SSH bootstrap key exchange", Safe(info.Ssh?.KeyExchange));
            Row("SSH bootstrap post-quantum", Pq(info.Ssh?.PostQuantum));
        }
        else Row("Encryption", info?.Protocol switch
        {
            "telnet" => Translate("None (unencrypted)"),
            "local" => Translate("Not applicable (local terminal)"),
            _ => null
        });
        Row("Terminal bytes received", info?.BytesReceived.ToString("N0", CultureInfo.CurrentCulture));
        Row("Terminal bytes sent", info?.BytesSent.ToString("N0", CultureInfo.CurrentCulture));
        Row("Latency", Translate("Unavailable (not exposed by this transport)"));
        text.AppendLine().Append(Translate("Byte counts include terminal payload only, not network overhead, file transfers or port forwards."));
        return text.ToString();
    }

    internal static async Task Show(Session session)
    {
        var culture = CultureInfo.CurrentUICulture;
        var dialog = Panel(Strings.Get("Session info"), out var body, 580, resizable: true);
        using var lifetime = new CancellationTokenSource();
        var content = Field("Session info", "SessionInfoDetails");
        content.IsReadOnly = content.AcceptsReturn = true;
        content.TextWrapping = TextWrapping.Wrap;
        content.FlowDirection = FlowDirection.LeftToRight;
        content.Height = 400;
        body.Children.Add(content);
        bool refreshing = false;
        void Render()
        {
            if (session.Cluster is not { } cluster)
            {
                content.Text = Format(session.Destination, session.Details, session.Alive, culture);
                return;
            }
            var details = new StringBuilder();
            void Row(string key, string value) =>
                details.Append(Strings.Get(key, culture)).Append(": ").AppendLine(AgentPrompt.Display(value));
            Row("Destination", session.Name);
            Row("Protocol", "Kubernetes");
            Row("Context", cluster.Context);
            Row("Server", cluster.Server);
            Row("Route", cluster.Route);
            Row("Connection status", session.Message);
            content.Text = details.ToString();
        }
        async Task Refresh()
        {
            if (refreshing || lifetime.IsCancellationRequested) return;
            refreshing = true;
            try
            {
                if (session.Cluster == null && session.Alive && !session.Closing)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var reply = await session.Call(new(Op.Info), timeout.Token);
                    if (reply.Details != null) session.Details = reply.Details;
                }
                if (!lifetime.IsCancellationRequested) Render();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                if (!lifetime.IsCancellationRequested) Render();
            }
            finally { refreshing = false; }
        }
        var refresh = Action(Strings.Get("Refresh"), "RefreshSessionInfo", () => _ = Refresh());
        var close = Action(Strings.Get("Close"), "CloseSessionInfo", dialog.Close);
        close.IsCancel = true;
        body.Children.Add(Actions(refresh, close));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += async (_, _) => await Refresh();
        dialog.Opened += async (_, _) => { timer.Start(); await Refresh(); };
        dialog.Closed += (_, _) => { timer.Stop(); lifetime.Cancel(); };
        Render();
        await dialog.ShowDialog(session.Window);
    }
}
