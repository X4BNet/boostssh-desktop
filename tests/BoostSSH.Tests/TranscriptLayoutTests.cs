using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Transcripts;

namespace BoostSSH.Tests;

internal static class TranscriptTestActions
{
    internal static T FindTranscriptControl<T>(this TranscriptWindow logs, string id) where T : Control =>
        logs.GetVisualDescendants().OfType<T>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "Transcripts." + id);

    internal static async Task WaitForAction(this TranscriptWindow logs)
    {
        // Loading can perform several SQLite operations. Wait for the actual operation,
        // then verify its UI outcome, since the window handles storage errors itself.
        await logs.Pending.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(logs.FindTranscriptControl<Button>("Apply").IsEffectivelyEnabled);
        Assert.DoesNotContain("danger", logs.FindTranscriptControl<TextBlock>("Status").Classes);
    }
}

public sealed class TranscriptLayoutTests
{
    [AvaloniaFact]
    public async Task LogsKeepsActionsReachableAtMinimumSizeAndInBothThemes()
    {
        using var desktop = new WindowTests.Desktop();
        var closed = TranscriptWindow.OpenAsync(desktop.Main, desktop.Folder, () => throw new InvalidOperationException());
        var logs = Assert.IsType<TranscriptWindow>(Assert.Single(desktop.Main.OwnedWindows));
        T Find<T>(string id) where T : Control => logs.FindTranscriptControl<T>(id);
        async Task Click(string id)
        {
            var button = Find<Button>(id);
            Assert.True(button.IsEffectivelyEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await logs.WaitForAction();
        }
        void Review(string file, params string[] visible)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            foreach (var id in visible)
            {
                var control = Find<Control>(id);
                Assert.True(control.IsEffectivelyVisible, id);
                var point = control.TranslatePoint(default, logs)!.Value;
                Assert.True(point.X >= 0 && point.X + control.Bounds.Width <= logs.Bounds.Width, id);
                Assert.True(point.Y >= 0 && point.Y + control.Bounds.Height <= logs.Bounds.Height, id);
            }
            if (Environment.GetEnvironmentVariable("BOOSTSSH_REVIEW_LAYOUT") != "1") return;
            using var frame = logs.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"), PngBitmapEncoderOptions.Default);
        }
        try
        {
            await logs.WaitForAction();
            logs.RequestedThemeVariant = ThemeVariant.Light;
            Review("logs-empty", "Empty", "Apply", "Restore", "Close");
            Find<CheckBox>("Enabled").IsChecked = true;
            await Click("Apply");
            using (var writer = TranscriptWriter.Open(desktop.Folder, "build.example.test", "dev")!)
                writer.Append("Build successful.\n"u8);
            await Click("Search");
            Review("logs", "Output", "Sessions", "Upload", "Later", "Close");
            logs.RequestedThemeVariant = ThemeVariant.Dark;
            await Click("Delete");
            Review("logs-dark", "Output", "Cancel", "Delete", "Later", "Close");
            logs.Width = logs.MinWidth;
            logs.Height = logs.MinHeight;
            Review("logs-narrow", "Apply", "Restore", "Cancel", "Close");
            var scroll = Find<ScrollViewer>("Scroll");
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            Review("logs-narrow-end", "Delete", "Upload", "Later", "Cancel", "Close");
        }
        finally
        {
            logs.Close();
            await closed;
        }
    }
}
