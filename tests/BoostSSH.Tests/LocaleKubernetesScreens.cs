using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private sealed class SampleClusters : IKubeProfiles
    {
        private readonly KubeProfileView profile = new(Guid.NewGuid(), "Staging",
            [new("dev", "default", "https://cluster.example")], "dev", "default", Release.Auto);
        private bool saving;
        internal Query? InformationQuery;
        internal bool IncludeSaved;
        public KubeProfileView[] List() => IncludeSaved ? [profile] : [];
        public KubeProfileView Import(byte[] data) => profile;
        public KubeProfileView[] Save(KubeEdit edit) => [profile];
        public KubeProfileView[] Remove(Guid id) => throw new InvalidOperationException();
        public async Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
        {
            if (query.Operation == Operation.ConnectionInfo)
            {
                InformationQuery = query;
                return "Connection status: Connected\nContext: dev\nNamespace: default\n" +
                    "API server: https://cluster.example\nTransport: HTTPS (TLS)\n" +
                    "TLS certificate verification: Enabled\nServer version: v1.37.4\nClient version: 1.37.4";
            }
            if (!saving)
            {
                saving = true;
                await progress.ConfirmDownload(new("Helm", "4.0", "example.org"), token);
            }
            return "NAME   READY\npod-1  2/2";
        }
        public void Close() { }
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
            Cancel("kube-download");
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
        }
        finally { window.Close(); }
    }
}
