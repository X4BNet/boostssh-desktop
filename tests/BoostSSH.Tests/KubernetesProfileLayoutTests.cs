using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoostSSH.Kubernetes;

namespace BoostSSH.Tests;

public sealed class KubernetesProfileLayoutTests
{
    private sealed class Profiles : IKubeProfiles
    {
        private readonly KubeProfileView profile = new(Guid.NewGuid(), "local",
            [new("local", "default", "https://cluster.example.invalid")], "local", "default", Release.Auto);
        public KubeProfileView[] List() => [profile];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => [profile];
        public KubeProfileView[] Remove(Guid id) => [];
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();
        public void Close() { }
    }

    [AvaloniaTheory]
    [InlineData(900, false)]
    [InlineData(900, true)]
    [InlineData(600, false)]
    [InlineData(600, true)]
    public void ProfileNameIconAndActionButtonsAlignWithTheRealArtwork(int width, bool dark)
    {
        var window = new KubernetesWindow(new Profiles(),
            icon: _ => ConnectionIconPicker.Preview(new("", ""), true),
            editIcon: (_, _, _, _) => Task.CompletedTask)
        { Width = width, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
                .Single(c => AutomationProperties.GetAutomationId(c) == "Kube." + id);
            Rect Bounds(Control value) => new(value.TranslatePoint(new Point(), window)!.Value, value.Bounds.Size);
            void Aligned(Control first, Control second)
            {
                var a = Bounds(first);
                var b = Bounds(second);
                Assert.InRange(Math.Abs(a.Top - b.Top), 0, 0.5);
                Assert.InRange(Math.Abs(a.Bottom - b.Bottom), 0, 0.5);
            }
            var selector = Find<ComboBox>("Profiles");
            var name = selector.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == "local");
            var icon = selector.GetVisualDescendants().OfType<Control>().Single(c =>
                c.IsEffectivelyVisible && AutomationProperties.GetAutomationId(c) == "ConnectionIconPreview");
            var output = Environment.GetEnvironmentVariable("BOOSTSSH_PROFILE_LAYOUT_OUTPUT");
            if (output != null)
            {
                Directory.CreateDirectory(output);
                using var frame = window.CaptureRenderedFrame();
                frame?.Save(Path.Combine(output, $"profile-{width}-{(dark ? "dark" : "light")}.png"), PngBitmapEncoderOptions.Default);
            }
            var textCenter = name.TranslatePoint(new Point(0, name.Padding.Top + name.TextLayout.Height / 2), window)!.Value.Y;
            Assert.InRange(Math.Abs(textCenter - Bounds(icon).Center.Y), 0, 0.5);
            Aligned(selector, Find<Button>("Icon"));
            Aligned(Find<Button>("Import"), Find<Button>("Remove"));
            if (width >= 760) Aligned(selector, Find<Button>("Import"));
            else Assert.True(Bounds(Find<Button>("Import")).Top > Bounds(selector).Bottom);
        }
        finally { window.Close(); }
    }
}
