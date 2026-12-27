using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using BoostSSH.Transport;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed partial class Session
{
    // A route has at most eight jumps and a destination. Keep only a bounded,
    // in-memory log while opening. Never mix it with recorded terminal output.
    private List<string>? opening;
    private (SshConnectionPhase Phase, int Hop) latest;
    private bool ready;
    internal string ConnectionState => Message.StartsWith("Failed", StringComparison.Ordinal) ? "failed" :
        ready ? "connected" : "connecting";
    internal string? ConnectionLog => opening == null ? null : string.Join(Environment.NewLine, opening);

    private void AppendConnectionLine(string line)
    {
        opening ??= [];
        if (opening.Count == 40) opening.RemoveAt(0);
        opening.Add(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line);
    }

    internal void Notice(Packet msg)
    {
        // Existing status-only notifications (e.g. recording) have no phase.
        if (msg.A == 0) { Status(msg.Text ?? ""); return; }
        var phase = (SshConnectionPhase)msg.A;
        if (ready || !Alive || msg.B is < 0 or > 8 || latest == (phase, msg.B)) return;
        string? line = phase switch
        {
            SshConnectionPhase.Connecting => "Opening network connection…",
            SshConnectionPhase.VerifyingHost => "Verifying server host key…",
            SshConnectionPhase.Authenticating => "Authenticating…",
            SshConnectionPhase.Authenticated when msg.B > 0 => "Authentication accepted.",
            SshConnectionPhase.Authenticated when Address?.Protocol == "MOSH" => "Authentication accepted. Starting Mosh…",
            SshConnectionPhase.Authenticated => "Authentication accepted. Opening terminal…",
            SshConnectionPhase.PasswordRejected => "Password authentication was rejected by the server.",
            SshConnectionPhase.AuthenticationUnavailable => "The server did not accept a supported authentication method.",
            _ => null
        };
        if (line == null) return;
        if (opening == null) AppendConnectionLine("Starting connection.");
        latest = (phase, msg.B);
        if (msg.B != 0) line = $"Jump host {msg.B} · {line}";
        AppendConnectionLine(line);
        Status(line);
    }

    internal void ConnectionReady()
    {
        ready = true;
        opening = null;
        Status("");
    }

    internal void ConnectionFailed(Packet msg)
    {
        // Error strings may contain server-controlled content or private paths.
        if (latest.Phase is SshConnectionPhase.PasswordRejected or SshConnectionPhase.AuthenticationUnavailable)
        {
            Status("Failed · " + Message);
            return;
        }
        var reason = (ConnectionFailure)msg.A switch
        {
            ConnectionFailure.Timeout => "Connection timed out.",
            ConnectionFailure.Network => "Check the host name and network connection.",
            ConnectionFailure.MissingFile => "A required local file was not found.",
            _ when ready => "Connection interrupted.",
            _ when latest.Phase == SshConnectionPhase.Connecting => "Could not connect. Check the host and port.",
            _ when latest.Phase == SshConnectionPhase.VerifyingHost => "Could not verify the server host key.",
            _ when latest.Phase == SshConnectionPhase.Authenticating => "Authentication failed. Check the selected identity.",
            _ when latest.Phase == SshConnectionPhase.Authenticated => "Could not open the terminal.",
            _ => "Could not start the connection."
        };
        if (!ready) AppendConnectionLine(reason);
        Status("Failed · " + reason);
    }

    internal void ConnectionEnded()
    {
        if (Message.StartsWith("Failed", StringComparison.Ordinal)) { Window.UpdateTitle(); return; }
        if (opening != null) AppendConnectionLine("Connection closed.");
        Status(Strings.Get("Disconnected"));
    }
}

internal sealed partial class SessionWindow
{
    private readonly ThemeVariantScope connectionLog = new() { RequestedThemeVariant = ThemeVariant.Dark, IsVisible = false };

    private Control BuildConnectionLog() => connectionLog.Id("ConnectionProgress");

    private sealed class ConnectionPanel : Grid
    {
        private readonly TextBlock heading = Label(Strings.Get("Connection log"), 17, true);
        private readonly TextBlock lines = Label("", 14).Id("ConnectionLog");
        private readonly Button cancel;

        internal ConnectionPanel(SessionWindow owner)
        {
            Background = CanvasColor;
            RowDefinitions = new("Auto,*");
            heading[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AccentYellow");
            var copy = Action(Strings.Get("Copy log"), "CopyConnectionLog", async () =>
            {
                try
                {
                    if (owner.Clipboard is { } clipboard) await clipboard.SetTextAsync(lines.Text ?? "");
                }
                catch (Exception) { await Warn(owner, "Could not copy the connection log."); }
            });
            cancel = Action(Strings.Get("Cancel"), "CancelConnection", () =>
            {
                if (owner.active is { } session) _ = owner.CloseSessions([session]);
            });
            var header = Across(heading, Row(copy, cancel));
            header.Margin = new Thickness(16, 10, 12, 6);
            Children.Add(header);
            lines.FontFamily = Ui.Monospace;
            lines.LineHeight = 24;
            lines.Foreground = new SolidColorBrush(Color.Parse("#d8e3e9"));
            lines.VerticalAlignment = VerticalAlignment.Top;
            lines.Margin = new Thickness(16, 6, 16, 14);
            var scroll = new ScrollViewer { Content = lines };
            scroll.ScrollChanged += (_, e) =>
            {
                if (e.ExtentDelta.Y > 0) scroll.Offset = new Vector(0, scroll.Extent.Height);
            };
            SetRow(scroll, 1);
            Children.Add(scroll);
        }

        internal void ShowLog(string text, bool alive)
        {
            heading.Text = alive ? Strings.Get("Connection log") : Strings.Get("Connection closed");
            cancel.Content = Strings.Get(alive ? "Cancel" : "Close");
            lines.Text = text;
        }
    }

    private void UpdateConnectionLog(Session session)
    {
        if (session.ConnectionLog is { } text)
        {
            if (connectionLog.Child is not ConnectionPanel panel)
                connectionLog.Child = panel = new ConnectionPanel(this);
            panel.ShowLog(text, session.Alive);
            connectionLog.IsVisible = true;
            // Keep the terminal measured for the initial PTY resize, but never
            // queue typed characters or paste commands behind a login prompt.
            surface.IsEnabled = false;
        }
        else if (connectionLog.IsVisible)
        {
            connectionLog.IsVisible = false;
            connectionLog.Child = null;
            surface.IsEnabled = true;
            if (IsActive && ContextMenu?.IsOpen != true) session.View.Focus();
        }
    }
}
