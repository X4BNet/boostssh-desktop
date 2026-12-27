using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using BoostSSH.Sync;
using BoostSSH.Terminal;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private static readonly string[] AssistantInventory =
    [
        "assistant/access", "assistant/suggestion", "assistant/open", "assistant/new-connection",
        "assistant/edit-connection", "assistant/group", "assistant/snippet", "assistant/menu",
        "assistant/share", "assistant/share-invalid", "assistant/clients"
    ];

    private async Task AssistantScreens(WindowTests.Desktop desktop)
    {
        var main = desktop.Main;
        var token = TestContext.Current.CancellationToken;
        var access = McpAssistant.ReviewAccess(main, Path.Combine("Example", "Assistant.app"), 1234, token);
        var dialog = DialogChild(main);
        Observe("assistant/access", dialog);
        Assert.True(DialogControl<Button>(dialog, "McpDeny").IsFocused);
        PressDialog(dialog, "McpDeny");
        Assert.False(await access);

        // WindowTests.Desktop never starts the listener. Use only the in-process
        // UI and the disposable profile, without accepting, saving or sharing.
        using var assistant = desktop.App.Assistant;
        var profile = new SyncedConnection(Guid.NewGuid().ToString(), "Staging", "staging.example.test", Username: "demo");
        desktop.Account.Edit(state => state.Upsert(profile));
        assistant.Apply(new(true, McpAccess.Prompt, [], []));
        var client = new McpClientSession("Example assistant");
        assistant.Add(client);
        var suggestion = assistant.Actions.Execute(client,
            new("boostssh_suggest", Text: "Sample suggestion for review."), token);
        dialog = DialogChild(main);
        Observe("assistant/suggestion", dialog);
        Assert.True(DialogControl<TextBox>(dialog, "McpPreview").IsReadOnly);
        CheckTechnical(dialog, "McpPreview");
        PressDialog(dialog, "McpDismiss");
        Assert.Equal("previewed", (await suggestion).State);

        var opening = main.Connect(profile, assistant: client.Name, ct: token);
        dialog = DialogChild(main);
        Observe("assistant/open", dialog);
        PressDialog(dialog, "Cancel");
        Assert.Null(await opening);
        Assert.Empty(desktop.App.PendingSessions);

        async Task Review(string id, Task<bool> pending, string save)
        {
            var editor = DialogChild(main);
            Observe(id, editor);
            Assert.False(DialogControl<Button>(editor, save).IsDefault);
            if (save == "SaveSnippet")
                Assert.DoesNotContain(editor.GetVisualDescendants().OfType<Control>(),
                    c => AutomationProperties.GetAutomationId(c) == "TestSnippet");
            PressDialog(editor, "Cancel");
            Assert.False(await pending);
        }

        McpDraft Draft(string kind, string? text = null) => new(client.Name,
            new("boostssh_propose", Kind: kind, Name: "Example draft", Text: text), token);
        await Review("assistant/new-connection",
            Editors.Profile(main, desktop.Account, null, proposal: Draft("connection")), "SaveProfile");
        await Review("assistant/edit-connection",
            Editors.Profile(main, desktop.Account, profile, proposal: Draft("connection")), "SaveProfile");
        await Review("assistant/group", Editors.NewGroup(main, desktop.Account, Draft("group")), "SaveGroup");
        await Review("assistant/snippet",
            Editors.Snippets(main, desktop.App, Draft("snippet", "Sample text")), "SaveSnippet");

        var session = desktop.Add("Example terminal");
        var owner = session.Window;
        using var engine = new TerminalEngine();
        engine.Feed("Sample selection"u8);
        session.View.Snapshot = engine.Snapshot();
        session.View.SelectAll();
        void CheckMenu(string id, int children)
        {
            var menu = TerminalMenu.Open(owner);
            Observe(id, menu);
            var share = menu.Items.OfType<MenuItem>().Single(i => AutomationProperties.GetAutomationId(i) == "McpShare");
            Assert.True(share.IsEnabled);
            Assert.Equal(children, share.Items.Count);
            menu.Close();
        }
        CheckMenu("assistant/menu", 0);
        var sharing = assistant.Actions.Share(owner, client, session.View.SelectedText);
        dialog = DialogChild(owner);
        Observe("assistant/share", dialog);
        var preview = DialogControl<TextBox>(dialog, "McpPreview");
        Assert.False(preview.IsReadOnly);
        preview.Text = "";
        Observe("assistant/share-invalid", dialog);
        Assert.False(DialogControl<Button>(dialog, "McpShareOnce").IsEnabled);
        PressDialog(dialog, "Cancel");
        await sharing;
        Assert.Null(client.Take());
        assistant.Add(new McpClientSession("Another assistant"));
        CheckMenu("assistant/clients", 2);
    }
}
