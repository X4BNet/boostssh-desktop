using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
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
        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] data) => profile;
        public KubeProfileView[] Save(KubeEdit edit) => [profile];
        public KubeProfileView[] Remove(Guid id) => throw new InvalidOperationException();
        public async Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
        {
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
        var window = new KubernetesWindow(new SampleClusters(), () => Task.FromResult<Stream?>(new MemoryStream([1])),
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
            var information = DialogChild(window);
            Observe("kube-information", information);
            Assert.Equal(Avalonia.Media.FlowDirection.LeftToRight, FindInfo(information).FlowDirection);
            information.Close();
        }
        finally { window.Close(); }
    }

    private static TextBox FindInfo(Window window) => window.GetVisualDescendants().OfType<TextBox>()
        .Single(control => AutomationProperties.GetAutomationId(control) == "Kube.InfoDetails");
}
