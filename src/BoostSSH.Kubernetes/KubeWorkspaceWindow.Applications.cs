using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace BoostSSH.Kubernetes;

internal sealed partial class KubeWorkspaceWindow
{
    private static readonly JsonSerializerOptions HelmJson = new() { WriteIndented = true };
    private static readonly HttpClient ChartSearch = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { MaxResponseContentBufferSize = 2 * 1024 * 1024, Timeout = TimeSpan.FromSeconds(30) };

    // Only the file chooser and the public catalog use desktop services.
    // Keep their I/O separate from the broker's cluster operations.
    internal Func<string, CancellationToken, Task<byte[]>> FindCharts { get; init; } = ChartSearch.GetByteArrayAsync;
    internal Func<CancellationToken, Task<(string Name, byte[] Data)?>>? SelectChart { get; init; }

    private async Task<(string Name, byte[] Data)?> ChooseChart(CancellationToken token)
    {
        var selected = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose a Helm chart archive",
            FileTypeFilter = [new FilePickerFileType("Chart archives") { Patterns = ["*.tgz", "*.tar.gz"] }]
        });
        if (selected.Count == 0) return null;
        using var file = selected[0];
        await using var stream = await file.OpenReadAsync();
        byte[] data = new byte[KubernetesApplications.MaxArchive + 1];
        int count = await stream.ReadAtLeastAsync(data, data.Length, false, token);
        return (file.Name, data[..count]);
    }

    private static TextBlock AppHeading(string text) => new()
    {
        Text = text, FontWeight = FontWeight.SemiBold, FontSize = 16,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
    };

    private static WrapPanel AppActions(params Control[] controls)
    {
        var row = new WrapPanel();
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 6, 4);
            row.Children.Add(control);
        }
        return row;
    }

    private static TextBox AppText(string name, string value = "", string hint = "")
    {
        var field = new TextBox { Text = value, PlaceholderText = hint };
        AutomationProperties.SetName(field, name);
        return field;
    }

    private static string HelmInput(TextBox field) => field.Text?.Trim() ?? "";
    private static string HelmSummary(JsonNode release) =>
        $"{release.Str("namespace")} / {release.Str("name")}  ·  revision {release.Str("version")}  ·  {release["info"].Str("status")}";

    private async Task CommitApplication(string operation, JsonObject request, CancellationToken token)
    {
        string label = (operation == "helm" ? "Helm " : "GitOps ") + request.Str("action");
        string subject = $"{request.Str("namespace")} / {request.Str("name")}";
        token.ThrowIfCancellationRequested();
        await Record(label, subject, "Submitted · verify the outcome if interrupted");
        token.ThrowIfCancellationRequested();
        try { await client.Call(operation, request, lifetime.Token); }
        catch
        {
            await Record(label, subject, "Unconfirmed · check the target before retrying");
            throw;
        }
        await Record(label, subject, "Completed");
    }

    private Control Applications()
    {
        var body = new StackPanel { Spacing = 8 };
        var helm = new StackPanel { Spacing = 8 };
        var browser = new ScrollViewer { Content = body };
        var scope = Namespace;
        var token = view.Token;

        // Keep the selected release stable until the pending operation finishes.
        Button Command(string label, Func<Task> command) => Action(label, async () =>
        {
            if (!body.IsEnabled) return;
            body.IsEnabled = false;
            try { await command(); }
            finally { body.IsEnabled = true; }
        });

        Task<JsonNode?> Run(JsonObject request) => client.Call("helm", request, token);

        void Replace(params Control[] controls)
        {
            helm.Children.Clear();
            foreach (var control in controls) helm.Children.Add(control);
        }

        async Task Releases()
        {
            var list = await Run(KubernetesApplications.Helm("list", scope));
            var items = list.Items().OfType<JsonObject>().ToArray();
            Replace(new TextBlock { Text = items.Length == 0 ? "No Helm releases found." : "Select a release to view and manage it." });
            foreach (var item in items)
                helm.Children.Add(Command(HelmSummary(item),
                    () => Details(item.Str("namespace"), item.Str("name"))));
        }

        async Task Details(string ns, string name)
        {
            var release = (await Run(KubernetesApplications.Helm("get", ns, name)))?.AsObject()
                ?? throw new InvalidDataException("This release is no longer available.");
            var info = release["info"];
            var chart = release["chart"]?["metadata"];
            var output = AppText("Release details");
            output.IsReadOnly = output.AcceptsReturn = true;
            output.MinHeight = 130;
            output.MaxHeight = 420;
            output.TextWrapping = TextWrapping.Wrap;
            var rollback = new NumericUpDown
            {
                Minimum = 1, Maximum = int.MaxValue, Increment = 1, Value = 1, Width = 125, FormatString = "0"
            };
            AutomationProperties.SetName(rollback, "Target revision");

            async Task Change(string action)
            {
                int revision = decimal.ToInt32(rollback.Value ?? 0);
                var request = KubernetesApplications.Change(release, action, revision);
                string question = action == "rollback" ? $"Roll back to revision {revision}?" : "Uninstall this release?";
                if (!await Confirm(question, profile.Name + "\n" + HelmSummary(release))) return;
                await CommitApplication("helm", request, token);
                token.ThrowIfCancellationRequested();
                Replace(new TextBlock { Text = "Request completed. Refresh releases to see the current status." });
                Status($"Helm {action} completed for {ns} / {name}.");
            }

            Replace(AppHeading(HelmSummary(release)),
                new TextBlock { Text = $"Chart {chart.Str("name")} {chart.Str("version")}   ·   Application {chart.Str("appVersion")}" },
                AppActions(Command("Manifests", async () =>
                {
                    var result = await client.Call("format",
                        new() { ["text"] = release.Str("manifest"), ["mask"] = true }, token);
                    output.Text = result?.GetValue<string>() ?? "";
                }), Command("Values…", async () =>
                {
                    if (await Confirm("Reveal Helm values?", "Values may contain passwords and other credentials."))
                        output.Text = release["config"]?.ToJsonString(HelmJson) ?? "{}";
                }), Command("Release notes", () =>
                {
                    output.Text = info.Str("notes");
                    return Task.CompletedTask;
                }), Command("History", async () =>
                {
                    var revisions = await Run(KubernetesApplications.Helm("history", ns, name));
                    output.Text = string.Join("\n\n", revisions.Items().Select(r => HelmSummary(r) + "\n" + r["info"].Str("description")));
                })), output,
                AppActions(Command("Upgrade…", async () =>
                {
                    if (await Confirm("Edit Helm values?", "The upgrade editor loads current release values. They can include credentials."))
                        Editor(release);
                }), new TextBlock { Text = "Target revision", VerticalAlignment = VerticalAlignment.Center }, rollback,
                    Command("Roll back…", () => Change("rollback")), Command("Uninstall…", () => Change("uninstall"))));
        }

        void Editor(JsonObject? current, JsonObject? draft = null)
        {
            bool upgrade = current != null;
            string action = upgrade ? "upgrade" : "install";
            var meta = current?["chart"]?["metadata"];
            var name = AppText("Release name", current.Str("name"));
            var ns = AppText("Release namespace", upgrade ? current.Str("namespace") : scope == "" ? "default" : scope);
            name.IsReadOnly = ns.IsReadOnly = upgrade;
            var chart = AppText("Chart", meta.Str("name"), "Chart name, HTTPS archive URL or oci:// reference");
            var repository = AppText("Chart repository", hint: "HTTPS repository for a chart name");
            var version = AppText("Chart version", meta.Str("version"), "Repository default");
            var values = AppText("Values YAML", current?["config"]?.ToJsonString(HelmJson) ?? "{}");
            values.AcceptsReturn = true;
            values.MinHeight = 130;
            values.MaxHeight = 350;
            var username = AppText("Repository username", hint: "Optional");
            var secret = AppText("Repository password or token", hint: "Optional");
            secret.PasswordChar = '●';
            if (draft != null)
            {
                if (!upgrade)
                {
                    name.Text = draft.Str("name");
                    ns.Text = draft.Str("namespace");
                }
                chart.Text = draft.Str("chart");
                repository.Text = draft.Str("repository");
                version.Text = draft.Str("version");
                values.Text = draft.Str("values");
            }
            chart.TextChanged += (_, _) => secret.Text = "";
            repository.TextChanged += (_, _) => secret.Text = "";
            var archiveName = new TextBlock { TextWrapping = TextWrapping.Wrap };
            string archive = "";
            var search = AppText("Search Artifact Hub", hint: "Chart name");
            search.Width = 220;
            var matches = new StackPanel { Spacing = 4 };

            async Task SaveDraft()
            {
                var saved = KubernetesApplications.Helm(action, HelmInput(ns), HelmInput(name));
                saved["chart"] = chart.Text;
                saved["repository"] = repository.Text;
                saved["version"] = version.Text;
                saved["values"] = values.Text;
                saved["archiveName"] = archive == "pending" ? draft.Str("archiveName") : archiveName.Text;
                if (current != null) saved["reviewedRelease"] = current["reviewedRelease"]?.DeepClone();
                if (JsonSerializer.SerializeToUtf8Bytes(saved).Length > 512 * 1024)
                    throw new InvalidDataException("This Helm draft is too large to save.");
                if (Preferences["helmDraft"] != null && !await Confirm("Replace the saved Helm draft?",
                        "Only one draft is saved per connection. Chart archives and repository credentials are excluded.")) return;
                token.ThrowIfCancellationRequested();
                var previous = Preferences["helmDraft"];
                Preferences["helmDraft"] = saved;
                try { await SavePreferences(); }
                catch
                {
                    if (previous == null) Preferences.Remove("helmDraft");
                    else Preferences["helmDraft"] = previous;
                    throw;
                }
                draft = saved;
                Status("Draft saved on this device. Reselect local archives before previewing.");
            }

            void SetArchive(string encoded, string label)
            {
                archive = encoded;
                archiveName.Text = label;
                chart.IsEnabled = repository.IsEnabled = version.IsEnabled =
                    username.IsEnabled = secret.IsEnabled = archive.Length == 0;
                username.Text = secret.Text = "";
            }

            if (draft.Str("archiveName") != "")
                SetArchive("pending", $"Reselect {draft.Str("archiveName")} before previewing.");

            async Task PickArchive()
            {
                var selected = await (SelectChart ?? ChooseChart)(token);
                if (selected is not { } file) return;
                if (file.Data.Length is 0 or > KubernetesApplications.MaxArchive)
                    throw new InvalidDataException("Choose a nonempty chart archive up to 3 MiB.");
                SetArchive(Convert.ToBase64String(file.Data), file.Name);
            }

            async Task Find()
            {
                matches.Children.Clear();
                string term = HelmInput(search);
                if (term.Length is < 1 or > 200) throw new InvalidDataException("Enter a chart name.");
                var url = "https://artifacthub.io/api/v1/packages/search?kind=0&limit=20&ts_query_web=" + Uri.EscapeDataString(term);
                var data = await FindCharts(url, token);
                foreach (var hit in JsonNode.Parse(data)?["packages"].Items().OfType<JsonObject>().Take(20) ?? [])
                {
                    string source = hit["repository"].Str("url");
                    if (!KubernetesApplications.Source(source, httpsOnly: true)) continue;
                    string title = hit.Str("name"), releaseVersion = hit.Str("version");
                    matches.Children.Add(Command($"{title} {releaseVersion}  ·  {source}", () =>
                    {
                        SetArchive("", "");
                        chart.Text = title;
                        version.Text = releaseVersion;
                        repository.Text = source;
                        matches.Children.Clear();
                        return Task.CompletedTask;
                    }));
                }
                if (matches.Children.Count == 0) matches.Children.Add(new TextBlock { Text = "No matching HTTPS charts found." });
            }

            JsonObject Request()
            {
                if (archive == "pending") throw new InvalidDataException("Reselect the chart archive or choose a repository.");
                var request = KubernetesApplications.Helm(action, HelmInput(ns), HelmInput(name));
                request["values"] = values.Text ?? "{}";
                request["dryRun"] = true;
                if (archive != "") request["archive"] = archive;
                else
                {
                    request["chart"] = HelmInput(chart);
                    request["repository"] = HelmInput(repository);
                    request["version"] = HelmInput(version);
                    request["username"] = username.Text;
                    request["password"] = secret.Text;
                }
                KubernetesApplications.ValidateChart(request);
                return request;
            }

            async Task<JsonArray> Documents(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return [];
                return (await client.Call("validate", new() { ["text"] = text }, token))?.AsArray()
                    ?? throw new InvalidDataException("Unable to review rendered resources.");
            }

            async Task Preview()
            {
                var frozen = Request();
                var review = (await Run(frozen))?.AsObject() ?? throw new InvalidDataException("No Helm preview returned.");
                var change = KubernetesApplications.ReviewedChart(frozen, review, current);
                string summary = KubernetesApplications.Changes(await Documents(review.Str("beforeManifest")),
                    await Documents(review.Str("manifest")), frozen.Str("namespace"));
                string details = $"{profile.Name} / {frozen.Str("namespace")} / {frozen.Str("name")}\n" +
                                 $"Chart   {(archive == "" ? frozen.Str("chart") : archiveName.Text)}\n" +
                                 $"Repository   {frozen.Str("repository")}\n\n{summary}";
                token.ThrowIfCancellationRequested();
                if (!await Confirm(upgrade ? "Upgrade this release?" : "Install this release?", details)) return;
                token.ThrowIfCancellationRequested();
                if (!JsonNode.DeepEquals(frozen, Request()))
                    throw new InvalidDataException("The chart settings changed. Preview the changes again.");
                await CommitApplication("helm", change, token);
                token.ThrowIfCancellationRequested();
                secret.Text = "";
                Replace(new TextBlock { Text = "Release saved. Refresh releases to see the current status." });
                if (draft != null && ReferenceEquals(Preferences["helmDraft"], draft))
                {
                    Preferences.Remove("helmDraft");
                    await SavePreferences();
                }
                Status($"Helm {action} completed for {change.Str("name")}.");
            }

            Replace(AppHeading(upgrade ? "Upgrade release" : "Install chart"),
                new TextBlock { Text = "Release name" }, name, new TextBlock { Text = "Namespace" }, ns,
                new TextBlock { Text = "Chart" }, chart,
                new TextBlock { Text = "Repository URL" }, repository,
                new TextBlock { Text = "Chart version" }, version,
                AppActions(Command("Choose local archive…", PickArchive),
                    Command("Use repository", () => { SetArchive("", ""); return Task.CompletedTask; })), archiveName,
                AppActions(search, Command("Find on Artifact Hub", Find)), matches,
                new TextBlock { Text = "Values YAML" }, values,
                new TextBlock { Text = "Repository username" }, username,
                new TextBlock { Text = "Repository password or token" }, secret,
                AppActions(Command("Preview changes…", Preview), Command("Save draft", SaveDraft),
                    Command("Cancel", () => { Replace(); return Task.CompletedTask; })));
        }

        async Task Resume()
        {
            if (Preferences["helmDraft"] is not JsonObject draft)
            {
                Status("No Helm draft saved for this connection.");
                return;
            }
            if (!await Confirm("Open this Helm draft?", $"{draft.Str("namespace")} / {draft.Str("name")}\n" +
                    "The local draft may contain sensitive chart values.")) return;
            JsonObject? existing = null;
            if (draft.Str("action") == "upgrade")
            {
                existing = (await Run(KubernetesApplications.Helm("get", draft.Str("namespace"), draft.Str("name"))))?.AsObject();
                if (existing?["reviewedRelease"] == null || !JsonNode.DeepEquals(existing["reviewedRelease"], draft["reviewedRelease"]))
                    throw new InvalidDataException("This release changed since the draft was saved. Review the current release first.");
            }
            Editor(existing, draft);
        }

        Button Link(string label, string group, string resource) => Command(label, async () =>
        {
            var available = WorkspaceResources.Discover(await client.Call("discover", new(), token));
            token.ThrowIfCancellationRequested();
            if (!available.Any(k => k.Group == group && k.Resource == resource))
                throw new InvalidDataException($"{label} are unavailable. Check the controller installation and your permissions.");
            await Browse(group, resource);
        });
        body.Children.Add(AppHeading("Helm"));
        body.Children.Add(AppActions(Command("Load releases", Releases),
            Command("Install chart…", () => { Editor(null); return Task.CompletedTask; }), Command("Open draft…", Resume)));
        body.Children.Add(helm);
        body.Children.Add(AppHeading("Argo CD"));
        body.Children.Add(AppActions(Link("Applications", "argoproj.io", "applications"),
            Link("Application sets", "argoproj.io", "applicationsets")));
        body.Children.Add(AppHeading("Flux"));
        body.Children.Add(AppActions(Link("Kustomizations", "kustomize.toolkit.fluxcd.io", "kustomizations"),
            Link("Helm releases", "helm.toolkit.fluxcd.io", "helmreleases"),
            Link("Git repositories", "source.toolkit.fluxcd.io", "gitrepositories"),
            Link("OCI repositories", "source.toolkit.fluxcd.io", "ocirepositories"),
            Link("Storage buckets", "source.toolkit.fluxcd.io", "buckets")));
        return browser;
    }

    private Control GitOpsTools(JsonObject target, JsonObject resource)
    {
        bool argo = KubernetesApplications.IsArgo(target);
        if (!argo && !KubernetesApplications.IsFlux(target)) return new StackPanel { IsVisible = false };
        var body = new StackPanel { Spacing = 6 };
        var token = lifetime.Token;
        var output = new StackPanel { Spacing = 4 };

        Button Change(string label, string op, string revision = "") => Action(label, async () =>
        {
            var request = KubernetesApplications.GitChange(target, op, revision);
            string details = $"{profile.Name} / {target.Str("namespace")} / {target.Str("name")}";
            if (revision.Length > 0) details += $"\nRevision {revision}";
            if (!await Confirm(label.TrimEnd('…') + "?", details)) return;
            await CommitApplication("operation", request, token);
            token.ThrowIfCancellationRequested();
            body.IsEnabled = false;
            Status("Request sent. Refresh the resource to see the latest state.");
        });

        Task Inventory()
        {
            output.Children.Clear();
            foreach (var item in KubernetesApplications.Inventory(resource, argo)
                         .OrderBy(i => i.Str("kind")).ThenBy(i => i.Str("name")))
            {
                string label = $"{item.Str("kind")}   {item.Str("namespace")} / {item.Str("name")}";
                output.Children.Add(Action(label, async () =>
                {
                    var discovery = WorkspaceResources.Discover(await client.Call("discover", new(), token));
                    var kind = discovery.Where(k => k.Group == item.Str("group") && k.Kind == item.Str("kind"))
                        .OrderByDescending(k => k.Version == item.Str("version")).FirstOrDefault();
                    if (kind == null) throw new InvalidDataException("This API is not available to the current account.");
                    var child = kind.Request(item.Str("namespace") is { Length: > 0 } ns ? ns : target.Str("namespace"));
                    child["name"] = item.Str("name");
                    await Inspect(child, token);
                }));
            }
            if (output.Children.Count == 0) output.Children.Add(new TextBlock { Text = "The controller has not reported any resources." });
            return Task.CompletedTask;
        }

        Task History()
        {
            output.Children.Clear();
            foreach (var item in (resource["status"]?["history"]).Items().OfType<JsonObject>().Reverse())
            {
                var revision = item.Str("revision");
                output.Children.Add(new SelectableTextBlock
                {
                    Text = $"Deployment {item.Str("id")}  ·  {item.Str("deployedAt")}  ·  {revision}",
                    TextWrapping = TextWrapping.Wrap
                });
                if (revision != "") output.Children.Add(Change("Sync deployment " + item.Str("id") + "…", "sync", revision));
            }
            if (output.Children.Count == 0) output.Children.Add(new TextBlock { Text = "No deployment history reported by Argo CD." });
            return Task.CompletedTask;
        }

        bool suspended = resource["spec"].Str("suspend").Equals("true", StringComparison.OrdinalIgnoreCase);
        body.Children.Add(argo
            ? AppActions(Action("Resource inventory", Inventory), Action("Deployment history", History),
                Change("Sync…", "sync"), Change("Refresh application…", "refresh"), Change("Hard refresh…", "hardRefresh"))
            : AppActions(Action("Resource inventory", Inventory), Change("Reconcile…", "reconcile"),
                suspended ? Change("Resume…", "unsuspend") : Change("Suspend…", "suspend")));
        body.Children.Add(new ScrollViewer { Content = output, MaxHeight = 240 });
        return body;
    }
}
