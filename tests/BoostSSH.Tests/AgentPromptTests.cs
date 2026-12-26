using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class AgentPromptTests
{
    private static AgentCallerRequest Request()
    {
        AgentCallerNode[] chain = [new(44, @"ssh.exe", "", 3),
            new(43, @"pwsh.exe", "", 2), new(42, @"codex.exe", "", 1)];
        return new(chain, AgentGroups.Suggest(chain), "Sign", "SHA256:Example", false, false, false, false, null);
    }

    private static T Find<T>(Window dialog, string id) where T : Control =>
        dialog.GetVisualDescendants().OfType<T>().Single(x => AutomationProperties.GetAutomationId(x) == id);

    private static Window Dialog(Window owner)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(owner.OwnedWindows);
    }

    private static void Click(Window dialog, string id)
    {
        Find<Button>(dialog, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task AssistantIsSuggestedButNarrowerNodesAreSelectable()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = AgentPrompt.Ask(owner, Request(), TestContext.Current.CancellationToken);
            var dialog = Dialog(owner);
            Assert.False(dialog.CanResize);
            Assert.Equal("SHA256:Example", Find<TextBlock>(dialog, "AgentFingerprint").Text);
            var tree = Find<TreeView>(dialog, "AgentProcessTree");
            Assert.Same(Find<TreeViewItem>(dialog, "AgentGroup2"), tree.SelectedItem);
            Assert.Equal("codex.exe", Find<TextBlock>(dialog, "AgentTarget").Text);
            var remember = Find<CheckBox>(dialog, "AgentRemember");
            Assert.True(remember.IsEnabled);
            Assert.False(remember.IsChecked);
            tree.SelectedItem = Find<TreeViewItem>(dialog, "AgentGroup0");
            Assert.Equal("ssh.exe", Find<TextBlock>(dialog, "AgentTarget").Text);
            tree.SelectedItem = null;
            Assert.Equal("ssh.exe", Find<TextBlock>(dialog, "AgentTarget").Text);
            tree.SelectedItem = Find<TreeViewItem>(dialog, "AgentGroup1");
            Assert.Equal("pwsh.exe", Find<TextBlock>(dialog, "AgentTarget").Text);
            remember.IsChecked = true;
            Assert.Equal("Allow and remember", Find<Button>(dialog, "AgentAllow").Content);
            remember.IsChecked = false;
            Assert.Equal("Deny", Find<Button>(dialog, "AgentDeny").Content);
            remember.IsChecked = true;
            Click(dialog, "AgentAllow");
            Assert.Equal(new AgentCallerAnswer(true, 1, true), await pending);
            pending = AgentPrompt.Ask(owner, Request(), TestContext.Current.CancellationToken);
            dialog = Dialog(owner);
            Find<CheckBox>(dialog, "AgentRemember").IsChecked = true;
            Click(dialog, "AgentDeny");
            Assert.Equal(new AgentCallerAnswer(false, 2, true), await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task WslClaimsAreAdvisoryAndUncertainRequestCannotBeRemembered()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var request = Request() with { Wsl = true, WslInfo = "linux\n\u202eapp", Incomplete = true,
                Restricted = true, Operation = "List keys" };
            var pending = AgentPrompt.Ask(owner, request, TestContext.Current.CancellationToken);
            var dialog = Dialog(owner);
            Assert.Contains("linux��app", Find<TextBlock>(dialog, "AgentWslInfo").Text);
            Assert.NotNull(Find<TextBlock>(dialog, "AgentUnknown"));
            var remember = Find<CheckBox>(dialog, "AgentRemember");
            Assert.False(remember.IsEnabled);
            remember.IsChecked = true;
            Click(dialog, "AgentAllow");
            Assert.Equal(new AgentCallerAnswer(true, 2, false), await pending);
            pending = AgentPrompt.Ask(owner, request with { WslInfo = null }, TestContext.Current.CancellationToken);
            dialog = Dialog(owner);
            dialog.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, null);
            Assert.True(dialog.IsVisible);
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new AgentCallerAnswer(), await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task CancelledPromptsCloseWithoutApproval()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            using var timeout = new CancellationTokenSource();
            var pending = AgentPrompt.Ask(owner, Request() with { Trusted = true }, timeout.Token);
            var dialog = Dialog(owner);
            Assert.True(dialog.IsVisible);
            timeout.Cancel();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new AgentCallerAnswer(), await pending);
            Assert.Equal(new AgentCallerAnswer(), await AgentPrompt.Ask(owner, Request(), timeout.Token));
            Assert.Empty(owner.OwnedWindows);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task AddApplicationRulesPinsOnlyApprovedImages()
    {
        var owner = new Window();
        owner.Show();
        string file = Path.GetTempFileName();
        try
        {
            var choices = new Queue<string?>([null, file, file, file + ".missing"]);
            var pending = AgentPrompt.Settings(owner, new(), _ => Task.FromResult(choices.Dequeue()));
            var dialog = Dialog(owner);
            var list = Find<ListBox>(dialog, "AgentRules");
            async Task WaitUntil(Func<bool> ready)
            {
                for (int i = 0; i < 100 && !ready(); ++i)
                {
                    await Task.Delay(20, TestContext.Current.CancellationToken);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(ready());
            }
            Click(dialog, "AgentAddAllow");
            Assert.Single(list.Items);
            Click(dialog, "AgentAddAllow");
            await WaitUntil(() => list.IsEffectivelyEnabled);
            var first = Assert.IsType<AgentCallerRule>(Assert.IsType<ListBoxItem>(Assert.Single(list.Items)).Tag);
            Assert.True(first.Allow && first.Children);
            Assert.NotNull(first.Hash);
            Find<CheckBox>(dialog, "AgentChildren").IsChecked = false;
            Click(dialog, "AgentAddBlock");
            await WaitUntil(() => list.IsEffectivelyEnabled);
            var last = Assert.IsType<AgentCallerRule>(Assert.IsType<ListBoxItem>(list.Items[1]).Tag);
            Assert.False(last.Allow || last.Children);
            Assert.Null(last.Hash);
            Click(dialog, "AgentAddAllow");
            await WaitUntil(() => dialog.OwnedWindows.Any());
            Click(Dialog(dialog), "OK");
            await WaitUntil(() => list.IsEffectivelyEnabled);
            Click(dialog, "AgentSave");
            var saved = Assert.IsType<AgentCallerPolicy>(await pending);
            Assert.Equal(2, saved.Rules!.Length);
        }
        finally { owner.Close(); File.Delete(file); }
    }

    [AvaloniaFact]
    public async Task FilterEditorShowsScopeAndDoesNotSaveCancelledChanges()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var policy = new AgentCallerPolicy(Rules: [new("editor.exe", true, true, "hash", "ssh.exe",
                "hash", "Sign", "key-id", "codex.exe"), new("pwsh.exe", false, false),
                new("tool.exe", true, false, "hash", "ssh.exe", "hash", "List keys", "")]);
            var pending = AgentPrompt.Settings(owner, policy);
            var dialog = Dialog(owner);
            var list = Find<ListBox>(dialog, "AgentRules");
            Assert.Equal(3, list.Items.Count);
            Click(dialog, "AgentRemove");
            Assert.Equal(3, list.Items.Count);
            list.SelectedIndex = 0;
            Click(dialog, "AgentRemove");
            Assert.Equal(2, list.Items.Count);
            Click(dialog, "AgentCancel");
            Assert.Null(await pending);
            Assert.Equal(3, policy.Rules!.Length);
            pending = AgentPrompt.Settings(owner, policy);
            dialog = Dialog(owner);
            list = Find<ListBox>(dialog, "AgentRules");
            list.SelectedIndex = 1;
            Click(dialog, "AgentRemove");
            Find<ComboBox>(dialog, "AgentMode").SelectedIndex = 1;
            foreach (var id in new[] { "AgentTrustedOnly", "AgentBlockAi", "AgentBlockCodex",
                "AgentBlockRestricted", "AgentBlockSandbox" })
                Find<CheckBox>(dialog, id).IsChecked = true;
            Click(dialog, "AgentSave");
            var saved = Assert.IsType<AgentCallerPolicy>(await pending);
            Assert.Equal(AgentCallerMode.AllowList, saved.Mode);
            Assert.True(saved.BlockRestricted && saved.TrustedOnly && saved.BlockCodex && saved.BlockSandbox && saved.BlockAi);
            Assert.Equal(2, saved.Rules!.Length);
            pending = AgentPrompt.Settings(owner, new());
            dialog = Dialog(owner);
            Assert.Single(Find<ListBox>(dialog, "AgentRules").Items);
            dialog.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, null);
            Assert.True(dialog.IsVisible);
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(await pending);
        }
        finally { owner.Close(); }
    }
}
