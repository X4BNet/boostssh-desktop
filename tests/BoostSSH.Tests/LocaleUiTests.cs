using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoostSSH.Tests;

public sealed partial class LocaleUiTests
{
    private static string Env(string key) => Environment.GetEnvironmentVariable("BOOSTSSH_UI_" + key)
        ?? throw new InvalidOperationException("Use scripts/test_localized_ui.py to run the localized UI matrix.");
    public static bool Requested => Environment.GetEnvironmentVariable("BOOSTSSH_UI_TAGS") != null;
    private readonly HashSet<string> observed = [];
    private readonly HashSet<string> issues = [];
    private string locale = "", screen = "";
    private int actions, labels, screenshots;
    private StreamWriter log = null!;
    private static readonly string[] MainInventory = ["launcher", "launcher-small", "launcher-search", "launcher-signin",
        "launcher-error", "launcher-local", "tray", "kube-empty", "kube-profile", "kube-logs",
        "kube-history", "kube-error", "kube-confirm", "kube-client-missing", "kube-results", "kube-info",
        "kube-overview", "kube-resources", "kube-history-view", "kube-install-windows", "kube-install-ubuntu",
        "kube-install-linux", "kube-install-macos", "kube-install-ready"];

    [AvaloniaFact(Skip = "Run in the build-only locale matrix", SkipUnless = nameof(Requested))]
    public async Task LocalizedScreens()
    {
        var before = CultureInfo.CurrentUICulture;
        var theme = Application.Current!.RequestedThemeVariant;
        var clock = Stopwatch.StartNew();
        var inventory = MainInventory.Concat(DialogInventory).Concat(SessionInventory).Concat(AssistantInventory).Order().ToArray();
        using var output = new StreamWriter(Path.Combine(Env("OUT"), "results.jsonl")) { AutoFlush = true };
        log = output;
        try
        {
            foreach (string tag in Env("TAGS").Split(','))
            {
                long start = clock.ElapsedMilliseconds;
                locale = tag;
                screen = "setup";
                observed.Clear();
                actions = labels = 0;
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(tag);
                int active = CheckCatalog(tag);
                try
                {
                    using (var assistant = new WindowTests.Desktop()) await AssistantScreens(assistant);
                    using var desktop = new WindowTests.Desktop();
                    LauncherScreens(desktop);
                    KubernetesScreens();
                    await DialogScreens(desktop);
                    await SessionScreens(desktop);
                    Assert.Equal(inventory, observed.Order().ToArray());
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"{locale} after {screen}", ex);
                }
                output.WriteLine(JsonSerializer.Serialize(new { tag, active, screens = observed.Order(), labels, actions,
                    elapsedMs = clock.ElapsedMilliseconds - start }));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
            Application.Current.RequestedThemeVariant = theme;
        }
        Assert.True(issues.Count == 0, $"{issues.Count} distinct issues. See results.jsonl.\n" +
            string.Join("\n", issues.Take(15)));
    }

    private static int CheckCatalog(string tag)
    {
        if (tag == "en") return 0;
        var path = Path.Combine(Env("CATALOG"), "active", tag + ".json");
        if (!File.Exists(path)) return 0;
        using var catalog = JsonDocument.Parse(File.ReadAllText(path));
        int entries = 0;
        foreach (var pair in catalog.RootElement.EnumerateObject())
        {
            Assert.Equal(pair.Value.GetString(), Strings.Get(pair.Name));
            entries++;
        }
        return entries;
    }

    private void LauncherScreens(WindowTests.Desktop desktop)
    {
        var main = desktop.Main;
        T Find<T>(string id) where T : Control => main.GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetAutomationId(c) == id);
        var host = Find<TextBox>("Host");
        var search = Find<TextBox>("Search");
        Assert.Equal(Strings.Get("Settings"), AutomationProperties.GetName(Find<Button>("Settings")));
        Assert.Equal(Strings.Get("Connect"), Find<Button>("Connect").Content);
        Assert.Equal(FlowDirection.LeftToRight, host.FlowDirection);
        Observe("launcher", main);
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        main.RequestedThemeVariant = ThemeVariant.Dark;
        Observe("launcher-small", main);
        var brand = main.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "BoostSSH");
        Assert.False(RelativeBounds(brand, main).Intersects(RelativeBounds(Find<Button>("Sync"), main)));
        host.Focus();
        main.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
        main.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.False(host.IsFocused);
        Assert.NotNull(main.FocusManager!.GetFocusedElement());
        search.Text = "staging.example";
        Observe("launcher-search", main);
        // Model the in-progress state without initiating an external sign-in.
        var sync = Find<Button>("Sync");
        var cancel = Find<Button>("CancelSignIn");
        var sort = Find<ComboBox>("Sort");
        sort.SelectedIndex = 1;
        sync.IsVisible = false;
        cancel.IsVisible = true;
        Observe("launcher-signin", main);
        Assert.False(RelativeBounds(brand, main).Intersects(RelativeBounds(cancel, main)));
        cancel.IsVisible = false;
        sync.IsVisible = true;
        sort.SelectedIndex = 0;
        var clear = Find<Button>("ClearSearch");
        clear.Focus();
        main.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        main.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        PumpLayout();
        Assert.True(string.IsNullOrEmpty(search.Text) && search.IsFocused);
        host.Text = "sam@build.example:70000";
        PumpLayout();
        Find<Button>("Connect").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Observe("launcher-error", main);
        Assert.True(Find<TextBlock>("QuickError").IsEffectivelyVisible);
        host.Text = "";
        var protocol = Find<ComboBox>("Protocol");
        protocol.SelectedIndex = 2;
        Observe("launcher-local", main);
        protocol.SelectedIndex = 0;
        main.RequestedThemeVariant = ThemeVariant.Default;
        main.Width = 640;
        main.Height = 592;
        PumpLayout();
        // The OS draws the tray menu. Check the model without creating a tray icon.
        var tray = desktop.App.AgentTrayMenu().Items.OfType<NativeMenuItem>().ToArray();
        Assert.Equal(3, tray.Length);
        Assert.All(tray, item => Assert.False(string.IsNullOrWhiteSpace(item.Header)));
        Assert.Equal(Strings.Get("Exit BoostSSH"), tray[^1].Header);
        observed.Add("tray");
    }

    private static void PumpLayout()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Rect RelativeBounds(Control child, Visual root) =>
        new Rect(child.Bounds.Size).TransformToAABB(child.TransformToVisual(root)!.Value);

    private void Observe(string id, Control root)
    {
        screen = id;
        Assert.True(observed.Add(id), $"Duplicate fixture {id}");
        PumpLayout();
        Assert.True(root.IsEffectivelyVisible && root.Bounds.Width > 0 && root.Bounds.Height > 0, id);
        if (root is Window window)
            Assert.Equal(CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft ?
                FlowDirection.RightToLeft : FlowDirection.LeftToRight, window.FlowDirection);
        int before = actions + labels;
        var buttons = new List<(Control Control, Rect Bounds)>();
        foreach (var c in root.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            if (c is TextBlock text && !string.IsNullOrWhiteSpace(text.Text)) InspectText(text);
            if (c is not (Button or TextBox or ComboBox or MenuItem or ListBox or TabItem)) continue;
            // Template internals such as scrollbar arrows belong to the parent peer.
            if (c.TemplatedParent != null && string.IsNullOrEmpty(AutomationProperties.GetAutomationId(c))) continue;
            if (c is MenuItem { Header: null }) continue;
            actions++;
            var peer = ControlAutomationPeer.CreatePeerForElement(c);
            if (peer == null || string.IsNullOrWhiteSpace(peer.GetName())) Problem(c, "missing accessible name");
            else
            {
                if (peer.IsEnabled() != c.IsEffectivelyEnabled) Problem(c, "incorrect enabled state");
                if (peer.GetAutomationControlType() == AutomationControlType.Custom) Problem(c, "missing role");
                if (c is TabItem { Header: string title } && peer.GetName() != title)
                    Problem(c, "tab name differs from its header");
                if (c is CheckBox check && (peer is not IToggleProvider toggle
                    || (toggle.ToggleState == ToggleState.On) != (check.IsChecked == true)))
                    Problem(c, "incorrect checked state");
                if (c is TextBox box && (peer is not IValueProvider value || value.IsReadOnly != box.IsReadOnly))
                    Problem(c, "incorrect read-only state");
            }
            if (c.Bounds.Width < 1 || c.Bounds.Height < 1) Problem(c, "empty hit area");
            if (c is Button or TextBox or ComboBox)
            {
                var area = RelativeBounds(c, root);
                foreach (var parent in c.GetVisualAncestors().OfType<Control>())
                {
                    if (parent.ClipToBounds) area = area.Intersect(RelativeBounds(parent, root));
                    if (parent == root) break;
                }
                if (area.Width <= 0 || area.Height <= 0) continue;
                foreach (var other in buttons)
                {
                    var overlap = area.Intersect(other.Bounds);
                    if (overlap.Width > 2 && overlap.Height > 2 && !other.Control.IsVisualAncestorOf(c))
                        Problem(c, $"overlaps {Id(other.Control)}");
                }
                buttons.Add((c, area));
            }
        }
        Assert.True(actions + labels > before, $"No controls observed on {id}");
    }

    private static string Id(Control c) => AutomationProperties.GetAutomationId(c)
        ?? c.Name ?? c.GetType().Name;

    private void InspectText(TextBlock text)
    {
        labels++;
        var layout = text.TextLayout;
        var owner = text.GetVisualAncestors().OfType<Control>().FirstOrDefault(c =>
            c is Button or MenuItem or TextBox or ComboBox || AutomationProperties.GetAutomationId(c) != null);
        var target = owner ?? text;
        bool collapsed = layout.TextLines.Any(line => line.HasCollapsed);
        if (collapsed && text.TextTrimming != TextTrimming.None && (ToolTip.GetTip(text)?.ToString() == text.Text
            || AutomationProperties.GetName(target)?.Contains(text.Text!, StringComparison.Ordinal) == true)) return;
        var width = text.Bounds.Width - text.Padding.Left - text.Padding.Right;
        var height = text.Bounds.Height - text.Padding.Top - text.Padding.Bottom;
        if (collapsed || layout.TextLines.Any(line => line.HasOverflowed)
            || layout.Width > width + 1.5 || layout.Height > height + 1.5)
            Problem(target, $"text {layout.Width:F0}×{layout.Height:F0} in {width:F0}×{height:F0}");
        // Placeholder presenters can exceed their TextBox without an overflow flag.
        if (owner is TextBox field && layout.Width > field.Bounds.Width - field.Padding.Left - field.Padding.Right + 1)
            Problem(field, "clipped placeholder");
        foreach (var ancestor in text.GetVisualAncestors().OfType<Control>())
        {
            if (ancestor is ScrollContentPresenter) break;
            if (!ancestor.ClipToBounds) continue;
            var area = RelativeBounds(text, ancestor);
            if (area.X < -2 || area.Y < -2 || area.Right > ancestor.Bounds.Width + 2
                || area.Bottom > ancestor.Bounds.Height + 2)
            {
                Problem(target, $"clipped by {Id(ancestor)}");
                break;
            }
        }
    }

    private void Problem(Control c, string reason)
    {
        string issue = $"{screen} {Id(c)} {reason}";
        bool first = issues.Add(issue);
        log.WriteLine(JsonSerializer.Serialize(new { tag = locale, screen, issue, width = c.Bounds.Width, height = c.Bounds.Height }));
        if (first && screenshots < 8 && TopLevel.GetTopLevel(c) is Window window)
        {
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(Env("OUT"), $"{locale}-{++screenshots}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
    }
}
