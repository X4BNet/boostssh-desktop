using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LocalFile = BoostSSH.Kubernetes.KubeWorkspaceWindow.LocalFile;

namespace BoostSSH.Kubernetes;

public sealed partial class KubernetesWindow
{
    internal Func<Window, string, string?, Task<LocalFile?>> PickImportFile { get; init; } = KubeWorkspaceWindow.PickLocalFile;
    internal Func<Window, Task<IAsyncEnumerable<LocalFile>?>> PickImportFolder { get; init; } = ChooseFolder;

    private static async Task<IAsyncEnumerable<LocalFile>?> ChooseFolder(Window owner)
    {
        var selection = await owner.StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = "Choose a kubeconfig folder", AllowMultiple = false
        });
        return selection.Count == 0 ? null : Enumerate(selection[0]);

        static async IAsyncEnumerable<LocalFile> Enumerate(IStorageFolder directory)
        {
            using (directory)
            {
                await foreach (var entry in directory.GetItemsAsync())
                {
                    if (entry is IStorageFile file)
                        yield return new(file.Name, null, file.OpenReadAsync, file.OpenWriteAsync, file);
                    else entry.Dispose();
                }
            }
        }
    }

    private static TextBox SecretField(string id, string title)
    {
        var value = Field(id, title, "");
        value.PasswordChar = '●';
        value.IsUndoEnabled = false;
        value.FlowDirection = FlowDirection.LeftToRight;
        return value;
    }

    private Window SetupDialog(string title, Control content, double width = 500) => new()
    {
        Title = title, Width = width, MaxHeight = 620, SizeToContent = SizeToContent.Height,
        CanResize = false, CanMaximize = false, CanMinimize = false, ShowInTaskbar = false,
        FlowDirection = FlowDirection, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Content = content
    };

    private async Task<bool> EnsureUnlocked()
    {
        while (current is { Locked: true } locked)
            if (!await PromptUnlock(locked)) return false;
        return true;
    }

    private async Task<bool> PromptUnlock(KubeProfileView locked)
    {
        string caption = locked.NeedsKeyPassphrase ? "Private key passphrase" : "Profile passphrase";
        var password = SecretField("UnlockPassphrase", caption);
        var accept = Button("Unlock", "Unlock");
        var dismiss = Button("CancelUnlock", "Cancel");
        accept.Classes.Add("accent");
        accept.IsDefault = dismiss.IsCancel = true;
        var error = Label("");
        error.Classes.Add("danger");
        var fields = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 8,
            Children = { Heading(locked.Name), Labeled(Label(caption), password), error, Row("Auto,Auto", accept, dismiss) }
        };
        var dialog = SetupDialog("Unlock Kubernetes profile", fields, 400);
        dismiss.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => password.Focus();
        dialog.Closing += (_, e) => e.Cancel = !fields.IsEnabled;
        accept.Click += async (_, _) =>
        {
            fields.IsEnabled = false;
            byte[] bytes = Encoding.UTF8.GetBytes(password.Text ?? "");
            password.Text = "";
            try
            {
                current = await Task.Run(() => store.Unlock(locked.Id, bytes));
                string? enteredNamespace = ns.Text;
                contexts.ItemsSource = current.Contexts;
                contexts.SelectedItem = current.Selected;
                ns.Text = enteredNamespace;
                if (locked.PendingMigration) scope.Text = "Passphrase protected";
                server.Text = ServerLabel(current.Selected);
                fields.IsEnabled = true;
                dialog.Close(true);
            }
            catch (Exception)
            {
                error.Text = "Unable to unlock this profile. Check the passphrase.";
                fields.IsEnabled = true;
                password.Focus();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        };
        try { return await dialog.ShowDialog<bool>(this); }
        finally { password.Text = ""; }
    }

    private readonly Button protection = Button("Protection", "Passphrase…");

    private Control SetupButton()
    {
        var setup = Button("Setup", "Set up…");
        setup.IsVisible = collection == null;
        ToolTip.SetTip(setup, "Enter a cluster, paste a kubeconfig or choose contexts to import");
        setup.Click += async (_, _) =>
        {
            if (request != null) return;
            try
            {
                if (await ShowSetupAsync() is not { } added) return;
                var saved = InScope(store.List());
                profiles.ItemsSource = saved;
                profiles.SelectedItem = saved.Single(p => p.Id == added.Id);
                SetCurrent(added);
                ShowStatus(added.Selected.AuthStatus ?? "Saved in your address book.");
            }
            catch (Exception) { ShowStatus("Unable to open this Kubernetes profile. Reopen the window and try again.", true); }
        };
        protection.Click += async (_, _) =>
        {
            try
            {
                if (request != null || profiles.SelectedItem == null || !await EnsureUnlocked() || current == null) return;
                var saved = current;
                var first = SecretField("ProtectPassphrase", "New profile passphrase");
                var repeat = SecretField("ProtectRepeat", "Repeat passphrase");
                var apply = Button("ProtectApply", saved.Protected ? "Change passphrase" : "Add passphrase");
                var removePassphrase = Button("ProtectRemove", "Remove passphrase");
                removePassphrase.IsVisible = saved.Protected;
                var back = Button("ProtectCancel", "Cancel");
                back.IsCancel = true;
                var message = Label("");
                message.Classes.Add("danger");
                var body = new StackPanel
                {
                    Margin = new Thickness(16), Spacing = 8, Children =
                    {
                        Heading(saved.Name), Label("Changing protection closes active workspaces. Keep your passphrase separate from the encrypted address book."),
                        Labeled(Label("New profile passphrase"), first), Labeled(Label("Repeat passphrase"), repeat),
                        message, new WrapPanel { Children = { apply, removePassphrase, back } }
                    }
                };
                var dialog = SetupDialog("Profile protection", body);
                apply.Click += (_, _) =>
                {
                    if (string.IsNullOrEmpty(first.Text) || first.Text != repeat.Text)
                    {
                        message.Text = "Enter the same new passphrase twice.";
                        return;
                    }
                    dialog.Close(Encoding.UTF8.GetBytes(first.Text));
                };
                removePassphrase.Click += (_, _) => dialog.Close(Array.Empty<byte>());
                back.Click += (_, _) => dialog.Close();
                dialog.Closed += (_, _) => first.Text = repeat.Text = "";
                if (await dialog.ShowDialog<byte[]?>(this) is not { } password) return;
                if (password.Length == 0 && !await Confirm("RemoveProtection", "Remove passphrase",
                    $"Remove the extra passphrase from {saved.Name}?", "Anyone with access to your unlocked account can use this profile.",
                    "Remove passphrase", "danger", default)) return;
                var updated = await Task.Run(() => store.Protect(saved.Id, saved.Generation, password));
                var items = InScope(store.List());
                profiles.ItemsSource = items;
                profiles.SelectedItem = items.Single(p => p.Id == updated.Id);
                SetCurrent(updated);
                ShowStatus(updated.Protected ? "Profile passphrase saved." : "Profile passphrase removed.");
            }
            catch (Exception) { ShowStatus("Unable to change profile protection. Reopen the profile and try again.", true); }
        };
        return new WrapPanel { Children = { setup, protection } };
    }

    private async Task<KubeProfileView?> ShowSetupAsync()
    {
        var paste = Field("Paste", "Paste kubeconfig", "Paste YAML, or choose a file below");
        paste.AcceptsReturn = true;
        paste.IsUndoEnabled = false;
        paste.Height = 95;
        paste.FlowDirection = FlowDirection.LeftToRight;
        var browse = Button("Browse", "Choose file…");
        var folder = Button("Folder", "Folder…");
        var preview = Button("Preview", "Review contexts");
        var manual = Button("Manual", "Enter manually…");
        var warnings = Label("");
        warnings.Classes.Add("danger");
        var cards = new StackPanel { Spacing = 8 };
        var password = SecretField("KeyPassword", "Private key passphrase");
        var protect = SecretField("Passphrase", "New profile passphrase");
        var repeat = SecretField("RepeatPassphrase", "Repeat passphrase");
        var select = new StackPanel
        {
            Spacing = 8, IsVisible = false,
            Children = { cards, Labeled(Label("Private key passphrase (if encrypted)"), password) }
        };
        var inputs = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Label("Use a trusted kubeconfig. Each selected context is saved as a separate local profile."),
                paste, new WrapPanel { Children = { browse, folder, preview, manual } }, select
            }
        };
        var editorPane = new StackPanel { Spacing = 8, IsVisible = false };
        var buildManual = ManualCluster(editorPane);
        var save = Button("Create", "Save locally");
        save.IsEnabled = false;
        save.Classes.Add("accent");
        var close = Button("CancelSetup", "Cancel");
        close.IsCancel = true;
        var back = Button("Back", "Back to import");
        back.IsVisible = false;
        var actions = Row("*,Auto,Auto", back, save, close);
        actions.Margin = new Thickness(0, 8, 0, 0);
        var panel = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        DockPanel.SetDock(warnings, Dock.Bottom);
        panel.Children.Add(warnings);
        var body = new StackPanel
        {
            Spacing = 8, Children =
            {
                inputs, editorPane, Heading("Optional extra protection"),
                Label("Use a separate passphrase to unlock this profile in BoostSSH."),
                Labeled(Label("Profile passphrase"), protect), Labeled(Label("Repeat passphrase"), repeat)
            }
        };
        panel.Children.Add(new ScrollViewer { Content = body, MaxHeight = 470 });
        var dialog = SetupDialog("Set up Kubernetes", panel);
        var choices = new List<Func<ClusterSetup?>>();
        KubeProfileView? last = null;
        dialog.Closing += (_, e) => e.Cancel = !panel.IsEnabled;
        dialog.Closed += (_, _) => { paste.Text = password.Text = protect.Text = repeat.Text = ""; };
        close.Click += (_, _) => dialog.Close(last);

        void ClearPreview()
        {
            cards.Children.Clear();
            choices.Clear();
            select.IsVisible = save.IsEnabled = false;
            warnings.Text = "";
        }
        void Preview(string text)
        {
            ClearPreview();
            try
            {
                var issues = new List<string>();
                var config = KubeConfig.Preview(text.TrimStart('\uFEFF'), issues);
                if (config.Contexts.Length > 500)
                {
                    warnings.Text = "Select a smaller file or paste up to 500 contexts at a time.";
                    return;
                }
                var localProfiles = store.List();
                foreach (var c in config.Contexts)
                {
                    var check = new CheckBox { Content = c.Name, IsChecked = config.Current == c.Name };
                    var replacement = Combo("Replace." + cards.Children.Count, "Existing profile action");
                    var matches = localProfiles.Where(p => p.Contexts.Length == 1 && p.Context == c.Name &&
                        p.Selected.Server == c.Server && !p.Locked).ToList();
                    replacement.ItemsSource = new[] { "Save a copy" }.Concat(matches.Select(p => "Replace " + p.Name)).ToArray();
                    replacement.SelectedIndex = 0;
                    replacement.IsVisible = matches.Count > 0;
                    cards.Children.Add(new StackPanel { Spacing = 4, Children = { check, Label(c.Server + " · " + c.AuthStatus), replacement } });
                    choices.Add(() => check.IsChecked == true
                        ? new ClusterSetup(c, replacement.SelectedIndex > 0 ? matches[replacement.SelectedIndex - 1].Id : null, password.Text,
                            Generation: replacement.SelectedIndex > 0 ? matches[replacement.SelectedIndex - 1].Generation : default)
                        : null);
                }
                select.IsVisible = save.IsEnabled = choices.Count != 0;
                warnings.Text = string.Join(Environment.NewLine, issues.Take(2));
                if (issues.Count > 2) warnings.Text += $" (+{issues.Count - 2} more)";
            }
            catch (Exception) { warnings.Text = "Unable to read this kubeconfig. Check its contents and size."; }
        }
        paste.TextChanging += (_, _) => ClearPreview();
        preview.Click += (_, _) => Preview(paste.Text ?? "");
        browse.Click += async (_, _) =>
        {
            try
            {
                using var chosen = await PickImportFile(dialog, "Choose a kubeconfig", null);
                if (chosen == null) return;
                await using var file = await chosen.Read();
                paste.Text = "";
                Preview(await ReadText(file));
            }
            catch (Exception) { warnings.Text = "Choose a UTF-8 kubeconfig up to 2 MiB."; }
        };
        folder.Click += async (_, _) =>
        {
            var files = new List<LocalFile>();
            try
            {
                var selection = await PickImportFolder(dialog);
                if (selection == null) return;
                await foreach (var entry in selection)
                {
                    if (ConfigName(entry.Name)) files.Add(entry);
                    else entry.Dispose();
                    if (files.Count >= 500) break;
                }
                if (files.Count == 0) throw new InvalidDataException("This folder has no kubeconfig, YAML or JSON files.");
                files.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
                var list = new ListBox { ItemsSource = files.Select(file => file.Name).ToArray(), Height = 285, SelectedIndex = 0 };
                var open = Button("OpenFromFolder", "Review contexts");
                var body = new StackPanel { Spacing = 8, Margin = new Thickness(16), Children = { list, open } };
                var choice = SetupDialog("Choose a kubeconfig", body);
                open.Click += (_, _) => choice.Close(list.SelectedIndex + 1);
                var index = await choice.ShowDialog<int>(dialog);
                if (index == 0) return;
                await using var input = await files[index - 1].Read();
                paste.Text = "";
                Preview(await ReadText(input));
            }
            catch (InvalidDataException e) { warnings.Text = e.Message; }
            catch (Exception) { warnings.Text = "Cannot open the selected folder or file."; }
            finally { foreach (var file in files) file.Dispose(); }
        };
        manual.Click += (_, _) =>
        {
            ClearPreview();
            inputs.IsVisible = false;
            editorPane.IsVisible = back.IsVisible = save.IsEnabled = true;
        };
        back.Click += (_, _) =>
        {
            inputs.IsVisible = true;
            editorPane.IsVisible = back.IsVisible = false;
            ClearPreview();
        };
        save.Click += async (_, _) =>
        {
            try
            {
                if (protect.Text != repeat.Text && !(string.IsNullOrEmpty(protect.Text) && string.IsNullOrEmpty(repeat.Text)))
                    throw new InvalidDataException("The profile passphrases must match.");
                ClusterSetup[] selected = editorPane.IsVisible ? [buildManual()] : choices.Select(c => c()).OfType<ClusterSetup>().ToArray();
                if (selected.Length == 0) throw new InvalidDataException("Select at least one context.");
                panel.IsEnabled = false;
                foreach (var entry in selected)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(entry with { Passphrase = protect.Text });
                    try
                    {
                        last = await Task.Run(() => store.Create(bytes));
                        foreach (var card in cards.Children.OfType<StackPanel>())
                            if (card.Children.FirstOrDefault() is CheckBox check && check.Content as string == entry.Context.Name)
                                check.IsChecked = false;
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                panel.IsEnabled = true;
                dialog.Close(last);
            }
            catch (Exception e)
            {
                warnings.Text = (last != null ? "Earlier profiles were saved. " : "") +
                    (e is InvalidDataException ? e.Message : "Check the credentials and local storage.");
            }
            finally { panel.IsEnabled = true; }
        };
        return await dialog.ShowDialog<KubeProfileView?>(this) ?? last;
    }

    internal static bool ConfigName(string name) => name.ToLowerInvariant() is "config" or "kubeconfig" ||
        Path.GetExtension(name).ToLowerInvariant() is ".kubeconfig" or ".yaml" or ".yml" or ".json";

    internal static async Task<string> ReadText(Stream file, CancellationToken token = default)
    {
        var bytes = new byte[KubeConfig.MaxBytes + 1];
        try
        {
            int count = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (count > KubeConfig.MaxBytes) throw new InvalidDataException("Choose a file up to 2 MiB.");
            return new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF');
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
