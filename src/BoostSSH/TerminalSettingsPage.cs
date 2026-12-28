using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BoostSSH.Terminal;
using BoostSSH.TerminalView;
using static BoostSSH.Ui;

namespace BoostSSH;

internal sealed class TerminalSettingsPage : IDisposable
{
    private readonly TerminalPreferences original;
    private readonly ComboBox scheme, font, type, backspace, bell;
    private readonly CheckBox utf8;
    private readonly NumericUpDown size, margin;
    private readonly TerminalEngine engine = new(48, 7);
    private readonly TerminalControl preview = new() { Height = 218, Focusable = false, IsHitTestVisible = false };
    internal StackPanel Body { get; } = new() { Spacing = 12 };
    internal TerminalPreferences Original => original;

    internal TerminalSettingsPage(TerminalPreferences current, Window owner)
    {
        original = current;
        static ComboBox Pick(IEnumerable<string> items, int selected, string id, string name)
        {
            var field = new ComboBox { ItemsSource = items.ToArray(), SelectedIndex = selected,
                HorizontalAlignment = HorizontalAlignment.Stretch }.Id(id);
            AutomationProperties.SetName(field, Strings.Get(name));
            return field;
        }
        scheme = Pick(TerminalCatalog.Schemes.Select(s => Strings.Get(s.Name)),
            TerminalCatalog.Schemes.ToList().FindIndex(s => s.Id == current.Theme), "TerminalTheme", "Color scheme");
        font = Pick(TerminalPreferences.Fonts.Select(f => Strings.Get(f.Name)),
            TerminalPreferences.Fonts.ToList().FindIndex(f => f.Value == current.Font), "TerminalFont", "Font");
        type = Pick(TerminalCatalog.Types, TerminalCatalog.Types.ToList().IndexOf(current.Type), "TerminalType", "SSH terminal type");
        backspace = Pick(["DEL (127)", "BS (8)"], current.Backspace == 8 ? 1 : 0, "TerminalBackspace", "Backspace");
        bell = Pick([Strings.Get("Off"), Strings.Get("Sound"), Strings.Get("Visual flash")], current.Bell, "TerminalBell", "Bell");
        font.FlowDirection = type.FlowDirection = backspace.FlowDirection = FlowDirection.LeftToRight;
        preview.FlowDirection = FlowDirection.LeftToRight;
        utf8 = Check("Use UTF-8 text encoding", "TerminalUtf8", current.Utf8);
        ToolTip.SetTip(utf8, "Turn off for legacy ISO-8859-1 text. Applies to new connections.");
        size = new NumericUpDown { Minimum = 8, Maximum = 42, Value = (decimal)current.Size, Width = 135 }.Id("TerminalFontSize");
        margin = new NumericUpDown { Minimum = 0, Maximum = 100, Value = current.Margin, Width = 135 }.Id("TerminalMargin");
        size.FlowDirection = margin.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetName(size, Strings.Get("Terminal font size"));
        AutomationProperties.SetName(margin, Strings.Get("Margins"));
        ToolTip.SetTip(margin, "Extra space around the terminal text, in pixels.");
        var appearance = new StackPanel { Spacing = 12, Children =
        {
            Labeled(Strings.Get("Color scheme"), scheme), Labeled(Strings.Get("Font"), font),
            Across(Label(Strings.Get("Font size")), size), Across(Label(Strings.Get("Margins")), margin)
        }};
        preview.Id("TerminalPreview");
        AutomationProperties.SetName(preview, Strings.Get("Terminal preview"));
        var sample = new StackPanel { Spacing = 8, Children =
        {
            Label(Strings.Get("Preview"), 13, true), new Border
            {
                Child = preview, CornerRadius = new CornerRadius(5), ClipToBounds = true,
                BorderThickness = new Thickness(1), [!Border.BorderBrushProperty] =
                    new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Rule")
            }
        }};
        Body.Children.Add(Section(Strings.Get("Appearance")));
        Body.Children.Add(ResponsivePair(appearance, sample, "320,*"));
        Body.Children.Add(UiDivider());
        Body.Children.Add(Section(Strings.Get("Input & feedback")));
        Body.Children.Add(ResponsivePair(Labeled(Strings.Get("Terminal type"), type), utf8, "*,*"));
        Body.Children.Add(ResponsivePair(Labeled(Strings.Get("Backspace"), backspace),
            Labeled(Strings.Get("Bell"), bell), "*,*"));
        var hint = Label("Terminal type is sent to new SSH connections. Text encoding applies to new SSH and Telnet connections. Appearance changes apply to open terminals using these settings.", 13);
        hint.Classes.Add("muted");
        Body.Children.Add(hint);
        var licenses = Action("Font licenses", "TerminalFontLicenses", () => ShowLicenses(owner));
        licenses.HorizontalAlignment = HorizontalAlignment.Left;
        Body.Children.Add(licenses);
        preview.ResizeRequested += (columns, rows) => { engine.Resize(columns, rows); preview.Snapshot = engine.Snapshot(); };
        engine.Feed("\e[1mBoostSSH terminal preview\e[0m\r\n\r\nuser@server:~$ ls\r\n\e[34mprojects/\e[0m  \e[32mnotes.txt\e[0m\r\n\e[33mReady to connect.\e[0m\r\nuser@server:~$ "u8);
        scheme.SelectionChanged += (_, _) => Refresh();
        font.SelectionChanged += (_, _) => Refresh();
        size.ValueChanged += (_, _) => Refresh();
        margin.ValueChanged += (_, _) => Refresh();
        Refresh();
    }

    internal TerminalPreferences Draft => original with
    {
        Theme = TerminalCatalog.Schemes[Math.Max(0, scheme.SelectedIndex)].Id,
        Font = TerminalPreferences.Fonts[Math.Max(0, font.SelectedIndex)].Value,
        Size = (double)(size.Value ?? 15), Margin = (int)(margin.Value ?? 0),
        Type = TerminalCatalog.Types[Math.Max(0, type.SelectedIndex)], Utf8 = utf8.IsChecked == true,
        Backspace = backspace.SelectedIndex == 1 ? 8 : 127, Bell = Math.Max(0, bell.SelectedIndex)
    };

    private static Grid Labeled(string caption, Control field)
    {
        var label = Label(caption);
        AutomationProperties.SetLabeledBy(field, label);
        return ResponsivePair(label, field, "96,*", 300);
    }

    private static Grid ResponsivePair(Control left, Control right, string columns, double breakpoint = 640)
    {
        var grid = Across(left, right, columns);
        bool? stacked = null;
        grid.SizeChanged += (_, _) =>
        {
            bool narrow = grid.Bounds.Width < breakpoint;
            if (stacked == narrow) return;
            stacked = narrow;
            grid.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : columns);
            grid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            grid.RowSpacing = narrow ? 12 : 0;
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
        };
        return grid;
    }

    private void Refresh()
    {
        var draft = Draft;
        engine.SetTheme(draft.Theme);
        preview.FontFamily = draft.SelectedFont.Typeface;
        preview.FontSize = draft.Size;
        preview.TerminalMargin = draft.Margin;
        preview.CursorColor = TerminalCatalog.Scheme(draft.Theme).Foreground;
        preview.Snapshot = engine.Snapshot();
    }
    private static async void ShowLicenses(Window owner)
    {
        var dialog = Panel("Terminal font licenses", out var body, 680, resizable: true);
        using var text = new StreamReader(typeof(TerminalSettingsPage).Assembly.GetManifestResourceStream(
            "BoostSSH.Fonts.TerminalLicense")!);
        var notice = Label(text.ReadToEnd(), 13);
        notice.FlowDirection = FlowDirection.LeftToRight;
        body.Children.Add(notice);
        var close = Action(Strings.Get("Close"), "CloseLicense", dialog.Close);
        close.IsCancel = true;
        body.Children.Add(Actions(close));
        await dialog.ShowDialog(owner);
    }
    public void Dispose() => engine.Dispose();
}
