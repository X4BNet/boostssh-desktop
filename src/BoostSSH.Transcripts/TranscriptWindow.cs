using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace BoostSSH.Transcripts;

public sealed class TranscriptWindow : Window
{
    private const int PageSize = 200;
    private readonly string root;
    private readonly Func<Task<HttpClient>>? drive;
    internal Func<Guid?, string, CancellationToken, Task<TranscriptDrive.Outcome>>? BrokerTransfer { get; init; }
    private readonly CancellationTokenSource closing = new();
    private readonly CheckBox enabled = NameControl(new CheckBox { Content = "Record SSH output" }, "Enabled", "Record SSH output");
    private readonly CheckBox encrypt = NameControl(new CheckBox { Content = "Encrypt with a passphrase" }, "Encrypt", "Encrypt with a passphrase");
    private readonly TextBox retention = NameControl(new TextBox { Width = 68 }, "Days", "Days to keep transcripts");
    private readonly TextBox password = NameControl(new TextBox { PasswordChar = '●' }, "Passphrase", "Transcript passphrase");
    private readonly TextBox search = NameControl(new TextBox { PlaceholderText = "Search hosts and output" }, "Filter", "Search hosts and output");
    private readonly ListBox sessions = NameControl(new ListBox(), "Sessions", "Saved SSH sessions");
    private readonly TextBlock status = NameControl(Label("", "muted"), "Status");
    private readonly TextBlock recording = NameControl(Label("Loading…", "muted"), "Recording");
    private readonly TextBlock page = NameControl(Label("", "muted"), "Page");
    private readonly TextBlock empty = NameControl(Label("", "header"), "Empty");
    private readonly TextBlock emptyHint = NameControl(Label("", "muted"), "EmptyHint");
    private readonly TextBox output = NameControl(new TextBox
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono"),
        Padding = new Thickness(12, 10), FontSize = 14
    }, "Output", "Recorded SSH output");
    private readonly Button earlier, later, delete, upload, cancel, clear;
    private readonly Grid panes;
    private readonly StackPanel header, hint;
    private readonly Grid layout = new() { RowDefinitions = new("*,Auto") };
    private Button? confirming;
    private string selectionStatus = "";
    private bool selectionError;
    private string query = "";
    private int offset;
    private bool busy;
    private bool? recordingEnabled;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    public static async Task OpenAsync(Window owner, string rootFolder, Func<Task<HttpClient>>? drive = null)
    {
        var window = new TranscriptWindow(rootFolder, drive);
        await window.ShowDialog(owner);
        // Cancellation stops future work. A database read already on the pool
        // must release its connection before the caller can tear down a profile.
        await window.Pending;
    }

    internal TranscriptWindow(string rootFolder, Func<Task<HttpClient>>? drive = null)
    {
        this.drive = drive;
        root = rootFolder;
        FlowDirection = CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
            ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        output.FlowDirection = FlowDirection.LeftToRight;
        Title = "Logs · BoostSSH";
        Width = 840;
        Height = 610;
        MinWidth = 500;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        earlier = Button("Earlier", () => ShowPage(offset - PageSize));
        later = Button("Later", () => ShowPage(offset + PageSize));
        delete = Button("Delete", () => Confirm(delete!, Remove), "Delete…");
        delete.Classes.Add("danger");
        upload = Button("Upload", () => Confirm(upload!, () => Transfer(true)), "Upload to Drive…");
        delete.IsEnabled = upload.IsEnabled = earlier.IsEnabled = later.IsEnabled = false;
        var restore = Button("Restore", () => Transfer(false), "Restore from Drive");
        restore.IsVisible = upload.IsVisible = drive != null;
        password.PlaceholderText = drive == null ? "Set a new passphrase" : "New or existing passphrase";
        if (drive != null)
            AutomationProperties.SetHelpText(password, "Set a new passphrase or enter the one used for the backup.");
        var apply = Button("Apply", Save, "Apply settings");
        apply.Classes.Add("accent");
        clear = Button("Clear", async () =>
        {
            search.Text = "";
            await Reload();
        }, "Clear search");
        clear.Classes.Add("flat");
        clear.IsVisible = false;
        search.TextChanging += (_, _) => clear.IsVisible = !string.IsNullOrEmpty(search.Text) || query.Length > 0;
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Start(Reload);
        };
        var options = new WrapPanel();
        foreach (var control in new Control[]
                 { enabled, Columns("Auto,Auto,Auto", Label("Keep"), retention, Label("days")), encrypt })
        {
            control.Margin = new Thickness(0, 0, 20, 3);
            control.VerticalAlignment = VerticalAlignment.Center;
            options.Children.Add(control);
        }
        var title = Label("SSH transcripts");
        title.FontSize = 19;
        title.FontWeight = FontWeight.SemiBold;
        header = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Columns("*,Auto", title, recording),
                Label("Recording starts with new SSH sessions. Server output can include passwords and other sensitive information.", "muted"),
                options,
                Columns("Auto,*,Auto", Label("Passphrase"), password, apply),
                new Separator { Margin = new Thickness(0, 6, 0, 1) },
                Columns("*,Auto", Label("Saved sessions", "header"), restore),
                Columns("*,Auto,Auto", search, clear, Button("Search", Reload))
            }
        };

        sessions.ItemTemplate = new FuncDataTemplate<Recording>((row, _) =>
        {
            var destination = Label(row.Destination);
            destination.FontWeight = FontWeight.SemiBold;
            destination.FlowDirection = FlowDirection.LeftToRight;
            var started = DateTimeOffset.FromUnixTimeMilliseconds(row.Started).LocalDateTime;
            var details = Label($"{started:g} · {row.State.ToLowerInvariant()}", "muted");
            var item = new StackPanel { Spacing = 2, Children = { destination, details } };
            ToolTip.SetTip(item, row.ToString());
            AutomationProperties.SetName(item, row.ToString());
            return item;
        });
        sessions.ContainerPrepared += (_, e) => e.Container.Classes.Add("profile");
        ScrollViewer.SetHorizontalScrollBarVisibility(sessions, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        panes = Columns("2*,3*", sessions, output);
        hint = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 6, Margin = new Thickness(16),
            Children = { empty, emptyHint }
        };
        empty.TextAlignment = emptyHint.TextAlignment = TextAlignment.Center;
        var viewer = new Grid { Children = { panes, hint } };
        // Keep navigation together when a wider system font or confirmation
        // label leaves too little space for a single row.
        var actions = new WrapPanel
        {
            ItemSpacing = 12, LineSpacing = 8,
            Children = { Columns("Auto,Auto", delete, upload), Columns("Auto,Auto,Auto", earlier, page, later) }
        };
        var content = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(18, 16, 18, 12) };
        Grid.SetRow(viewer, 1);
        Grid.SetRow(actions, 2);
        content.Children.Add(header);
        content.Children.Add(viewer);
        content.Children.Add(actions);
        var scroll = NameControl(new ScrollViewer
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }, "Scroll");
        // Bound the viewer even with thousands of lines. On short screens the form
        // scrolls as a whole, while the footer and its safe actions stay visible.
        void Fit() => content.Height = Math.Max(scroll.Bounds.Height - content.Margin.Top - content.Margin.Bottom,
            header.Bounds.Height + actions.Bounds.Height + 2 * content.RowSpacing + 150);
        scroll.SizeChanged += (_, _) => Fit();
        header.SizeChanged += (_, _) => Fit();
        actions.SizeChanged += (_, _) => Fit();
        cancel = Button("Cancel", () => { CancelConfirmation(); return Task.CompletedTask; });
        cancel.IsVisible = false;
        var close = Button("Close", () => { Close(); return Task.CompletedTask; });
        var footer = new Border
        {
            Classes = { "footer" }, Padding = new Thickness(18, 9),
            Child = Columns("*,Auto,Auto", status, cancel, close)
        };
        Grid.SetRow(footer, 1);
        layout.Children.Add(scroll);
        layout.Children.Add(footer);
        Content = layout;
        sessions.SelectionChanged += (_, _) => { if (!busy) Start(() => ShowPage(0)); };
        Opened += (_, _) => Start(Load);
        Closed += (_, _) => { closing.Cancel(); password.Text = search.Text = output.Text = ""; };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (confirming != null) CancelConfirmation();
            else Close();
        };
    }

    private static T NameControl<T>(T control, string name, string? label = null) where T : Control
    {
        AutomationProperties.SetAutomationId(control, "Transcripts." + name);
        if (control is not TextBlock) AutomationProperties.SetName(control, label ?? name);
        return control;
    }

    private static TextBlock Label(string text, string? style = null)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (style != null) label.Classes.Add(style);
        if (style == "muted") label.FontSize = 13;
        return label;
    }

    private static Grid Columns(string widths, params Control[] items)
    {
        var grid = new Grid { ColumnDefinitions = new(widths), ColumnSpacing = 8 };
        foreach (var item in items)
        {
            Grid.SetColumn(item, grid.Children.Count);
            grid.Children.Add(item);
        }
        return grid;
    }

    private Button Button(string id, Func<Task> action, string? caption = null)
    {
        var button = NameControl(new Button { Content = caption ?? id, HorizontalContentAlignment = HorizontalAlignment.Center }, id, caption);
        button.Click += (_, _) => Start(action);
        return button;
    }

    private void Start(Func<Task> action)
    {
        if (!busy) Pending = Run(action);
    }

    private async Task Run(Func<Task> action)
    {
        busy = true;
        var previous = FocusManager?.GetFocusedElement();
        layout.IsEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (ArgumentException) when (encrypt.IsChecked == true && string.IsNullOrEmpty(password.Text))
        {
            Message("Enter a transcript passphrase before turning on encryption.", true);
            previous = password;
        }
        catch (Exception)
        {
            if (recordingEnabled == null)
            {
                header.IsVisible = panes.IsVisible = false;
                empty.Text = "Could not load transcripts";
                emptyHint.Text = "Check that BoostSSH can read and write its data folder, then reopen Logs.";
                Message("The transcript store on this PC is unavailable.", true);
            }
            else Message("Could not complete the action. Check local storage, the passphrase and your Drive connection.", true);
        }
        finally
        {
            layout.IsEnabled = true;
            busy = false;
            if (IsVisible)
            {
                if (confirming != null) cancel.Focus();
                else if (previous?.Focus() != true) search.Focus();
            }
        }
    }

    private void Message(string text, bool error = false)
    {
        status.Classes.Set("danger", error);
        status.Classes.Set("muted", !error);
        status.Text = text;
    }

    private void RecordingStatus(bool active)
    {
        recordingEnabled = active;
        recording.Text = active ? "Recording on" : "Recording off";
        recording.Classes.Set("muted", !active);
        recording.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private Task<T> Read<T>(Func<TranscriptStore, T> work) => Task.Run(() =>
    {
        using var db = new TranscriptStore(root);
        return work(db);
    }, closing.Token);

    private async Task Load()
    {
        var settings = await Read(store => { var s = store.Preferences(); store.Prune(s.RetentionDays); return s; });
        enabled.IsChecked = settings.Enabled;
        RecordingStatus(settings.Enabled);
        encrypt.IsChecked = settings.Encrypted;
        retention.Text = settings.RetentionDays.ToString(CultureInfo.InvariantCulture);
        await Reload();
    }

    private async Task Save()
    {
        CancelConfirmation();
        if (!int.TryParse(retention.Text, out int days) || days is < 1 or > 3650)
        {
            Message("Keep transcripts for 1 to 3650 days.", true);
            return;
        }
        bool recording = enabled.IsChecked == true, protect = encrypt.IsChecked == true;
        string phrase = password.Text ?? "";
        password.Text = "";
        await Read(store => { store.Configure(recording, days, protect, phrase); return true; });
        RecordingStatus(recording);
        await Reload();
        Message(recording ? "New SSH sessions will be recorded." : "Recording disabled.");
    }

    private async Task Reload()
    {
        CancelConfirmation();
        query = search.Text?.Trim() ?? "";
        clear.IsVisible = query.Length > 0;
        var matches = await Read(store => store.List(query));
        sessions.ItemsSource = matches;
        sessions.SelectedIndex = matches.Count == 0 ? -1 : 0;
        await ShowPage(0);
    }

    private async Task ShowPage(int index)
    {
        CancelConfirmation();
        selectionError = false;
        output.Text = "";
        delete.IsEnabled = upload.IsEnabled = earlier.IsEnabled = later.IsEnabled = false;
        panes.IsVisible = sessions.ItemCount != 0;
        hint.IsVisible = !panes.IsVisible;
        page.Text = "";
        if (sessions.SelectedItem is not Recording selected)
        {
            empty.Text = query.Length == 0 ? "No transcripts yet" : "No matching transcripts";
            emptyHint.Text = query.Length > 0 ? "Try another host or phrase, or clear the search." :
                recordingEnabled == true ? "Start a new SSH session to record its output." :
                "Select Record SSH output and apply settings to start with your next session.";
            Message(selectionStatus = "Transcripts are stored on this PC.");
            return;
        }
        offset = Math.Max(0, index);
        string filter = selected.Destination.Contains(query, StringComparison.OrdinalIgnoreCase) ? "" : query;
        var events = await Read(store =>
        {
            if (selected.Unreadable) return null;
            try { return store.Read(selected.Id, filter).Skip(offset).Take(PageSize + 1).ToList(); }
            catch (Exception error) when (TranscriptStore.IsUnreadable(error)) { return null; }
        });
        if (closing.IsCancellationRequested) return;
        if (events == null)
        {
            delete.IsEnabled = selected.State != "RECORDING";
            earlier.IsEnabled = offset > 0;
            selectionError = true;
            selectionStatus = "This transcript could not be read." +
                (drive == null ? "" : " If you uploaded a copy, try Restore from Drive.");
            Message(selectionStatus, true);
            return;
        }
        var text = new StringBuilder();
        foreach (var item in events.Take(PageSize))
            text.AppendLine(item.Kind == "OUTPUT" ? item.Text : $"[{item.Kind} {item.Text}]");
        output.Text = text.ToString();
        earlier.IsEnabled = offset > 0;
        later.IsEnabled = events.Count > PageSize;
        page.Text = $"Page {offset / PageSize + 1}";
        delete.IsEnabled = upload.IsEnabled = selected.State != "RECORDING";
        Message(selectionStatus = selected.Encrypted ? "Protected with a transcript passphrase." :
            "Protected on this PC. Drive copies have no passphrase.");
    }

    private void CancelConfirmation()
    {
        if (confirming == null) return;
        confirming.Content = confirming == delete ? "Delete…" : "Upload to Drive…";
        AutomationProperties.SetName(confirming, (string)confirming.Content);
        confirming = null;
        cancel.IsVisible = false;
        Message(selectionStatus, selectionError);
    }

    private Task Confirm(Button button, Func<Task> operation)
    {
        bool proceed = confirming == button;
        CancelConfirmation();
        if (proceed) return operation();
        confirming = button;
        button.Content = button == delete ? "Confirm delete" : "Confirm upload";
        AutomationProperties.SetName(button, (string)button.Content);
        cancel.IsVisible = true;
        Message(button == delete ? "Delete this transcript from this PC? Drive copies will remain." :
            "Upload this transcript to Google Drive? Copies without passphrases can be read on Drive.");
        return Task.CompletedTask;
    }

    private async Task Remove()
    {
        var selected = (Recording)sessions.SelectedItem!;
        await Read(store => { store.Delete(selected.Id); return true; });
        await Reload();
    }

    private async Task Transfer(bool send)
    {
        CancelConfirmation();
        string phrase = password.Text ?? "";
        password.Text = "";
        var selected = sessions.SelectedItem as Recording;
        var result = BrokerTransfer != null ? await BrokerTransfer(send ? selected!.Id : null, phrase, closing.Token)
            : await Task.Run(async () =>
        {
            var client = new TranscriptDrive(await drive!());
            using var store = new TranscriptStore(root);
            return send ? await client.UploadAsync(store, selected!.Id, closing.Token)
                        : await client.RestoreAsync(store, phrase, closing.Token);
        }, closing.Token);
        await Reload();
        Message($"Transferred {result.Processed} segments. " +
            (result.Problems == 0 ? "" : $"Check passphrase or damaged files for {result.Problems} skipped items."), result.Problems != 0);
    }
}
