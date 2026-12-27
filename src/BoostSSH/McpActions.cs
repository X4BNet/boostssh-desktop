using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using BoostSSH.Sync;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed record McpDraft(string Client, McpRequest Request, CancellationToken Cancelled)
{
    internal void Describe(StackPanel body)
    {
        body.Children.Add(Section($"Review a {Request.Kind} proposed by {Client}"));
        body.Children.Add(Label("Save updates your address book and syncs if enabled. Nothing will run.", 13));
    }
}

internal sealed partial class McpClientSession
{
    // Handles are distinct per approved client. They only identify entries in
    // a freshly filtered view, never authorize access by themselves.
    private readonly byte[] scope = RandomNumberGenerator.GetBytes(32);
    internal string Handle(string kind, string id) =>
        Convert.ToHexString(HMACSHA256.HashData(scope, Encoding.UTF8.GetBytes(kind + "/" + id)).AsSpan(0, 16));

    private string? excerpt;
    private CancellationTokenSource? expiry;
    private CancellationTokenRegistration erase;

    internal void Offer(string text, TimeSpan lifetime)
    {
        Take();
        expiry = CancellationTokenSource.CreateLinkedTokenSource(Closed);
        excerpt = text;
        erase = expiry.Token.Register(() => Interlocked.Exchange(ref excerpt, null));
        expiry.CancelAfter(lifetime);
    }

    internal string? Take()
    {
        erase.Dispose();
        bool expired = Closed.IsCancellationRequested || expiry?.IsCancellationRequested == true;
        expiry?.Dispose();
        expiry = null;
        var text = Interlocked.Exchange(ref excerpt, null);
        return expired ? null : text;
    }
}

// UI thread only. No broker commands, terminal input, clipboard reads or
// serialized vault records are exposed to callers.
internal sealed class McpActions(App app)
{
    private sealed record Saved(SyncedConnection Profile, McpItem Item);
    private sealed record Terminal(Session? Session, McpItem Item);

    private IEnumerable<Saved> Connections(McpClientSession client)
    {
        var state = app.Account.State;
        var blocked = state.BlockedConnections;
        var aliases = app.Assistant.Settings.Aliases;
        return from alias in aliases
               join p in state.Connections on alias.ConnectionId equals p.Id
               where p.Protocol == "ssh" && !blocked.Contains(p.Id)
               select new Saved(p, new(client.Handle("connection", p.Id), alias.Name, "connection"));
    }

    private static McpItem SessionItem(McpClientSession client, Guid id, string alias, string state) =>
        new(client.Handle("session", id.ToString()), alias, "session", state);

    private IEnumerable<Terminal> Sessions(McpClientSession client)
    {
        var aliases = Connections(client).ToDictionary(c => c.Profile.Id, c => c.Item.Name);
        foreach (var pending in app.PendingSessions)
            if (aliases.TryGetValue(pending.Profile, out var alias))
                yield return new(null, SessionItem(client, pending.Id, alias, "connecting"));
        foreach (var session in app.Windows.Values.SelectMany(w => w.LiveSessions))
            if (session.Address is { Protocol: "SSH", ProfileId: Guid id } &&
                aliases.TryGetValue(id.ToString(), out var name))
                yield return new(session, SessionItem(client, session.Id, name, session.ConnectionState));
    }

    private static McpReply List(IEnumerable<McpItem> source)
    {
        // Leave room for escaped Unicode names in the bounded pipe frame.
        var items = source.Take(257).ToArray();
        return items.Length == 257 ? new("truncated", items[..256]) : new("ready", items);
    }

    internal async Task<McpReply> Execute(McpClientSession client, McpRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        client.Closed.ThrowIfCancellationRequested();
        if (!app.Assistant.Settings.Enabled) return new("unavailable");
        if (!McpStdio.Valid(request)) return new("invalid_arguments");

        switch (request.Tool)
        {
            case "boostssh_read_share":
                return client.Take() is string text ? new("shared", Text: text) : new("nothing_shared");
            case "boostssh_status":
                return List(Sessions(client).Select(t => t.Item));
            case "boostssh_find":
                return List(Connections(client).Select(c => c.Item).Where(i =>
                    i.Name.Contains(request.Query?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)));
        }

        var caller = AgentPrompt.Display(client.Name);
        if (request.Id != null && request.Tool is "boostssh_focus" or "boostssh_suggest")
        {
            var session = Sessions(client).FirstOrDefault(t => t.Item.Id == request.Id)?.Session;
            if (session == null) return new("unavailable");
            if (session.Window.OwnedWindows.Count != 0) return new("busy");
            session.Window.Resume(session);
            if (request.Tool == "boostssh_focus") return new("focused");
            return await Suggest(session.Window, caller, request.Text!, ct);
        }

        var saved = request.Id == null ? null : Connections(client).FirstOrDefault(c => c.Item.Id == request.Id);
        if (request.Id != null && saved == null) return new("unavailable");
        if (app.Launcher == null) app.ShowLauncher();
        var owner = app.Launcher!;
        if (owner.OwnedWindows.Count != 0) return new("busy");
        if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
        if (request.Tool == "boostssh_suggest") return await Suggest(owner, caller, request.Text!, ct);
        if (request.Tool == "boostssh_open")
        {
            var id = await owner.Connect(saved!.Profile, assistant: caller, ct: ct);
            return id == null ? new("declined") :
                new("connecting", [SessionItem(client, id.Value, saved.Item.Name, "connecting")]);
        }

        var proposal = new McpDraft(caller, request, ct);
        bool accepted = request.Kind switch
        {
            "connection" => await Editors.Profile(owner, app.Account, saved?.Profile, proposal: proposal),
            "group" => await Editors.NewGroup(owner, app.Account, proposal),
            "snippet" => await Editors.Snippets(owner, app, proposal),
            _ => false
        };
        return new(accepted ? "saved" : "declined");
    }

    private static TextBox Preview(string text)
    {
        var preview = Field("Text to review", "McpPreview", text);
        preview.AcceptsReturn = true;
        preview.FontFamily = Monospace;
        preview.FlowDirection = Avalonia.Media.FlowDirection.LeftToRight;
        preview.Height = 220;
        preview.TextWrapping = TextWrapping.Wrap;
        return preview;
    }

    private static async Task<McpReply> Suggest(Window owner, string caller, string text, CancellationToken ct)
    {
        var dialog = Panel("Assistant suggestion", out var body, 550, resizable: true);
        body.Children.Add(Section($"Suggestion from {caller}"));
        body.Children.Add(Label("Review this text before using it. Nothing has been run or pasted.", 13));
        var preview = Preview(text);
        preview.IsReadOnly = true;
        body.Children.Add(preview);
        var close = Action("Close", "McpDismiss", dialog.Close);
        close.IsCancel = true;
        body.Children.Add(Actions(close));
        await ShowModal<bool>(dialog, owner, ct);
        return new("previewed");
    }

    internal async Task Share(Window owner, McpClientSession client, string selection)
    {
        if (client.Closed.IsCancellationRequested || !app.Assistant.Clients.Contains(client) ||
            string.IsNullOrWhiteSpace(selection)) return;
        try
        {
            if (Encoding.UTF8.GetByteCount(selection) > McpStdio.TextLimit)
            {
                await Choose(owner, "Share selection", "Select a smaller excerpt, up to 8 KiB.", client.Closed, "OK");
                return;
            }
            var dialog = Panel("Share selection", out var body, 550, resizable: true);
            body.Children.Add(Section($"Share once with {AgentPrompt.Display(client.Name)}?"));
            body.Children.Add(Label("Remove passwords, keys and private data first. The assistant may send this text online. " +
                "This replaces any unread selection and expires in one minute.", 13));
            var preview = Preview(selection);
            body.Children.Add(preview);
            var share = Action("Share once", "McpShareOnce", () => dialog.Close(true), true);
            var cancel = Action("Cancel", "Cancel", dialog.Close);
            cancel.IsCancel = true;
            var warning = Label("Enter text up to 8 KiB without control characters.", 13);
            body.Children.Add(warning);
            void Validate()
            {
                share.IsEnabled = McpStdio.ValidText(preview.Text);
                warning.IsVisible = !share.IsEnabled;
            }
            preview.TextChanged += (_, _) => Validate();
            Validate();
            body.Children.Add(Actions(share, cancel));
            if (await ShowModal<bool>(dialog, owner, client.Closed) && app.Assistant.Clients.Contains(client)
                && McpStdio.ValidText(preview.Text))
                client.Offer(preview.Text!, TimeSpan.FromMinutes(1));
        }
        catch (OperationCanceledException) when (client.Closed.IsCancellationRequested) { }
    }
}
