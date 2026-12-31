using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

public sealed partial class KubernetesWindow
{
    private Control? profileContent;
    internal Func<Uri, Task> OpenInstallationGuide { get; init; } = uri =>
    {
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    };

    private void ShowKubectlHelp(ToolUnavailableException failure)
    {
        profileContent ??= (Control)Content!;
        var title = Heading(failure.Failure?.Reason == ToolFailureReason.NotFound
            ? "Install kubectl to connect" : "Check your kubectl installation");
        title.FontSize = 22;
        var platform = Combo("InstallPlatform", "Installation operating system");
        var platforms = Enum.GetValues<KubectlPlatform>();
        platform.ItemsSource = platforms.Select(p => KubectlInstallation.For(p).Name).ToArray();
        var instructions = Id(Label(""), "InstallInstructions", "Installation instructions");
        var command = InstallationCommand("InstallCommand", "kubectl installation command", "");
        var copy = Button("CopyInstallCommand", "Copy command");
        var guide = Button("OpenInstallGuide", "Open official guide");
        var verify = InstallationCommand("VerifyCommand", "Verify kubectl in a new terminal", KubectlInstallation.VerifyCommand);
        var copyVerify = Button("CopyVerifyCommand", "Copy verification command");
        var compatibility = Button("ClientVersionGuide", "Choose a compatible version");
        var message = Id(Label(failure.Message), "InstallStatus", failure.Message);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        message.Classes.Add("danger");
        var check = Button("CheckClient", "Check again");
        check.Classes.Add("accent");
        var resume = Button("ContinueConnection", "Continue to connection");
        resume.IsVisible = resume.IsEnabled = false;
        var back = Button("BackToProfile", "Back");
        var cancelCheck = Button("CancelClientCheck", "Cancel check");
        cancelCheck.IsVisible = false;
        var helpActions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8,
            Children = { copy, guide } };
        var choices = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8,
            Children = { back, cancelCheck, check, resume } };
        var body = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(20),
            Children =
            {
                title,
                Label("BoostSSH needs kubectl installed on this computer before it can open a Kubernetes connection."),
                Labeled(Label("Operating system"), platform), instructions, command, helpActions,
                Label("Use a kubectl version within one minor release of your cluster's API server. Package-manager defaults may be too new for an older cluster."),
                compatibility,
                Label("After installing, open a new terminal and verify the client:"), verify, copyVerify,
                Label(OperatingSystem.IsWindows()
                    ? "After installing, choose Check again. BoostSSH also checks the current Windows PATH, so newly registered installation folders can be found without restarting."
                    : "If you changed PATH, fully exit BoostSSH, including its background tray instance, then reopen it. Check again uses the PATH inherited when BoostSSH started."),
                message
            }
        };
        var page = Id(new DockPanel(), "Installation", "kubectl installation");
        var footer = new Border { Classes = { "footer" }, Padding = new Thickness(20, 12), Child = choices };
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(footer);
        page.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body });
        KubectlInstallation Selected() => KubectlInstallation.For(platforms[platform.SelectedIndex]);
        platform.SelectionChanged += (_, _) =>
        {
            instructions.Text = Selected().Instructions;
            AutomationProperties.SetName(instructions, instructions.Text);
            command.Text = Selected().Command;
        };
        platform.SelectedIndex = Array.IndexOf(platforms, KubectlInstallation.Detect());

        void Report(string text, bool error = false)
        {
            message.Text = text;
            AutomationProperties.SetName(message, text);
            message.Classes.Set("danger", error);
        }
        async Task Copy(string text)
        {
            try
            {
                if (Clipboard == null) throw new InvalidOperationException();
                await Clipboard.SetTextAsync(text);
                // Preserve the current check result while copying instructions.
            }
            catch (Exception) { Report("Could not copy the command. Select and copy the command text instead.", true); }
        }
        async Task Open(Uri uri)
        {
            try { await OpenInstallationGuide(uri); }
            catch (Exception) { Report("Could not open the guide. Try again or copy the installation command.", true); }
        }
        void RestoreProfile()
        {
            Content = profileContent;
            profileContent = null;
            workspace.Focus();
        }
        copy.Click += async (_, _) => await Copy(Selected().Command);
        copyVerify.Click += async (_, _) => await Copy(KubectlInstallation.VerifyCommand);
        guide.Click += async (_, _) => await Open(Selected().Guide);
        compatibility.Click += async (_, _) => await Open(KubectlInstallation.VersionGuide);
        back.Click += (_, _) =>
        {
            if (request != null) return;
            RestoreProfile();
        };
        resume.Click += async (_, _) =>
        {
            if (request != null || !resume.IsEnabled) return;
            RestoreProfile();
            await OpenWorkspace();
        };
        cancelCheck.Click += (_, _) => request?.Cancel();
        check.Click += async (_, _) =>
        {
            if (request != null) return;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            BeginRequest(stop);
            check.IsEnabled = back.IsEnabled = resume.IsEnabled = false;
            resume.IsVisible = false;
            cancelCheck.IsVisible = true;
            title.Text = "Check your kubectl installation";
            Report("Checking kubectl on PATH…");
            try
            {
                await store.CheckKubectlAsync(stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                title.Text = "kubectl is ready";
                Report("kubectl is ready. Continue to open the selected connection.");
                resume.IsVisible = resume.IsEnabled = true;
                resume.Classes.Add("accent");
                check.Classes.Remove("accent");
            }
            catch (OperationCanceledException) { Report("Client check cancelled or timed out."); }
            catch (ToolUnavailableException error)
            {
                title.Text = error.Failure?.Reason == ToolFailureReason.NotFound
                    ? "Install kubectl to connect" : "Check your kubectl installation";
                Report(error.Message, true);
            }
            catch (Exception) { Report("Could not check kubectl. Check the installation and try again.", true); }
            finally
            {
                cancelCheck.IsVisible = false;
                check.IsEnabled = back.IsEnabled = true;
                if (!resume.IsEnabled) check.Classes.Add("accent");
                EndRequest(stop);
                if (!closing) (resume.IsEnabled ? resume : check).Focus();
            }
        };
        Content = page;
        check.Focus();
    }

    private static TextBox InstallationCommand(string id, string label, string value) => Id(new TextBox
    {
        Text = value, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        FlowDirection = FlowDirection.LeftToRight, MaxHeight = 240,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono"), FontSize = 13
    }, id, label);
}
