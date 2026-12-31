using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;
using System.Text.Json.Nodes;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private sealed class SampleClusters : IKubeProfiles
    {
        private readonly KubeProfileView profile = new(Guid.NewGuid(), "Staging",
            [new("dev", "default", "https://cluster.example")], "dev", "default", Release.Auto);
        private bool clientInstalled;
        internal Query? InformationQuery;
        internal bool IncludeSaved;
        public KubeProfileView[] List() => IncludeSaved ? [profile] : [];
        public KubeProfileView Import(byte[] data) => profile;
        public KubeProfileView[] Save(KubeEdit edit) => [profile];
        public KubeProfileView[] Remove(Guid id) => throw new InvalidOperationException();
        public Task<Guid> ConnectAsync(KubeEdit edit, CancellationToken token) =>
            throw new ToolUnavailableException("Install kubectl and add it to PATH.", new(InstalledTool.Kubectl, ToolFailureReason.NotFound));
        public Task CheckKubectlAsync(CancellationToken token) => Task.CompletedTask;
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
        {
            if (query.Operation == Operation.ConnectionInfo)
            {
                InformationQuery = query;
                return Task.FromResult("Connection status: Connected\nContext: dev\nNamespace: default\n" +
                    "API server: https://cluster.example\nTransport: HTTPS (TLS)\n" +
                    "TLS certificate verification: Enabled\nServer version: v1.37.4\nkubectl on PATH: v1.37.4");
            }
            if (!clientInstalled)
            {
                clientInstalled = true;
                throw new ToolUnavailableException("Install kubectl, add its folder to PATH, then restart BoostSSH.");
            }
            return Task.FromResult("NAME   READY\npod-1  2/2");
        }
        public void Close() { }
        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage request, CancellationToken token)
        {
            string payload = request.Operation switch
            {
                "discover" => """{"resources":[{"version":"v1","resource":"pods","kind":"Pod","namespaced":true,"verbs":["list","get"]}]}""",
                "list" => """{"items":[{"kind":"Pod","metadata":{"name":"demo","namespace":"default","uid":"sample"}}]}""",
                "overview" => """{"pods":{"items":[]},"events":{"items":[]},"namespaces":{"items":[]}}""",
                _ => "{}"
            };
            return Task.FromResult(new WorkspaceFrame("result", JsonNode.Parse(payload)));
        }
    }

    private void KubernetesScreens()
    {
        var profiles = new SampleClusters();
        var window = new KubernetesWindow(profiles, () => Task.FromResult<Stream?>(new MemoryStream([1])),
            editIcon: (_, _, _, _) => Task.CompletedTask);
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);
        void Click(string id)
        {
            Find<Button>(id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpLayout();
        }
        void Cancel(string name)
        {
            var dialog = Assert.Single(window.OwnedWindows);
            Observe(name, dialog);
            dialog.Close(false);
            PumpLayout();
        }
        try
        {
            window.Show();
            Observe("kube-empty", window);
            Click("Import");
            Click("Save");
            Observe("kube-profile", window);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            var operations = Find<ComboBox>("Operation");
            operations.SelectedItem = Operation.Logs;
            Observe("kube-logs", window);
            Click("Run");
            Observe("kube-error", window);
            operations.SelectedItem = Operation.HelmHistory;
            Observe("kube-history", window);
            Click("Remove");
            Cancel("kube-confirm");
            operations.SelectedItem = Operation.Pods;
            Click("Run");
            Assert.Empty(window.OwnedWindows);
            Observe("kube-client-missing", window);
            Click("Run");
            Assert.Contains("pod-1", Find<TextBox>("Output").Text);
            Observe("kube-results", window);
            Click("Info");
            Assert.Equal(Operation.ConnectionInfo, profiles.InformationQuery?.Operation);
            Assert.Equal("default", profiles.InformationQuery?.Namespace);
            var information = Assert.Single(window.OwnedWindows);
            Observe("kube-info", information);
            var text = information.GetVisualDescendants().OfType<TextBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "Kube.InfoDetails");
            Assert.True(text.IsReadOnly && text.AcceptsReturn);
            Assert.Equal(FlowDirection.LeftToRight, text.FlowDirection);
            Assert.Contains("https://cluster.example", text.Text);
            Assert.Contains("v1.37.4", text.Text);
            var close = information.GetVisualDescendants().OfType<Button>().Single(control =>
                AutomationProperties.GetAutomationId(control) == "Kube.CloseInfo");
            Assert.True(close.IsCancel);
            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpLayout();
            Assert.Empty(window.OwnedWindows);
            Click("Workspace");
            foreach (var platform in Enum.GetValues<KubectlPlatform>())
            {
                Find<ComboBox>("InstallPlatform").SelectedIndex = (int)platform;
                Observe("kube-install-" + platform.ToString().ToLowerInvariant(), window);
            }
            Click("CheckClient");
            Observe("kube-install-ready", window);
            Click("BackToProfile");
        }
        finally { window.Close(); }
        var workspace = new KubeWorkspaceWindow(new WorkspaceClient(profiles, Guid.NewGuid()),
            new(Guid.NewGuid(), "Staging", "dev", "default", Release.Auto), "https://cluster.example", "Direct / VPN");
        try
        {
            workspace.Show();
            Observe("kube-overview", workspace);
            foreach (var (id, name) in new[] { ("Resources", "kube-resources"), ("History", "kube-history-view") })
            {
                var button = workspace.GetVisualDescendants().OfType<Button>().Single(b =>
                    AutomationProperties.GetAutomationId(b) == "Workspace." + id);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Observe(name, workspace);
            }
        }
        finally { workspace.Close(); }
    }
}
