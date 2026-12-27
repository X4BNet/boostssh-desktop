using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace BoostSSH;

internal static class Ui
{
    internal static FlowDirection Direction => System.Globalization.CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
            ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    internal static readonly FontFamily Monospace = new("Cascadia Mono, Consolas, DejaVu Sans Mono");

    // Android permits an empty nickname. Give the row and tab a readable
    // label without writing a replacement nickname into the synced record.
    public static string DisplayName(this Sync.SyncedConnection profile) =>
        string.IsNullOrWhiteSpace(profile.Name) ? profile.Host : profile.Name;

    public static T Id<T>(this T control, string name) where T : Control
    {
        AutomationProperties.SetAutomationId(control, name);
        return control;
    }

    public static Button Action(string caption, string id, Action click, bool accent = false)
    {
        var button = new Button { Content = caption,
            HorizontalContentAlignment = HorizontalAlignment.Center }.Id(id);
        if (accent) button.Classes.Add("accent");
        button.Click += (_, _) => click();
        return button;
    }

    // The style guide's 24-unit line icons use the control's current text color.
    // Keep an accessible name on the button even when the content becomes a panel.
    public static Button Decorate(Button button, string name)
    {
        string data = name switch
        {
            "sync" => "M20 10a8 8 0 0 0-14-4L3 9m0-5v5h5m-4 5a8 8 0 0 0 14 4l3-3m0 5v-5h-5",
            "settings" => "M3 7h8m5 0h5M3 17h3m5 0h10M11 7a2.5 2.5 0 1 0 5 0a2.5 2.5 0 1 0-5 0M6 17a2.5 2.5 0 1 0 5 0a2.5 2.5 0 1 0-5 0",
            "logs" => "M4 3h16v18H4zM8 8h8m-8 4h8m-8 4h5",
            "add" or "plus" => "M4 12h16M12 4v16",
            "close" => "M5 5l14 14M19 5L5 19",
            "more" => "M3 12h2m6 0h2m6 0h2",
            _ => throw new ArgumentException("Unknown icon.", nameof(name))
        };
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), StrokeThickness = name == "more" ? 3 : 1.7,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
        };
        path.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, button.GetObservable(Button.ForegroundProperty));
        var icon = new Viewbox
        {
            Width = 17, Height = 17, IsHitTestVisible = false,
            Child = new Canvas { Width = 24, Height = 24, Children = { path } }
        };
        var caption = (string)button.Content!;
        AutomationProperties.SetName(button, caption);
        var text = Label(caption);
        var row = name == "more" ? Row(text, icon) : Row(icon, text);
        row.Spacing = 6;
        button.Content = row;
        return button;
    }

    public static TextBlock Label(string text, double size = 14, bool bold = false) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center };

    public static Border UiDivider() => new Border
    {
        Height = 1, Margin = new Thickness(0, 6, 0, 6),
        [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Rule")
    };

    public static TextBlock Section(string title)
    {
        var heading = Label(title, 15, true);
        heading.Classes.Add("header");
        return heading;
    }

    public static WrapPanel Actions(params Control[] controls)
    {
        var panel = new WrapPanel
        {
            ItemSpacing = 8, LineSpacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0)
        };
        foreach (var item in controls) panel.Children.Add(item);
        return panel;
    }

    public static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var item in controls) row.Children.Add(item);
        return row;
    }

    public static Grid Across(Control left, Control right, string widths = "*,Auto")
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), ColumnSpacing = 10 };
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    public static TextBox Field(string hint, string id, string? text = null, bool secret = false)
    {
        var field = new TextBox { PlaceholderText = hint, Text = text, PasswordChar = secret ? '●' : '\0',
            HorizontalAlignment = HorizontalAlignment.Stretch }.Id(id);
        if (hint.Length > 0) AutomationProperties.SetName(field, hint);
        return field;
    }

    public static CheckBox Check(string label, string id, bool value)
    {
        var check = new CheckBox { Content = Label(label), IsChecked = value }.Id(id);
        AutomationProperties.SetName(check, label);
        return check;
    }

    // Forms and prompts keep their intended width. Views with long text or
    // filenames can opt into resizing. SizeToContent still tracks dynamic fields
    // and the scroll viewer keeps actions accessible on smaller displays.
    public static Window Panel(string title, out StackPanel body, double width = 455, bool resizable = false)
    {
        body = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        return new Window { FlowDirection = Direction, Title = title, Width = width, MaxHeight = 690, MinWidth = 320,
            CanResize = resizable, CanMaximize = resizable, CanMinimize = false,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = body }, ShowInTaskbar = false };
    }

    // Cancellation belongs to this dialog only. Never dismiss a later prompt
    // for the same owner when a client disappears during review.
    internal static async Task<T> ShowModal<T>(Window dialog, Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        var result = await dialog.ShowDialog<T>(owner);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    public static Task<string?> Choose(Window owner, string title, string message, params string[] choices) =>
        Choose(owner, title, message, CancellationToken.None, choices);

    public static Task<string?> Choose(Window owner, string title, string message, CancellationToken ct, params string[] choices)
    {
        var dialog = Panel(Strings.Get(title), out var body);
        body.Children.Add(Label(message));
        var row = Actions();
        bool destructive = choices[0] is "Disconnect" or "Delete" or "Remove" or "Exit" or "Leave";
        foreach (var choice in choices)
        {
            var button = Action(Strings.Get(choice), choice.Replace(" ", ""), () => dialog.Close(choice),
                choice == choices[0] && !destructive);
            if (destructive && choice == choices[0]) button.Classes.Add("danger");
            if (choice == "Cancel")
            {
                button.IsCancel = true;
                if (destructive) dialog.Opened += (_, _) => button.Focus();
            }
            row.Children.Add(button);
        }
        body.Children.Add(row);
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        return ShowModal<string?>(dialog, owner, ct);
    }

    private static TextBlock TechnicalLabel(string text, bool bold = false)
    {
        var label = Label(text, bold: bold);
        label.FlowDirection = FlowDirection.LeftToRight;
        return label;
    }

    public static Task<string?> ReviewHost(Window owner, string host, int port, string algorithm,
        string fingerprint, bool changed)
    {
        var dialog = Panel(changed ? "Connection blocked" : "Verify host key", out var body, 520);
        var heading = Section(changed ? "The saved host key has changed" : "Check the server fingerprint");
        if (changed) heading.Classes.Add("danger");
        body.Children.Add(heading);
        body.Children.Add(Label(changed
            ? "BoostSSH stopped this connection. Confirm the new key with the server administrator before updating the saved key."
            : "Compare this fingerprint with one from the server administrator before connecting."));
        body.Children.Add(UiDivider());
        body.Children.Add(Across(Label(Strings.Get("Host")), TechnicalLabel(host, true).Id("TrustHost"), "94,*"));
        body.Children.Add(Across(Label(Strings.Get("Port")), TechnicalLabel(port.ToString()).Id("TrustPort"), "94,*"));
        body.Children.Add(Across(Label("Algorithm"), TechnicalLabel(algorithm).Id("TrustAlgorithm"), "94,*"));
        body.Children.Add(Label("Fingerprint", 13, true));
        var value = Field("Fingerprint", "Fingerprint", fingerprint);
        value.FlowDirection = FlowDirection.LeftToRight;
        value.IsReadOnly = true;
        value.FontFamily = Monospace;
        value.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(value);
        var cancel = Action(changed ? "OK" : Strings.Get("Cancel"), changed ? "OK" : "Cancel", dialog.Close);
        cancel.IsCancel = true;
        body.Children.Add(changed ? Actions(cancel) : Actions(
            Action("Trust and save", "Save", () => dialog.Close("Save"), true),
            Action("Connect once", "Once", () => dialog.Close("Once")), cancel));
        dialog.Opened += (_, _) => cancel.Focus();
        return dialog.ShowDialog<string?>(owner);
    }

    public static Task<string?> Ask(Window owner, string title, string label, bool secret = false, string? initial = null,
        CancellationToken ct = default)
    {
        var dialog = Panel(title, out var body);
        var field = Field("", "Response", initial, secret);
        AutomationProperties.SetName(field, label);
        body.Children.Add(Label(label));
        body.Children.Add(field);
        var ok = Action(Strings.Get("Continue"), "Continue", () => dialog.Close(field.Text ?? ""), true);
        ok.IsDefault = true;
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        body.Children.Add(Actions(ok, cancel));
        dialog.Opened += (_, _) => field.Focus();
        return ShowModal<string?>(dialog, owner, ct);
    }

    public static async Task Warn(Window owner, string message)
    {
        if (owner.IsVisible) await Choose(owner, "BoostSSH", message, "OK");
    }
}
