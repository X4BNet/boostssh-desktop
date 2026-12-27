using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubernetesInformationTests
{
    [Fact]
    public async Task InfoUsesTheSameCredentialRedactionAsOtherClusterResults()
    {
        using var folder = new TestFolder();
        var profile = KubeConfigTests.Profile();
        new LocalProfiles(folder.Root).Save([profile]);
        var store = new KubeProfiles(folder.Root, (_, selected, query, _, _) =>
        {
            Assert.Equal(Operation.ConnectionInfo, query.Operation);
            return Task.FromResult("Server version: " + selected.Selected.Token);
        });
        var view = Assert.Single(store.List());
        var text = await store.RunAsync(new(view.Id, view.Name, view.Context, view.Namespace, view.Pin),
            new(Operation.ConnectionInfo, view.Namespace), new(_ => { }, (_, _) => Task.FromResult(false)),
            TestContext.Current.CancellationToken);
        Assert.Contains("[redacted]", text);
        Assert.DoesNotContain(profile.Selected.Token!, text);
    }

    private sealed class Profiles : IKubeProfiles
    {
        internal readonly TaskCompletionSource<string> Result = new();
        internal Query? Query;
        public KubeProfileView[] List() => [new(Guid.NewGuid(), "fixture", [new("test", "default", "https://fixture.invalid")], "test", "default", "Auto")];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public void Close() { }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token)
        {
            Query = query;
            return Result.Task.WaitAsync(token);
        }
    }

    private static T Find<T>(Window window, string id) where T : Control => window.GetVisualDescendants().OfType<T>()
        .Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);

    [AvaloniaFact]
    public async Task InfoUsesSelectedProfileAndShowsReadOnlyConnectionDetails()
    {
        var profiles = new Profiles();
        var window = new KubernetesWindow(profiles);
        window.Show();
        try
        {
            Find<Button>(window, "Info").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Operation.ConnectionInfo, profiles.Query?.Operation);
            Assert.False(Find<Button>(window, "Info").IsEnabled);
            profiles.Result.SetResult("Connection status: Connected\nServer version: v1.37.4\nClient version: 1.37.4");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(3));
            while (!window.OwnedWindows.Any()) { await Task.Delay(10, stop.Token); Dispatcher.UIThread.RunJobs(); }
            var dialog = Assert.Single(window.OwnedWindows);
            var text = Find<TextBox>(dialog, "InfoDetails");
            Assert.True(text.IsReadOnly);
            Assert.Contains("v1.37.4", text.Text);
            Find<Button>(dialog, "CloseInfo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        finally { window.Close(); }
    }
}
