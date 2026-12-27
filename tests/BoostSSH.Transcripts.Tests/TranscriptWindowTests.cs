using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

[assembly: AvaloniaTestApplication(typeof(BoostSSH.Transcripts.Tests.TranscriptApp))]

namespace BoostSSH.Transcripts.Tests;

public sealed class TranscriptApp : Application
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TranscriptApp>().UseHeadless(new());
}

public sealed class TranscriptWindowTests
{
    [AvaloniaFact]
    public async Task ClosingLogsWaitsForPendingWorkToReleaseItsResources()
    {
        using var folder = new Folder();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource<HttpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Window();
        owner.Show();
        try
        {
            var showing = TranscriptWindow.OpenAsync(owner, folder.Root, () =>
            {
                started.TrySetResult();
                return released.Task;
            });
            var logs = Assert.IsType<TranscriptWindow>(Assert.Single(owner.OwnedWindows));
            await logs.Pending;
            var restore = logs.GetVisualDescendants().OfType<Button>().Single(button =>
                AutomationProperties.GetAutomationId(button) == "Transcripts.Restore");
            restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            logs.Close();
            Assert.False(showing.IsCompleted);
            released.SetResult(http);
            await showing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(logs.Pending.IsCompleted);
        }
        finally
        {
            released.TrySetResult(http);
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DamagedRecordingCanBeRemovedWithoutHidingHealthySessions(int part)
    {
        using var folder = new Folder();
        using var db = folder.Open();
        db.Configure(true, 30, false, "");
        using (var writer = TranscriptWriter.Open(folder.Root, "healthy", "")!) writer.Append("preserved"u8);
        using (var writer = TranscriptWriter.Open(folder.Root, "damaged", "")!) writer.Append("other"u8);
        Guid damaged = Assert.Single(db.List("damaged")).Id;
        folder.Sql($"UPDATE parts SET packet=x'00' WHERE session='{damaged}' AND number={part}");

        var window = new TranscriptWindow(folder.Root, () => throw new InvalidOperationException());
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Transcripts." + id);
        window.Show();
        try
        {
            await window.Pending;
            var sessions = Find<ListBox>("Sessions");
            Assert.Equal(2, sessions.ItemCount);
            sessions.SelectedItem = sessions.Items.OfType<Recording>().Single(r => r.Id == damaged);
            await window.Pending;
            Assert.Contains("danger", Find<TextBlock>("Status").Classes);
            Assert.Empty(Find<TextBox>("Output").Text!);
            Assert.False(Find<Button>("Upload").IsEnabled);
            Assert.Single(db.List("preserved"));
            var delete = Find<Button>("Delete");
            Assert.True(delete.IsEnabled);
            for (int i = 0; i < 2; i++)
            {
                delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await window.Pending;
            }
            Assert.Single(db.List());
            Assert.Contains("preserved", Find<TextBox>("Output").Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task UnavailableStorageShowsSafeErrorAndLeavesCloseReachable()
    {
        using var folder = new Folder();
        var blockedPath = Path.Combine(folder.Root, "private-file");
        Directory.CreateDirectory(folder.Root);
        File.WriteAllText(blockedPath, "");
        var window = new TranscriptWindow(blockedPath);
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Transcripts." + id);
        window.Show();
        await window.Pending;
        Assert.Equal("Could not load transcripts", Find<TextBlock>("Empty").Text);
        var status = Find<TextBlock>("Status");
        Assert.Contains("danger", status.Classes);
        Assert.DoesNotContain(blockedPath, status.Text);
        Assert.False(Find<Button>("Delete").IsEnabled);
        Assert.False(Find<Button>("Upload").IsVisible);
        Assert.True(Find<Button>("Close").IsEffectivelyEnabled);
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task ViewerAppliesPreferencesSearchesPagesAndConfirmsDeletionAndUpload()
    {
        using var folder = new Folder();
        using var fake = new FakeDrive();
        using var http = new HttpClient(fake);
        var window = new TranscriptWindow(folder.Root, () => Task.FromResult(http));
        T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == "Transcripts." + id);
        async Task Click(string name)
        {
            var button = Find<Button>(name);
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Pending;
        }
        string Status() => Find<TextBlock>("Status").Text!;
        string Output() => Find<TextBox>("Output").Text!;
        window.Show();
        await window.Pending;
        Assert.Equal("No transcripts yet", Find<TextBlock>("Empty").Text);
        Assert.Equal("Recording off", Find<TextBlock>("Recording").Text);
        Assert.False(Find<Button>("Delete").IsEnabled);
        Assert.False(Find<Button>("Upload").IsEnabled);
        Assert.False(Find<CheckBox>("Enabled").IsChecked);
        foreach (var invalid in new[] { "x", "0", "3651" })
        {
            Find<TextBox>("Days").Text = invalid;
            await Click("Apply");
            Assert.Contains("3650", Status());
            Assert.Contains("danger", Find<TextBlock>("Status").Classes);
        }
        Find<TextBox>("Days").Text = "10";
        Find<CheckBox>("Enabled").IsChecked = true;
        Find<CheckBox>("Encrypt").IsChecked = true;
        await Click("Apply");
        Assert.Contains("passphrase", Status());
        Find<CheckBox>("Encrypt").IsChecked = false;
        await Click("Apply");
        Assert.Contains("New SSH", Status());
        Assert.Equal("Recording on", Find<TextBlock>("Recording").Text);
        Assert.DoesNotContain("danger", Find<TextBlock>("Status").Classes);
        using (var writer = TranscriptWriter.Open(folder.Root, "test", "")!)
            writer.Append(Encoding.UTF8.GetBytes("first\n" + new string('\n',210) + "last"));
        await Click("Search");
        Assert.Contains("first", Output());
        Assert.DoesNotContain("last", Output());
        Assert.Equal("Page 1", Find<TextBlock>("Page").Text);
        await Click("Later");
        Assert.Equal("Page 2", Find<TextBlock>("Page").Text);
        Assert.Contains("last", Output());
        await Click("Earlier");
        Assert.Contains("first", Output());
        var filter = Find<TextBox>("Filter");
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F, KeyModifiers = KeyModifiers.Control });
        Assert.True(filter.IsFocused);
        filter.Text = "missing";
        filter.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await window.Pending;
        Assert.Equal("No matching transcripts", Find<TextBlock>("Empty").Text);
        Assert.Empty(Output());
        Assert.True(Find<Button>("Clear").IsVisible);
        await Click("Clear");
        Assert.False(Find<Button>("Clear").IsVisible);
        Assert.Contains("first", Output());
        filter.Text = "last";
        await Click("Search");
        Assert.Contains("last", Output());
        Assert.DoesNotContain("first", Output());
        await Click("Delete");
        Assert.True(Find<Button>("Cancel").IsFocused);
        await Click("Upload");
        Assert.Equal("Delete…", Find<Button>("Delete").Content);
        await Click("Cancel");
        Assert.False(Find<Button>("Cancel").IsVisible);
        await Click("Delete");
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Assert.True(window.IsVisible);
        Assert.False(Find<Button>("Cancel").IsVisible);
        Assert.Contains("last", Output());
        await Click("Upload");
        Assert.Empty(fake.Items);
        await Click("Upload");
        Assert.Contains("Transferred 2", Status());
        await Click("Delete");
        Assert.Contains("Drive copies", Status());
        await Click("Delete");
        Assert.Empty(Output());
        await Click("Restore");
        Assert.Contains("Transferred 2", Status());
        Assert.Contains("last", Output());
        Find<CheckBox>("Enabled").IsChecked = false;
        await Click("Apply");
        Assert.Contains("disabled", Status());
        await Click("Close");
        Assert.False(window.IsVisible);
    }
}
