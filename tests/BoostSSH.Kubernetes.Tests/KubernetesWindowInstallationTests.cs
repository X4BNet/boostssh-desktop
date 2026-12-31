using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed partial class KubernetesWindowWorkspaceTests
{
    private static ToolUnavailableException MissingKubectl() => new("Install kubectl and add it to PATH.",
        new(InstalledTool.Kubectl, ToolFailureReason.NotFound));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingClientShowsHelpFromTheEditorAndSavedRowOpen(bool autoConnect)
    {
        var profiles = new Profiles { Connect = _ => throw MissingKubectl() };
        using var f = new Fixture(profiles, profiles.Second.Id, autoConnect);
        if (!autoConnect) f.Click("Workspace");
        Assert.True(f.Find<DockPanel>("Installation").IsEffectivelyVisible);
        Assert.Null(f.Workspace);
        Assert.Single(profiles.Attempts);
        Assert.Equal(0, profiles.ClientChecks);
        Assert.False(f.Find<Button>("ContinueConnection").IsVisible);
        Assert.Equal(KubectlInstallation.VerifyCommand, f.Find<TextBox>("VerifyCommand").Text);
        Assert.Equal(FlowDirection.LeftToRight, f.Find<TextBox>("InstallCommand").FlowDirection);
    }

    [AvaloniaFact]
    public async Task OsSelectionCopyAndGuidesUseTheSelectedInstructionsAndBackPreservesEdits()
    {
        var profiles = new Profiles { Connect = _ => throw MissingKubectl() };
        var guides = new List<Uri>();
        using var f = new Fixture(profiles, profiles.Second.Id, guide: uri => { guides.Add(uri); return Task.CompletedTask; });
        f.Find<TextBox>("Name").Text = "Unsaved name";
        f.Find<ComboBox>("Context").SelectedIndex = 1;
        f.Find<ComboBox>("Route").SelectedIndex = 2;
        f.Find<TextBox>("Namespace").Text = "qa";
        f.Click("Workspace");
        foreach (var platform in Enum.GetValues<KubectlPlatform>())
        {
            f.Find<ComboBox>("InstallPlatform").SelectedIndex = (int)platform;
            var expected = KubectlInstallation.For(platform);
            Assert.Equal(expected.Command, f.Find<TextBox>("InstallCommand").Text);
            f.Click("OpenInstallGuide");
            Assert.Equal(expected.Guide, guides.Last());
            f.Click("CopyInstallCommand");
            Assert.Equal(expected.Command, await f.Editor.Clipboard!.TryGetTextAsync());
        }
        f.Click("CopyVerifyCommand");
        Assert.Equal(KubectlInstallation.VerifyCommand, await f.Editor.Clipboard!.TryGetTextAsync());
        f.Click("ClientVersionGuide");
        Assert.Equal(KubectlInstallation.VersionGuide, guides.Last());
        f.Click("BackToProfile");
        Assert.Equal("Unsaved name", f.Find<TextBox>("Name").Text);
        Assert.Equal("qa", f.Find<TextBox>("Namespace").Text);
        Assert.Equal("Test", Assert.IsType<KubeContextView>(f.Find<ComboBox>("Context").SelectedItem).Name);
        Assert.Equal("alternate", Assert.IsType<KubeRoute>(f.Find<ComboBox>("Route").SelectedItem).Id);
        Assert.Null(profiles.Saved);
    }

    [AvaloniaFact]
    public void CheckAgainDoesNotConnectAndContinueRevalidatesTheSelectedConnection()
    {
        var profiles = new Profiles { Connect = _ => throw MissingKubectl() };
        using var f = new Fixture(profiles, profiles.Second.Id);
        f.Find<TextBox>("Namespace").Text = "qa";
        f.Click("Workspace");
        f.Click("CheckClient");
        Assert.Equal(1, profiles.ClientChecks);
        Assert.Single(profiles.Attempts);
        Assert.True(f.Find<Button>("ContinueConnection").IsEnabled);
        Assert.Contains("ready", f.Find<TextBlock>("InstallStatus").Text);
        Assert.Equal(f.Find<TextBlock>("InstallStatus").Text, AutomationProperties.GetName(f.Find<TextBlock>("InstallStatus")));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(f.Find<TextBlock>("InstallStatus")));
        profiles.Connect = _ => Task.FromResult(Guid.NewGuid());
        f.Click("ContinueConnection");
        Assert.Equal(2, profiles.Attempts.Count);
        Assert.Equal("qa", profiles.Attempts.Last().Namespace);
        Assert.Equal("jump", profiles.Attempts.Last().SshConnectionId);
        Assert.True(f.Workspace!.IsVisible);
    }

    [AvaloniaFact]
    public void AFailedRecheckRevokesContinuationAndKeepsTheHelpPageUsable()
    {
        var profiles = new Profiles { Connect = _ => throw MissingKubectl() };
        using var f = new Fixture(profiles);
        f.Click("Workspace");
        f.Click("CheckClient");
        profiles.CheckClient = _ => throw MissingKubectl();
        f.Click("CheckClient");
        Assert.False(f.Find<Button>("ContinueConnection").IsEnabled);
        Assert.Contains("Install kubectl", f.Find<TextBlock>("InstallStatus").Text);
        Assert.True(f.Find<Button>("BackToProfile").IsEnabled);
        Assert.Single(profiles.Attempts);
    }

    [AvaloniaTheory]
    [InlineData((int)ToolFailureReason.CannotStart)]
    [InlineData((int)ToolFailureReason.InvalidClient)]
    [InlineData((int)ToolFailureReason.TimedOut)]
    public void AnUnusableClientShowsItsActualFailureInsteadOfAMissingClientHeadline(int reason)
    {
        var profiles = new Profiles { Connect = _ => throw new ToolUnavailableException("Client is not usable.",
            new(InstalledTool.Kubectl, (ToolFailureReason)reason)) };
        using var f = new Fixture(profiles);
        f.Click("Workspace");
        Assert.True(f.Find<DockPanel>("Installation").IsEffectivelyVisible);
        Assert.Contains("Client is not usable", f.Find<TextBlock>("InstallStatus").Text);
        Assert.False(f.Find<Button>("ContinueConnection").IsEnabled);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingOrClosingACheckCannotEnableContinuation(bool close)
    {
        var pending = new TaskCompletionSource();
        CancellationToken token = default;
        var profiles = new Profiles { Connect = _ => throw MissingKubectl(),
            CheckClient = stop => { token = stop; return pending.Task; } };
        using var f = new Fixture(profiles);
        f.Click("Workspace");
        f.Click("CheckClient");
        Assert.False(f.Find<Button>("BackToProfile").IsEnabled);
        f.Click("CheckClient");
        Assert.Equal(1, profiles.ClientChecks);
        if (close) f.Editor.Close();
        else f.Click("CancelClientCheck");
        Assert.True(token.IsCancellationRequested);
        pending.SetResult();
        await Task.Yield();
        Fixture.Pump();
        Assert.Null(f.Workspace);
        Assert.Single(profiles.Attempts);
        Assert.Equal(!close, f.Editor.IsVisible);
        if (!close)
        {
            Assert.False(f.Find<Button>("ContinueConnection").IsEnabled);
            Assert.Contains("cancelled", f.Find<TextBlock>("InstallStatus").Text);
        }
    }

    [AvaloniaTheory]
    [InlineData((int)InstalledTool.Helm)]
    [InlineData(null)]
    public void OtherFailuresDoNotShowKubectlInstallation(int? tool)
    {
        var profiles = new Profiles { Connect = _ => throw new ToolUnavailableException("Choose credentials.",
            tool.HasValue ? new((InstalledTool)tool.Value, ToolFailureReason.NotFound) : null) };
        using var f = new Fixture(profiles);
        f.Click("Workspace");
        Assert.Contains("Choose credentials", f.Status);
        Assert.IsType<Grid>(f.Editor.Content);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void HelpActionsFitAtMinimumSizeInBothThemes(bool dark)
    {
        var profiles = new Profiles { Connect = _ => throw MissingKubectl() };
        using var f = new Fixture(profiles);
        f.Editor.Width = f.Editor.MinWidth;
        f.Editor.Height = f.Editor.MinHeight;
        f.Editor.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        f.Click("Workspace");
        f.Find<ComboBox>("InstallPlatform").SelectedIndex = (int)KubectlPlatform.Linux;
        Fixture.Pump();
        foreach (string id in new[] { "CheckClient", "BackToProfile" })
        {
            var button = f.Find<Button>(id);
            var point = button.TranslatePoint(new Point(), f.Editor)!.Value;
            Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0);
            Assert.InRange(point.X, 0, f.Editor.Bounds.Width - button.Bounds.Width);
            Assert.InRange(point.Y, 0, f.Editor.Bounds.Height - button.Bounds.Height);
        }
    }
}
