using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using static BoostSSH.Ui;
using Shape = Avalonia.Controls.Shapes.Path;

namespace BoostSSH;

internal static class ConnectionIconPicker
{
    // Load the same reviewed 24-unit vector assets as Android. Only immutable
    // path descriptions are shared: Avalonia visual objects belong to one UI thread.
    private sealed record Layer(string Path, bool Filled, string Color, double Width);
    private static readonly Dictionary<string, Layer[]> Vectors = new();

    private static Layer[] Layers(string key)
    {
        if (Vectors.TryGetValue(key, out var paths)) return paths;
        string file = key == "kubernetes" ? "ic_kubernetes" : "ic_connection_" + key;
        using var source = typeof(ConnectionIconPicker).Assembly.GetManifestResourceStream($"BoostSSH.Icons.{file}.xml");
        XNamespace android = "http://schemas.android.com/apk/res/android";
        return Vectors[key] = XElement.Load(source!).Elements("path")
            .Select(p => new Layer((string)p.Attribute(android + "pathData")!,
                p.Attribute(android + "strokeColor") == null,
                (string)(p.Attribute(android + "strokeColor") ?? p.Attribute(android + "fillColor"))!,
                (double?)p.Attribute(android + "strokeWidth") ?? 0)).ToArray();
    }

    private static Control Glyph(string key, Button? button = null, IBrush? ink = null)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        foreach (var layer in Layers(key))
        {
            var path = new Shape
            {
                Data = Geometry.Parse(layer.Path), StrokeThickness = layer.Width,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round
            };
            var property = layer.Filled ? Shape.FillProperty : Shape.StrokeProperty;
            if (layer.Color.StartsWith('#')) path.SetValue(property, new SolidColorBrush(Color.Parse(layer.Color)));
            else if (ink != null) path.SetValue(property, ink);
            else if (button == null) path[!property] = new DynamicResourceExtension("Muted");
            else path.Bind(property, button.GetObservable(Button.ForegroundProperty));
            canvas.Children.Add(path);
        }
        return canvas;
    }

    private static string Caption(string symbol) => char.ToUpperInvariant(symbol[0]) + symbol[1..];

    // Render the entire sequence with the same embedded color font on Windows
    // 10 and 11. Keep the original Unicode text for accessibility and sync.
    internal static readonly FontFamily EmojiFont = new("avares://BoostSSH/Fonts#Noto Color Emoji");

    internal static Control Preview(ConnectionIcon icon, bool cluster = false,
        IBrush? ink = null, Avalonia.Media.Imaging.Bitmap? customImage = null)
    {
        string key = icon.Resolved(cluster);
        bool show = key != "none", badge = icon.Emoji.Length != 0;
        var slot = new Grid
        {
            Width = 30, Height = 30, IsVisible = show || badge, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        }.Id("ConnectionIconPreview");
        AutomationProperties.SetName(slot, ((show ? Caption(key) : "") + " " + icon.Emoji).Trim());
        if (show)
        {
            var symbol = key == "custom" ? ConnectionIconImage.Preview(icon.Symbol, customImage) : Glyph(key, ink: ink);
            if (badge)
            {
                // Give the two marks separate corners, leaving the badge
                // enough space to preserve small details on a terminal tab.
                if (symbol is Canvas) symbol = new Viewbox { Child = symbol };
                symbol.Width = symbol.Height = 18;
                symbol.HorizontalAlignment = HorizontalAlignment.Left;
                symbol.VerticalAlignment = VerticalAlignment.Top;
            }
            slot.Children.Add(symbol);
        }
        if (badge)
        {
            var emoji = new EmojiBadge(icon.Emoji, show ? 23 : 30);
            emoji.HorizontalAlignment = show ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            emoji.VerticalAlignment = show ? VerticalAlignment.Bottom : VerticalAlignment.Center;
            // Leave the spaces between the points of a star (and the edges
            // of any other badge) transparent on selected rows and dark tabs.
            slot.Children.Add(emoji);
        }
        return slot;
    }

    internal static Task<ConnectionIcon?> Open(Window owner, string title, string detail,
        ConnectionIcon initial, bool cluster = false, Func<Window, Task<string?>>? pickImage = null)
    {
        var dialog = Panel(Strings.Get("Connection icon"), out var body, 524);
        dialog.MinWidth = 462;
        body.Spacing = 8;
        body.Margin = new Thickness(20, 16);
        var preview = new Border();
        var name = Label(string.IsNullOrWhiteSpace(title) ? "New connection" : title, 15, true);
        var address = Label(detail, 13);
        address.FlowDirection = FlowDirection.LeftToRight;
        address.Classes.Add("muted");
        name.TextWrapping = address.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = address.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(name, name.Text);
        ToolTip.SetTip(address, detail);
        var reset = new Button { Content = Strings.Get("Reset") }.Id("ResetIcon");
        ToolTip.SetTip(reset, "Restore the default symbol and clear the emoji");
        body.Children.Add(Across(Across(preview, new StackPanel { Children = { name, address } }, "Auto,*"), reset));
        var selected = Section("").Id("SelectedSymbol");
        AutomationProperties.SetLiveSetting(selected, AutomationLiveSetting.Polite);
        body.Children.Add(selected);
        var symbols = new UniformGrid { Columns = 4 };
        body.Children.Add(symbols);
        var input = Field("Search by name or paste one emoji", "IconEmoji", initial.Emoji);
        AutomationProperties.SetName(input, "Search or enter an emoji");
        body.Children.Add(Section("Search or paste an emoji (optional)"));
        var clear = Action(Strings.Get("Clear"), "IconClear", () => input.Text = "");
        body.Children.Add(Across(input, clear));
        var history = new RecentConnectionEmoji(((App)Application.Current!).Store);
        var choices = new EmojiChoices(body, input, history.Get());
        string symbol = initial.Symbol;
        string emoji = initial.Emoji;
        bool loading = false;
        var save = Action(Strings.Get("Save"), "SaveIcon", () =>
        {
            history.Record(emoji);
            dialog.Close(new ConnectionIcon(symbol, emoji));
        }, true);
        var cancel = Action(Strings.Get("Cancel"), "Cancel", dialog.Close);
        save.IsDefault = true;
        cancel.IsCancel = true;
        var credits = Action("Emoji licenses", "EmojiLicense", () => ShowLicense(dialog));
        credits.Classes.Add("flat");
        credits.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(Across(credits, Actions(save, cancel)));
        var custom = new Border();
        var defaultSymbol = cluster ? "kubernetes" : "server";

        reset.Click += (_, _) =>
        {
            symbol = "";
            input.Text = "";
            Update();
        };

        void Update()
        {
            string text = input.Text ?? "";
            bool valid = ConnectionIcon.ValidEmoji(text);
            if (valid) emoji = text;
            if (valid && text.Length != 0) input.FontFamily = EmojiFont;
            else input.ClearValue(TextBox.FontFamilyProperty);
            save.IsEnabled = valid && !loading;
            symbols.IsEnabled = reset.IsEnabled = !loading;
            SetChoice(clear, text.Length == 0);
            var choice = new ConnectionIcon(symbol, emoji);
            var key = choice.Resolved(cluster);
            selected.Text = loading ? "Loading image…" : "Symbol · " + Caption(key);
            preview.Child = Preview(choice, cluster);
            foreach (var b in symbols.Children.Cast<Button>()) SetChoice(b, Equals(b.Tag, key));
            custom.Child = key == "custom" ? ConnectionIconImage.Preview(symbol) : Glyph("custom", (Button)symbols.Children[^1]);
        }

        async void Import()
        {
            loading = true;
            Update();
            try
            {
                var imported = await (pickImage == null ? ConnectionIconImage.Pick(dialog) : pickImage(dialog));
                if (imported != null) symbol = imported;
            }
            finally
            {
                loading = false;
                if (dialog.IsVisible) Update();
            }
        }

        foreach (string key in ConnectionIcon.Symbols.Append("custom"))
        {
            var label = key == "custom" ? "Add image…" : Caption(key);
            var button = Tile(key, label, key == "custom" ? Import : () =>
            {
                symbol = key == defaultSymbol ? "" : key;
                Update();
            });
            button.Id("Icon" + Caption(key));
            var caption = Label(label, 13);
            caption.HorizontalAlignment = HorizontalAlignment.Center;
            button.Padding = new Thickness(3, 3);
            button.Content = new StackPanel
            {
                Spacing = 2, Children = { key == "custom" ? custom : Glyph(key, button), caption }
            };
            symbols.Children.Add(button);
        }
        input.TextChanging += (_, _) =>
        {
            Update();
            choices.Refresh();
        };
        Update();
        choices.Refresh();
        dialog.Opened += async (_, _) =>
        {
            symbols.Children.Cast<Button>().First(b => b.Classes.Contains("chosen")).Focus();
            await choices.LoadAsync(dialog);
        };
        return dialog.ShowDialog<ConnectionIcon?>(owner);
    }

    private static async void ShowLicense(Window owner)
    {
        var dialog = Panel("Emoji licenses", out var body, 540, resizable: true);
        using var font = new StreamReader(typeof(ConnectionIconPicker).Assembly.GetManifestResourceStream(
            "BoostSSH.Fonts.License")!);
        body.Children.Add(Section("Noto Color Emoji"));
        body.Children.Add(Label("Copyright 2022 Google Inc.", 13));
        body.Children.Add(Label(font.ReadToEnd(), 13));
        body.Children.Add(Section("Unicode CLDR"));
        using var text = new StreamReader(typeof(ConnectionIconPicker).Assembly.GetManifestResourceStream(
            "BoostSSH.EmojiSearch.License")!);
        body.Children.Add(Label(text.ReadToEnd(), 13));
        var close = Action(Strings.Get("Close"), "CloseLicense", dialog.Close);
        close.IsCancel = true;
        body.Children.Add(Actions(close));
        await dialog.ShowDialog(owner);
    }

    // Search results stay inside a scrollable area so Save and Cancel remain in view.
    private sealed class EmojiChoices
    {
        private static readonly string[] Starters = ["🇦🇺", "⭐", "🧪"];
        private const int PageSize = 24;
        private static readonly Lazy<Task<EmojiSearch>> Index =
            new(() => Task.Run(() => EmojiSearch.Load(CultureInfo.CurrentUICulture)));
        private readonly TextBox input;
        private readonly string[] recent;
        private readonly UniformGrid tiles = new() { Columns = 3 };
        private readonly TextBlock heading = Label("", 13, true).Id("EmojiHeading");
        private readonly TextBlock status = Label("", 13).Id("IconError");
        private readonly ScrollViewer scroll;
        private readonly Button more;
        private EmojiSearch? search;
        private bool failed;
        private IReadOnlyList<EmojiSearch.Match> matches = [];

        internal EmojiChoices(StackPanel parent, TextBox input, string[] recent)
        {
            this.input = input;
            this.recent = recent;
            heading.Classes.Add("muted");
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            more = Action("More results", "EmojiMore", Append);
            more.Classes.Add("flat");
            more.HorizontalAlignment = HorizontalAlignment.Center;
            scroll = new ScrollViewer
            {
                MaxHeight = 120, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new StackPanel { Children = { tiles, more } }
            }.Id("EmojiResults");
            parent.Children.Add(heading);
            parent.Children.Add(status);
            parent.Children.Add(scroll);
        }

        internal async Task LoadAsync(Window dialog)
        {
            try { search = await Index.Value; }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                failed = true;
            }
            if (dialog.IsVisible) Refresh();
        }

        internal void Refresh()
        {
            var text = input.Text ?? "";
            bool query = !ConnectionIcon.ValidEmoji(text);
            if (query)
            {
                heading.Text = "Search results · choose an emoji to save";
                matches = search?.Search(text) ?? [];
            }
            else
            {
                heading.Text = recent.Length == 0 ? Strings.Get("Suggested") : "Recently saved";
                matches = (recent.Length == 0 ? Starters : recent)
                    .Select(e => new EmojiSearch.Match(e, search?.Name(e) ?? e)).ToArray();
            }
            status.IsVisible = matches.Count == 0;
            status.Classes.Set("danger", failed || search != null && status.IsVisible);
            status.Text = failed ? "Emoji search unavailable. Paste one emoji or clear the field."
                : search == null ? "Loading emoji…" : "No results. Try another name or paste one emoji.";
            AutomationProperties.SetHelpText(input, status.IsVisible ? status.Text : heading.Text);
            scroll.IsVisible = matches.Count != 0;
            scroll.Offset = default;
            tiles.Children.Clear();
            Append();
        }

        private void Append()
        {
            int first = tiles.Children.Count;
            int end = Math.Min(matches.Count, first + PageSize);
            for (int i = first; i < end; i++)
            {
                var (emoji, name) = matches[i];
                string id = emoji switch { "🇦🇺" => "Flag", "⭐" => "Star", "🧪" => "Test", _ => "Result" + i };
                string caption = emoji switch
                {
                    "🇦🇺" => "Australia", "⭐" => "Star", "🧪" => "Test tube", _ => name
                };
                var button = Tile(emoji, name, () =>
                {
                    input.Text = emoji;
                    input.CaretIndex = emoji.Length;
                    input.Focus();
                });
                button.Id("Icon" + id);
                button.Padding = new Thickness(5, 3);
                SetChoice(button, emoji == input.Text);
                var text = Label(caption, 13);
                text.TextWrapping = TextWrapping.NoWrap;
                text.TextTrimming = TextTrimming.CharacterEllipsis;
                var badge = new EmojiBadge(emoji, 24);
                button.Content = Across(badge, text, "Auto,*");
                tiles.Children.Add(button);
            }
            more.IsVisible = end < matches.Count;
            if (first > 0) ((Button)tiles.Children[first]).Focus();
        }
    }

    private static void SetChoice(Button button, bool chosen)
    {
        button.Classes.Set("chosen", chosen);
        AutomationProperties.SetItemStatus(button, chosen ? "Selected" : "");
    }

    private static Button Tile(string key, string name, Action handler)
    {
        var button = Action(name, "Icon" + name, handler);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Margin = new Thickness(3);
        button.Padding = new Thickness(3, 7);
        button.Tag = key;
        return button;
    }
}
