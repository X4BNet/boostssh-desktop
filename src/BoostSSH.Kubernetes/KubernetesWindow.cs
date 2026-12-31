using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace BoostSSH.Kubernetes;

public sealed partial class KubernetesWindow : Window
{
    private readonly IKubeProfiles store;
    private readonly Func<Task<Stream?>> pick;
    private readonly ComboBox profiles = Combo("Profiles", "Saved profile");
    private readonly ComboBox contexts = Combo("Context", "Context");
    private readonly ComboBox clients = Combo("Client", "API compatibility");
    private readonly ComboBox operations = Combo("Operation", "Operation");
    private readonly TextBox name = Field("Name", "Profile name", "Profile name");
    private readonly TextBox ns = Field("Namespace", "Namespace", "default");
    private readonly TextBox resource = Field("Resource", "Pod name", "Pod name");
    private readonly TextBox container = Field("Container", "Container", "Optional");
    private readonly TextBox newGroups = Field("NewGroups", "New group names", "Optional, separated by commas");
    private readonly StackPanel groupChoices = new() { Spacing = 4 };
    private readonly Dictionary<string, CheckBox> groupChecks = [];
    private readonly SelectableTextBlock server = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBlock status = Label("");
    private readonly TextBox output = Field("Output", "Results", "Run a query to see results here.");
    private readonly Button import = Button("Import", "Import kubeconfig…");
    private readonly Button changeIcon = Button("Icon", "Icon…");
    private readonly Button remove = Button("Remove", "Remove…");
    private readonly Button save = Button("Save", "Save");
    private readonly TextBlock scope = Label("");
    private readonly string? collection;
    private readonly Button runButton = Button("Run", "Run query");
    private readonly Button infoButton = Button("Info", "Info…");
    private readonly Button workspace = Button("Workspace", "Open workspace");
    private readonly ComboBox route = Combo("Route", "Access route");
    private readonly Button cancel = Button("Cancel", "Cancel");
    private readonly StackPanel editor = new() { Spacing = 8, Margin = new Thickness(20, 16, 20, 4) };
    private readonly StackPanel details = new() { Spacing = 8 };
    private readonly ScrollViewer form = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel welcome = new() { Spacing = 8, MaxWidth = 400 };
    private readonly Grid actions, profileHeading, selector, profileTools;
    private readonly TextBlock resourceLabel = Label("Pod name");
    private KubeProfileView? current;
    private CancellationTokenSource? request;
    private bool closing;

    private Func<Guid, WindowIcon?>? WorkspaceIcon { get; init; }
    private Func<Guid, Control>? WorkspaceArtwork { get; init; }
    private Func<KubeTerminal, IKubeTerminalHost>? TerminalHost { get; init; }

    internal static Task<bool> OpenAsync(Window owner, IKubeProfiles store, Func<Guid, Control>? icon = null,
        Func<Window, Guid, string, string, Task>? editIcon = null, Guid? selected = null,
        Func<Guid, WindowIcon?>? workspaceIcon = null, Func<KubeTerminal, IKubeTerminalHost>? terminalHost = null,
        bool connect = false, bool duplicate = false, string? collectionId = null) =>
        new KubernetesWindow(store, icon: icon, editIcon: editIcon, selected: selected,
            connect: connect, duplicate: duplicate, collectionId: collectionId)
            { WorkspaceIcon = workspaceIcon, WorkspaceArtwork = icon, TerminalHost = terminalHost }.ShowDialog<bool>(owner);

    internal KubernetesWindow(IKubeProfiles store, Func<Task<Stream?>>? picker = null,
        Func<Guid, Control>? icon = null, Func<Window, Guid, string, string, Task>? editIcon = null,
        Guid? selected = null, bool connect = false, bool duplicate = false, string? collectionId = null)
    {
        this.store = store;
        collection = collectionId;
        Closed += (_, _) => store.Close();
        pick = picker ?? PickFile;

        FlowDirection = System.Globalization.CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft
            ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        foreach (Control value in new Control[] { server, ns, resource, container, output })
            value.FlowDirection = FlowDirection.LeftToRight;
        Title = "Kubernetes";
        Width = 900;
        Height = 660;
        MinWidth = 600;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        CanMinimize = false;
        clients.ItemsSource = new[] { Release.Auto }.Concat(Release.All.Select(x => x.Label)).ToArray();
        ToolTip.SetTip(clients, "Cluster API compatibility preference. BoostSSH uses kubectl on PATH.");
        contexts.ItemTemplate = new FuncDataTemplate<KubeContextView>((context, _) => context == null ? null : Choice(context.Name));
        operations.ItemsSource = Enum.GetValues<Operation>().Where(op => op != Operation.ConnectionInfo).ToArray();
        operations.ItemTemplate = new FuncDataTemplate<Operation>((operation, _) => Choice(Caption(operation)));
        operations.SelectedItem = Operation.Pods;
        changeIcon.IsVisible = editIcon != null;
        profiles.VerticalAlignment = changeIcon.VerticalAlignment = import.VerticalAlignment = remove.VerticalAlignment
            = VerticalAlignment.Stretch;
        profiles.VerticalContentAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(changeIcon, "Change the icon of this saved Kubernetes profile");
        void RefreshIcons()
        {
            profiles.ItemTemplate = new FuncDataTemplate<KubeProfileView>((profile, _) =>
                profile == null ? null : icon == null ? Choice(profile.Name) : Row("Auto,*", icon(profile.Id), Choice(profile.Name)));
        }
        RefreshIcons();
        changeIcon.Click += async (_, _) =>
        {
            if (profiles.SelectedItem is not KubeProfileView selected || editIcon == null) return;
            await editIcon(this, selected.Id, selected.Name, selected.Selected.Server);
            RefreshIcons();
        };
        profiles.SelectionChanged += (_, _) =>
        {
            if (profiles.SelectedItem is KubeProfileView selected) SetCurrent(selected);
            else changeIcon.IsEnabled = remove.IsEnabled = false;
        };
        contexts.SelectionChanged += (_, _) =>
        {
            if (contexts.SelectedItem is not KubeContextView selected) return;
            ClearResults();
            server.Text = ServerLabel(selected);
            ns.Text = selected.Namespace;
        };

        import.Click += async (_, _) => await Import();
        remove.Classes.Add("danger");
        remove.Click += async (_, _) =>
        {
            if (profiles.SelectedItem is KubeProfileView selected && await ConfirmRemoval(selected))
                Change(selected);
        };
        runButton.Click += async (_, _) => await Run();
        workspace.Click += async (_, _) => await OpenWorkspace();
        workspace.Classes.Add("accent");
        infoButton.Click += async (_, _) => await ShowInformation();
        cancel.IsEnabled = cancel.IsVisible = false;
        cancel.Click += (_, _) => request?.Cancel();
        Closing += (_, e) =>
        {
            if (request == null) return;
            e.Cancel = closing = true;
            request.Cancel();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (request != null) request.Cancel();
            else Close();
            e.Handled = true;
        };
        Opened += async (_, _) =>
        {
            if (connect && current != null && workspace.IsEnabled) await OpenWorkspace();
            else if (duplicate && current != null)
            {
                try
                {
                    if (!await EnsureUnlocked()) { Close(); return; }
                    var draft = store.Duplicate(current.Id, current.Generation);
                    profiles.SelectedIndex = -1;
                    SetCurrent(draft with { Name = current.Name + " (copy)" });
                    ShowStatus("Choose a name and save this copy in your address book.");
                    name.Focus();
                    name.SelectAll();
                }
                catch (Exception) { ShowStatus("Unable to duplicate this profile. Reopen it and check for conflicts.", true); }
            }
            else if (current == null) import.Focus();
            else profiles.Focus();
        };
        scope.Classes.Add("muted");
        scope.FontSize = 13;
        profileHeading = Row("*,Auto", Heading("Cluster profile"), scope);
        selector = Row("*,Auto", profiles, changeIcon);
        profileTools = Row("*,Auto,Auto", selector, import, remove);
        profileTools.RowDefinitions = new("Auto,Auto");
        actions = Row("*,Auto,Auto,Auto,Auto", Heading("Results"), infoButton, cancel, runButton, workspace);
        Content = BuildContent();
        var items = InScope(store.List());
        profiles.ItemsSource = items;
        if (selected != null)
        {
            var chosen = items.SingleOrDefault(p => p.Id == selected)
                ?? throw new InvalidOperationException("This profile is no longer available. Refresh and try again.");
            profiles.SelectedItem = chosen;
        }
        else if (profiles.ItemCount > 0) profiles.SelectedIndex = 0;
        else SetCurrent(null);
    }

    private KubeProfileView[] InScope(KubeProfileView[] items) =>
        items.Where(p => p.CollectionId == collection).ToArray();

    private Control BuildContent()
    {
        save.Click += (_, _) => Change(null);
        var title = Heading("Browse a Kubernetes cluster");
        title.FontSize = 20;
        welcome.Children.Add(title);
        welcome.Children.Add(Label("Import a trusted kubeconfig or set up a cluster manually. Install kubectl on PATH before connecting. Helm queries also require helm on PATH. Sync includes saved kubeconfigs and credentials in your encrypted vault."));
        editor.Children.Add(welcome);
        editor.Children.Add(profileHeading);
        editor.Children.Add(profileTools);
        editor.Children.Add(SetupButton());

        AutomationProperties.SetAutomationId(server, "Kube.Server");
        server.Classes.Add("muted");
        server.VerticalAlignment = VerticalAlignment.Center;
        var endpoint = Label("Server");
        endpoint.FontSize = 13;
        details.Children.Add(Row("*,*,136", Labeled(Label("Profile name"), name),
            Labeled(Label("Context"), contexts), Labeled(Label("API compatibility"), clients)));
        details.Children.Add(Row("Auto,*,Auto", endpoint, server, save));
        details.Children.Add(Row("Auto,*", Label("Access route"), route));
        route.SelectionChanged += (_, _) =>
        {
            bool direct = route.SelectedItem is KubeRoute { Id.Length: 0 };
            infoButton.IsEnabled = runButton.IsEnabled = CanQuery && request == null;
            ClearResults();
            if (!direct && current != null) ShowStatus(CanQuery ? "Queries will use the selected SSH route."
                : "Select an available SSH route or open the workspace.");
        };
        var groupEditor = new StackPanel { Spacing = 8 };
        groupEditor.Children.Add(Label("Use the same groups for SSH and Kubernetes."));
        groupEditor.Children.Add(groupChoices);
        groupEditor.Children.Add(Labeled(Label("New group names"), newGroups));
        var groupSection = new Expander { Header = "Groups", Content = groupEditor, IsVisible = collection == null,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(groupSection, "Kube.Groups");
        details.Children.Add(groupSection);
        var heading = Heading("Read-only query");
        heading.Margin = new Thickness(0, 8, 0, 0);
        details.Children.Add(heading);
        details.Children.Add(QueryFields());
        editor.Children.Add(details);

        form.Content = editor;
        // Reserve room for actions and readable output even at the minimum height.
        void Fit()
        {
            form.MaxHeight = Math.Max(240, Bounds.Height - 200);
            FitProfileTools();
        }
        SizeChanged += (_, _) => Fit();
        Fit();

        output.IsReadOnly = true;
        output.AcceptsReturn = true;
        output.FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono");
        output.TextWrapping = TextWrapping.NoWrap;
        output.FontSize = 14;
        output.Padding = new Thickness(12, 8);
        output.VerticalContentAlignment = VerticalAlignment.Top;
        output.Margin = new Thickness(20, 0, 20, 16);
        ScrollViewer.SetHorizontalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        actions.Margin = new Thickness(20, 8, 20, 8);

        AutomationProperties.SetAutomationId(status, "Kube.Status");
        status.FontSize = 13;
        status.MaxLines = 2;
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        var footer = new Border { Classes = { "footer" }, Padding = new Thickness(20, 10), Child = status };
        var content = new Grid { RowDefinitions = new("Auto,Auto,*,Auto") };
        Control[] rows = [form, actions, output, footer];
        for (int i = 0; i < rows.Length; i++)
        {
            Grid.SetRow(rows[i], i);
            content.Children.Add(rows[i]);
        }
        return content;
    }

    private void FitProfileTools()
    {
        bool stacked = current != null && Bounds.Width < 760;
        profileTools.RowSpacing = stacked ? 8 : 0;
        Grid.SetColumnSpan(selector, stacked ? 3 : 1);
        Grid.SetColumn(import, stacked || current == null ? 0 : 1);
        Grid.SetRow(import, stacked ? 1 : 0);
        Grid.SetRow(remove, stacked ? 1 : 0);
    }

    private Grid QueryFields()
    {
        var scope = Row("*,*", Labeled(Label("Operation"), operations), Labeled(Label("Namespace"), ns));
        var resourceField = Labeled(resourceLabel, resource);
        var containerField = Labeled(Label("Container"), container);
        var target = Row("*,*", resourceField, containerField);
        var fields = Row("*,*", scope, target);
        fields.RowDefinitions = new("Auto,Auto");
        void ArrangeInputs()
        {
            bool stacked = Bounds.Width < 780 && target.IsVisible;
            fields.RowSpacing = stacked ? 8 : 0;
            Grid.SetColumnSpan(scope, stacked || !target.IsVisible ? 2 : 1);
            Grid.SetColumn(target, stacked ? 0 : 1);
            Grid.SetColumnSpan(target, stacked ? 2 : 1);
            Grid.SetRow(target, stacked ? 1 : 0);
        }
        void UpdateOperation()
        {
            bool logs = Action is Operation.Logs or Operation.PreviousLogs;
            bool history = Action == Operation.HelmHistory;
            if (container.IsEnabled != logs) resource.Text = container.Text = "";
            resourceLabel.Text = resource.PlaceholderText = history ? "Release name" : "Pod name";
            AutomationProperties.SetName(resource, resourceLabel.Text);
            resource.IsEnabled = target.IsVisible = logs || history;
            container.IsEnabled = containerField.IsVisible = logs;
            Grid.SetColumnSpan(resourceField, logs ? 1 : 2);
            ArrangeInputs();
        }
        foreach (var field in new[] { ns, resource, container })
            field.TextChanging += (_, _) => ClearResults();
        operations.SelectionChanged += (_, _) =>
        {
            ClearResults();
            if (operations.SelectedItem != null) UpdateOperation();
        };
        SizeChanged += (_, e) => { if (e.WidthChanged) ArrangeInputs(); };
        UpdateOperation();
        return fields;
    }

    private static string Caption(Operation operation) => operation switch
    {
        Operation.Logs => "Pod logs",
        Operation.PreviousLogs => "Previous pod logs",
        Operation.HelmReleases => "Helm releases",
        Operation.HelmHistory => "Helm history",
        _ => operation.ToString()
    };

    private Operation Action => (Operation)operations.SelectedItem!;

    private void SetCurrent(KubeProfileView? profile)
    {
        current = profile;
        var routes = new List<KubeRoute> { new("", "Direct / VPN") };
        if (profile != null) routes.AddRange(store.Routes());
        if (profile?.SshConnectionId is { } idRoute && !routes.Any(r => r.Id == idRoute))
            routes.Add(new(idRoute, "Missing SSH connection — select a route", false));
        route.ItemsSource = routes;
        route.SelectedItem = routes.Single(r => r.Id == (profile?.SshConnectionId ?? ""));
        groupChecks.Clear();
        groupChoices.Children.Clear();
        newGroups.Text = "";
        var choices = store.Groups().ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        foreach (string id in profile?.GroupIds ?? []) choices.TryAdd(id, "Deleted group");
        foreach (var group in choices.OrderBy(g => g.Value, StringComparer.CurrentCultureIgnoreCase))
        {
            var check = new CheckBox { Content = group.Value, IsChecked = profile?.GroupIds.Contains(group.Key) == true,
                MinHeight = 40, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetAutomationId(check, "Kube.Group-" + group.Key);
            AutomationProperties.SetName(check, group.Value);
            groupChecks.Add(group.Key, check);
            groupChoices.Children.Add(check);
        }
        name.Text = profile?.Name;
        contexts.ItemsSource = profile?.Contexts;
        contexts.SelectedItem = profile?.Selected;
        ns.Text = profile?.Namespace ?? "default";
        clients.SelectedItem = profile?.Pin ?? Release.Auto;
        server.Text = ServerLabel(profile?.Selected);
        resource.Text = container.Text = output.Text = "";
        bool empty = profile == null;
        bool editable = profile is { CanEdit: true, Conflict: false };
        scope.Text = collection != null ? "Shared collection · Read only"
            : profile?.PendingMigration == true ? profile.Protected ? "Unlock to sync this profile" : "Device only · Review configuration size"
            : profile?.Protected == true ? "Passphrase protected" : "Personal address book";
        save.IsEnabled = name.IsEnabled = route.IsEnabled = groupChoices.IsEnabled = newGroups.IsEnabled = editable;
        import.IsVisible = collection == null;
        protection.IsVisible = editable && profiles.SelectedItem != null;
        welcome.IsVisible = empty;
        profileHeading.IsVisible = selector.IsVisible = remove.IsVisible = !empty;
        actions.IsVisible = output.IsVisible = !empty;
        FitProfileTools();
        profileTools.HorizontalAlignment = empty ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        form.HorizontalAlignment = empty ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        form.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Top;
        Grid.SetRowSpan(form, empty ? 3 : 1);
        profiles.IsEnabled = profiles.ItemCount > 0;
        profiles.PlaceholderText = "Unsaved profile";
        changeIcon.IsEnabled = remove.IsEnabled = editable && profiles.SelectedItem != null;
        runButton.IsEnabled = details.IsVisible = !empty;
        infoButton.IsEnabled = !empty;
        import.Classes.Set("accent", empty);
        workspace.IsEnabled = profile is { Conflict: false };
        runButton.IsEnabled = infoButton.IsEnabled = !empty && CanQuery;
        ShowStatus(profile?.Conflict == true ? "Choose Sync and resolve this conflict before connecting."
            : empty ? "Import a trusted kubeconfig to get started."
            : "Using kubectl on PATH. Check the cluster and namespace before connecting.");
    }

    private static string? ServerLabel(KubeContextView? context) =>
        context?.AuthStatus is { Length: > 0 } hint ? $"{context.Server} · {hint}" : context?.Server;

    private void ClearResults()
    {
        if (string.IsNullOrEmpty(output.Text)) return;
        output.Text = "";
        ShowStatus("Run the updated query to see results.");
    }

    private void ShowStatus(string text, bool error = false)
    {
        status.Text = text;
        status.Classes.Set("danger", error);
        status.Classes.Set("muted", !error);
        ToolTip.SetTip(status, text);
    }

    private async Task<Stream?> PickFile()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Import trusted kubeconfig", AllowMultiple = false
        });
        return files.Count == 0 ? null : await files[0].OpenReadAsync();
    }

    private bool CanQuery => current is { Conflict: false } && route.SelectedItem is KubeRoute { Available: true } selected &&
        (selected.Id.Length == 0 || store.SupportsRoutedQueries);

    private void BeginRequest(CancellationTokenSource stop)
    {
        request = stop;
        workspace.IsEnabled = false;
        editor.IsEnabled = runButton.IsEnabled = false;
        infoButton.IsEnabled = false;
        cancel.IsEnabled = cancel.IsVisible = true;
    }

    private void EndRequest(CancellationTokenSource stop)
    {
        if (request != stop) return;
        editor.IsEnabled = true;
        workspace.IsEnabled = current != null;
        runButton.IsEnabled = infoButton.IsEnabled = CanQuery;
        cancel.IsEnabled = cancel.IsVisible = false;
        request = null;
        if (closing) Close();
    }

    private async Task Import()
    {
        if (request != null) return;
        using var stop = new CancellationTokenSource();
        BeginRequest(stop);
        bool imported = false;
        try
        {
            await using var file = await pick();
            stop.Token.ThrowIfCancellationRequested();
            if (file == null) return;
            var profile = await ReadImport(file, store.Import, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            profiles.SelectedIndex = -1;
            SetCurrent(profile);
            ShowStatus("Check the server and context. Save to include this kubeconfig and its credentials in your encrypted address book.");
            imported = true;
        }
        catch (OperationCanceledException) { ShowStatus("Import cancelled."); }
        catch (InvalidDataException error) { ShowStatus(error.Message, true); }
        catch (Exception) { ShowStatus("Unable to read this kubeconfig. Check the file and its format.", true); }
        finally
        {
            EndRequest(stop);
            if (imported && !closing) name.Focus();
        }
    }

    internal static async Task<KubeProfileView> ReadImport(Stream file, Func<byte[], KubeProfileView> import,
        CancellationToken token = default)
    {
        byte[] data = new byte[KubeConfig.MaxBytes + 1];
        try
        {
            int count = await file.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, token);
            token.ThrowIfCancellationRequested();
            if (count > KubeConfig.MaxBytes) throw new InvalidDataException("The kubeconfig exceeds 2 MiB.");
            byte[] contents = data[..count];
            try { return import(contents); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(contents); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(data); }
    }

    private static InvalidDataException Invalid(Control control, string message)
    {
        control.Focus();
        return new InvalidDataException(message);
    }

    private static string Identifier(TextBox field, string label)
    {
        try { return Query.Identifier(field.Text?.Trim() ?? ""); }
        catch (InvalidDataException) { throw Invalid(field, $"Enter a valid {label}."); }
    }

    private KubeEdit Edited()
    {
        if (current == null || contexts.SelectedItem is not KubeContextView context)
            throw Invalid(current == null ? import : contexts, "Import a kubeconfig and select a context first.");
        if (string.IsNullOrWhiteSpace(name.Text)) throw Invalid(name, "Enter a profile name.");
        if (clients.SelectedItem is not string pin) throw Invalid(clients, "Choose an available client version.");
        if (route.SelectedItem is not KubeRoute access)
            throw Invalid(route, "Choose an access route. Select Direct / VPN to connect without SSH.");
        return new(current.Id, name.Text.Trim(), context.Name, Identifier(ns, "namespace"), pin)
        {
            Generation = current.Generation,
            GroupIds = groupChecks.Where(g => g.Value.IsChecked == true).Select(g => g.Key).ToArray(),
            SshConnectionId = access.Id.Length > 0 ? access.Id : null,
            NewGroupNames = (newGroups.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
        };
    }

    private async Task<bool> ConfirmRemoval(KubeProfileView profile)
    {
        bool result = await Confirm("Remove", "Remove Kubernetes profile", profile.RemovalPrompt,
            "The original kubeconfig file and the cluster will stay unchanged.", "Remove", "danger", default);
        if (!result) remove.Focus();
        return result;
    }

    private async Task<bool> Confirm(string id, string title, string question, string explanation,
        string action, string style, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        var confirm = Button("Confirm" + id, action);
        confirm.Classes.Add(style);
        var keep = Button("Cancel" + id, "Cancel");
        keep.IsCancel = true;
        var choices = Row("Auto,Auto", confirm, keep);
        choices.HorizontalAlignment = HorizontalAlignment.Right;
        choices.Margin = new Thickness(0, 8, 0, 0);
        var body = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 8,
            Children =
            {
                Heading(question),
                Label(explanation),
                choices
            }
        };
        var dialog = new Window
        {
            FlowDirection = this.FlowDirection, Title = title, Width = 420, MaxHeight = 440, SizeToContent = SizeToContent.Height,
            CanResize = false, CanMaximize = false, CanMinimize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new ScrollViewer { Content = body }
        };
        confirm.Click += (_, _) => dialog.Close(true);
        keep.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => keep.Focus();
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(this) && !token.IsCancellationRequested;
    }

    private void Change(KubeProfileView? removeProfile)
    {
        try
        {
            var edit = removeProfile == null ? Edited() : null;
            var items = InScope(edit != null ? store.Save(edit) : store.Remove(removeProfile!));
            profiles.ItemsSource = items;
            profiles.SelectedItem = edit != null ? items.Single(p => p.Id == edit.Id) : items.FirstOrDefault();
            if (profiles.SelectedItem == null)
            {
                SetCurrent(null);
                import.Focus();
            }
            ShowStatus(removeProfile == null ? "Saved for this account." : "Profile removed.");
        }
        catch (InvalidDataException error) { ShowStatus(error.Message, true); }
        catch (Exception) { ShowStatus("Could not save local profiles. Check access to the data folder.", true); }
    }

    private async Task OpenWorkspace()
    {
        if (request != null) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        WorkspaceClient? client = null;
        KubeWorkspaceWindow? window = null;
        try
        {
            if (!await EnsureUnlocked()) return;
            var edit = Edited();
            BeginRequest(stop);
            ShowStatus("Opening the Kubernetes workspace…");
            client = new(store, await store.ConnectAsync(edit, stop.Token));
            stop.Token.ThrowIfCancellationRequested();
            window = new(client, edit, server.Text ?? "", route.SelectedItem?.ToString() ?? "",
                artwork: WorkspaceArtwork?.Invoke(edit.Id))
                { Icon = WorkspaceIcon?.Invoke(edit.Id), TerminalHost = TerminalHost };
            window.Show();
            client = null;
        }
        catch (OperationCanceledException) { ShowStatus("Connection cancelled.", true); }
        catch (ToolUnavailableException ex) when (ex.Failure is { Tool: InstalledTool.Kubectl } && !stop.IsCancellationRequested)
        { if (!closing) ShowKubectlHelp(ex); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ToolUnavailableException)
        { ShowStatus(ex.Message, true); }
        catch (Exception) { ShowStatus("Could not start the Kubernetes workspace.", true); }
        finally
        {
            if (client != null) await client.DisposeAsync();
            EndRequest(stop);
        }
        if (window?.IsVisible == true && !closing) Close(true);
    }

    private async Task ShowInformation()
    {
        if (request != null) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            if (!await EnsureUnlocked()) return;
            var profile = Edited();
            BeginRequest(stop);
            ShowStatus("Checking cluster connection…");
            var details = await store.RunAsync(profile, new Query(Operation.ConnectionInfo, profile.Namespace),
                new QueryProgress(_ => { }), stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            var dialog = new Window { Title = "Kubernetes session info", Width = 560, Height = 340,
                MinWidth = 360, MinHeight = 240, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FlowDirection = this.FlowDirection };
            var text = Field("InfoDetails", "Kubernetes session info", "");
            text.Text = details;
            text.IsReadOnly = text.AcceptsReturn = true;
            text.TextWrapping = TextWrapping.Wrap;
            text.FlowDirection = FlowDirection.LeftToRight;
            var close = Button("CloseInfo", "Close");
            close.IsCancel = true;
            close.Click += (_, _) => dialog.Close();
            var body = new DockPanel { Margin = new Thickness(20) };
            DockPanel.SetDock(close, Dock.Bottom);
            body.Children.Add(close);
            body.Children.Add(text);
            dialog.Content = body;
            ShowStatus("Connection information checked.");
            await dialog.ShowDialog(this);
        }
        catch (OperationCanceledException) { ShowStatus("Request cancelled or timed out."); }
        catch (InvalidDataException error) { ShowStatus(error.Message, true); }
        catch (ToolUnavailableException error) { ShowStatus(error.Message, true); }
        catch (Exception) { ShowStatus("Unable to check this cluster connection.", true); }
        finally { EndRequest(stop); }
    }

    private async Task Run()
    {
        if (request != null) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            if (!await EnsureUnlocked()) return;
            var profile = Edited();
            if (operations.SelectedItem == null) throw Invalid(operations, "Choose an operation.");
            bool logs = Action is Operation.Logs or Operation.PreviousLogs;
            string target = logs ? Identifier(resource, "pod name") :
                Action == Operation.HelmHistory ? Identifier(resource, "release name") : "";
            string selected = logs && !string.IsNullOrWhiteSpace(container.Text) ? Identifier(container, "container name") : "";
            var query = new Query(Action, profile.Namespace, target, selected);

            BeginRequest(stop);
            output.Text = "";
            ShowStatus("Running query…");
            var progress = new QueryProgress(message =>
            {
                if (request == stop) ShowStatus(message);
            });
            var result = await store.RunAsync(profile, query, progress, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            output.Text = result;
            ShowStatus($"{profile.Context} · {profile.Namespace} · {Caption(query.Operation)}");
        }
        catch (OperationCanceledException) { ShowStatus("Request cancelled or timed out."); }
        catch (ToolUnavailableException error) { ShowStatus(error.Message, true); }
        catch (InvalidDataException error) { ShowStatus(error.Message, true); }
        catch (Exception) { ShowStatus("Unable to query this cluster. Check connectivity, trust and access.", true); }
        finally { EndRequest(stop); }
    }

    private static Grid Row(string widths, params Control[] controls)
    {
        var grid = new Grid { ColumnDefinitions = new(widths), ColumnSpacing = 8 };
        for (int i = 0; i < controls.Length; i++)
        {
            Grid.SetColumn(controls[i], i);
            grid.Children.Add(controls[i]);
        }
        return grid;
    }

    private static T Id<T>(T control, string id, string label) where T : Control
    {
        AutomationProperties.SetAutomationId(control, "Kube." + id);
        AutomationProperties.SetName(control, label);
        return control;
    }

    private static ComboBox Combo(string id, string label) =>
        Id(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }, id, label);

    private static Button Button(string id, string label) => Id(new Button { Content = label }, id, label);

    private static TextBox Field(string id, string label, string hint) =>
        Id(new TextBox { PlaceholderText = hint }, id, label);

    private static StackPanel Labeled(TextBlock label, Control control) =>
        new() { Spacing = 4, Children = { label, control } };

    private static TextBlock Choice(string text)
    {
        var value = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(value, text);
        return value;
    }

    private static TextBlock Heading(string text)
    {
        var heading = Label(text);
        heading.Classes.Add("header");
        return heading;
    }

    private static TextBlock Label(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };
}
