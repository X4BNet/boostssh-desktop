using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed class LauncherFitTests
{
    [AvaloniaTheory]
    [InlineData("ml", false)]
    [InlineData("hy", true)]
    [InlineData("ar", true)]
    [InlineData("ru", false)]
    [InlineData("el", true)]
    public void ReflowKeepsHintsAndActionsVisible(string tag, bool dark)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(tag);
            using var desktop = new WindowTests.Desktop();
            desktop.App.Configure(desktop.App.Options with { Dark = dark });
            var window = desktop.Main;
            var rtl = CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;
            Assert.Equal(rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, window.FlowDirection);
            T Find<T>(string id) where T : Control => window.GetVisualDescendants().OfType<T>()
                .Single(c => AutomationProperties.GetAutomationId(c) == id);
            Rect Bounds(Control control)
            {
                var center = control.TranslatePoint(new Rect(control.Bounds.Size).Center, window)!.Value;
                return new Rect(center.X - control.Bounds.Width / 2, center.Y - control.Bounds.Height / 2,
                    control.Bounds.Width, control.Bounds.Height);
            }

            var host = Find<TextBox>("Host");
            Assert.Equal(FlowDirection.LeftToRight, host.FlowDirection);
            window.Height = window.MinHeight;
            foreach (double width in new[] { window.MinWidth, 1100, window.MinWidth })
            {
                window.Width = width;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();

                var brand = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "BoostSSH");
                Assert.False(Bounds(brand).Intersects(Bounds(Find<Button>("Sync"))));
                foreach (var field in new[] { host, Find<TextBox>("Search") })
                {
                    var hint = field.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                        t.IsEffectivelyVisible && t.Text == field.PlaceholderText);
                    Assert.True(hint.TextLayout.Width <= field.Bounds.Width - field.Padding.Left - field.Padding.Right
                        - field.BorderThickness.Left - field.BorderThickness.Right + 1, $"{tag}: {hint.Text}");
                    Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(field)));
                }
                Assert.False(Bounds(host).Intersects(Bounds(Find<Button>("Connect"))));
                Assert.False(Bounds(Find<ListBox>("Connections")).Intersects(Bounds(Find<Button>("Edit"))));
            }

            var sort = Find<ComboBox>("Sort");
            sort.SelectedIndex = 1;
            Find<TextBox>("Search").Text = "test";
            Find<Button>("Sync").IsVisible = false;
            Find<Button>("CancelSignIn").IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var choice = sort.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.IsEffectivelyVisible && t.Text == (string)sort.SelectedItem!);
            Assert.DoesNotContain(choice.TextLayout.TextLines, l => l.HasOverflowed || l.HasCollapsed);
            Assert.Equal(Bounds(Find<TextBox>("Search")).Center.Y, Bounds(Find<Button>("ClearSearch")).Center.Y, 1);
            foreach (string action in new[] { "CancelSignIn", "Settings", "Logs", "ClearSearch" })
            {
                var rect = Bounds(Find<Button>(action));
                Assert.InRange(rect.Left, 0, window.ClientSize.Width - rect.Width);
            }
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
