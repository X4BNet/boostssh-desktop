using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class KubernetesApplicationsUiTests
{
    private sealed class Fixture : IKubeProfiles, IDisposable
    {
        private readonly KubeWorkspaceWindow window;
        internal readonly List<JsonObject> Helm = [];
        internal readonly List<JsonObject> Requests = [];
        internal JsonObject Saved = new();
        internal JsonObject? Controller;
        internal bool FailSave, NoDetails, NoReleases, FailWrite, Stale, MissingManifest, MissingPreview;
        internal bool Sparse, ChangedIdentity;
        internal string Charts = """{"packages":[]}""";
        internal string? SearchUrl;
        internal byte[]? Archive;
        private static JsonObject Release() => JsonNode.Parse("""
            {"name":"widget","namespace":"atlas","version":3,"manifest":"demo",
             "config":{"color":"blue"},"chart":{"metadata":{"name":"chart","version":"1.2.3"}},
             "info":{"status":"deployed","notes":"Helm test notes","description":"deployed"},
             "reviewedRelease":{"name":"sh.helm.release.v1.widget.v3","uid":"original","resourceVersion":"23"}}
            """)!.AsObject();

        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public void Close() { }
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            JsonNode result = new JsonObject();
            if (message.Operation == "preferences")
            {
                if (FailSave && message.Args["save"] != null)
                    return Task.FromResult(new WorkspaceFrame("error", Error: "Fixture could not save settings."));
                if (message.Args["save"] is JsonObject save) Saved = save.Copy();
                result = Saved.Copy();
            }
            if (message.Operation == "helm")
            {
                var request = message.Args;
                Helm.Add(request.Copy());
                if (FailWrite && request.Str("dryRun").Equals("false", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new WorkspaceFrame("error", Error: "Update interrupted."));
                if ((NoDetails && request.Str("action") == "get") ||
                    (MissingPreview && request.Str("dryRun").Equals("true", StringComparison.OrdinalIgnoreCase)))
                    return Task.FromResult(new WorkspaceFrame("result"));
                result = request.Str("action") switch
                {
                    "list" when NoReleases => new JsonArray(),
                    "list" or "history" => new JsonArray(Release()),
                    "get" when Sparse => JsonNode.Parse("""{"name":"widget","namespace":"atlas","version":3}""")!,
                    "get" => Release(),
                    _ => new JsonObject
                    {
                        ["chartDigest"] = new string('a', 64), ["reviewedRevision"] = Stale ? 4 : 3,
                        ["reviewedRelease"] = Release()["reviewedRelease"]!.DeepClone(), ["manifest"] = "demo"
                    }
                };
                if (request.Str("action") == "get" && ChangedIdentity)
                    result["reviewedRelease"]!["uid"] = "new";
            }
            if (Controller != null)
            {
                switch (message.Operation)
                {
                    case "discover":
                        result = JsonNode.Parse("""
                            {"resources":[
                              {"kind":"Application","group":"argoproj.io","resource":"applications","version":"v1alpha1","namespaced":true,"verbs":["list"]},
                              {"kind":"Kustomization","group":"kustomize.toolkit.fluxcd.io","resource":"kustomizations","version":"v1","namespaced":true,"verbs":["list"]},
                              {"kind":"Service","group":"","resource":"services","version":"v1","namespaced":true,"verbs":["list"]}
                            ]}
                            """)!;
                        break;
                    case "list": result = new JsonObject { ["items"] = new JsonArray(Controller.Copy()) }; break;
                    case "get":
                        result = message.Args.Str("resource") == "services"
                            ? JsonNode.Parse("""{"kind":"Service","metadata":{"name":"public","namespace":"atlas","uid":"public-service","resourceVersion":"5"}}""")!
                            : Controller.Copy();
                        break;
                    case "operation": Requests.Add(message.Args.Copy()); break;
                }
            }
            if (message.Operation == "format" && Sparse) return Task.FromResult(new WorkspaceFrame("result"));
            if (message.Operation == "format") result = "masked";
            if (message.Operation == "validate" && MissingManifest) return Task.FromResult(new WorkspaceFrame("result"));
            if (message.Operation == "validate")
                result = JsonNode.Parse("""[{"kind":"Secret","metadata":{"name":"a"},"data":{"value":"excluded"}}]""")!;
            return Task.FromResult(new WorkspaceFrame("result", result));
        }

        internal Fixture()
        {
            window = new(new WorkspaceClient(this, Guid.NewGuid()), new(Guid.NewGuid(), "Sample", "test", "atlas", "Auto"),
                "https://example.invalid", "Direct")
            {
                SelectChart = _ => Task.FromResult<(string, byte[])?>(Archive is null ? null : ("demo.tgz", Archive)),
                FindCharts = (url, _) =>
                {
                    SearchUrl = url;
                    return Task.FromResult(System.Text.Encoding.UTF8.GetBytes(Charts));
                }
            };
            window.Show();
            Pump();
            Click("Applications");
        }

        private static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        internal void Click(string label)
        {
            var button = window.OwnedWindows.Reverse().Append(window).Select(w =>
                w.GetVisualDescendants().OfType<Button>().LastOrDefault(b => b.Content?.ToString() == label))
                .First(b => b != null)!;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        internal string Dialog() => window.OwnedWindows.Last().GetVisualDescendants().OfType<TextBox>().First().Text!;
        internal string DetailError() => window.OwnedWindows.Last().OwnedWindows.Last()
            .GetVisualDescendants().OfType<TextBox>().First().Text!;
        internal bool DetailsContain(string text) => window.OwnedWindows.Last()
            .GetVisualDescendants().OfType<TextBlock>().Any(c => c.Text == text);
        internal void AllNamespaces()
        {
            window.GetVisualDescendants().OfType<ComboBox>().Single(
                c => c.Items.Contains("All namespaces")).SelectedIndex = 0;
            Pump();
        }
        internal string Status => window.GetVisualDescendants().OfType<TextBlock>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "Workspace.State").Text!;
        internal int Dialogs => window.OwnedWindows.Count;

        internal void OpenController(string kind, JsonObject status, bool suspend = false)
        {
            Controller = new()
            {
                ["kind"] = kind,
                ["metadata"] = new JsonObject { ["name"] = "fixture", ["namespace"] = "atlas", ["uid"] = "uid", ["resourceVersion"] = "4" },
                ["spec"] = new JsonObject { ["suspend"] = suspend },
                ["status"] = status
            };
            Click(kind == "Application" ? "Applications" : "Kustomizations");
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .Single(l => AutomationProperties.GetAutomationId(l) == "Workspace.List");
            list.SelectedIndex = 0;
            Pump();
            Click("Details");
        }
        internal TextBox Field(string name) => window.GetVisualDescendants().OfType<TextBox>()
            .Single(c => AutomationProperties.GetName(c) == name);
        internal void OpenRelease()
        {
            Click("Load releases");
            Click("atlas / widget  ·  revision 3  ·  deployed");
        }
        public void Dispose()
        {
            window.Close();
            Pump();
        }
    }

    [AvaloniaFact]
    public void SparseReleasesRemainReadableAndCannotBeChangedWithoutReview()
    {
        using var f = new Fixture { Sparse = true };
        f.OpenRelease();
        f.Click("Values…");
        f.Click("Confirm");
        Assert.Equal("{}", f.Field("Release details").Text);
        f.Click("Manifests");
        Assert.Empty(f.Field("Release details").Text!);
        f.Click("Uninstall…");
        Assert.Contains("Refresh", f.Status);
        Assert.DoesNotContain(f.Helm, r => r.Str("action") == "uninstall");
        f.Click("Upgrade…");
        f.Click("Confirm");
        Assert.Empty(f.Field("Chart").Text!);
        Assert.Equal("{}", f.Field("Values YAML").Text);
        f.Click("Save draft");
        f.Click("Cancel");
        f.Click("Open draft…");
        f.Click("Confirm");
        Assert.Contains("release changed", f.Status);
    }

    [AvaloniaFact]
    public void FirstFailedDraftSaveDoesNotCreateAPhantomDraft()
    {
        using var f = new Fixture();
        f.AllNamespaces();
        f.Click("Install chart…");
        Assert.Equal("default", f.Field("Release namespace").Text);
        f.Field("Values YAML").Text = new string('d', 512 * 1024);
        f.Click("Save draft");
        Assert.Contains("too large", f.Status);
        Assert.Null(f.Saved["helmDraft"]);
        f.Field("Values YAML").Text = "{}";
        f.FailSave = true;
        f.Click("Save draft");
        Assert.Contains("could not save", f.Status);
        f.FailSave = false;
        f.Click("Save draft");
        Assert.Equal(0, f.Dialogs);
        Assert.Equal("default", f.Saved["helmDraft"].Str("namespace"));
    }

    [AvaloniaFact]
    public void HelmDetailConsentAndRevisionBinding()
    {
        using var f = new Fixture();
        f.OpenRelease();
        f.Click("Manifests");
        Assert.Equal("masked", f.Field("Release details").Text);
        f.Click("Values…");
        f.Click("Cancel");
        Assert.Equal("masked", f.Field("Release details").Text);
        f.Click("Values…");
        f.Click("Confirm");
        Assert.Contains("blue", f.Field("Release details").Text);
        f.Click("Release notes");
        Assert.Equal("Helm test notes", f.Field("Release details").Text);
        f.Click("History");
        Assert.Contains("revision 3", f.Field("Release details").Text);
        f.Click("Uninstall…");
        f.Click("Cancel");
        Assert.DoesNotContain(f.Helm, r => r.Str("action") == "uninstall");
        f.Click("Roll back…");
        f.Click("Confirm");
        var write = Assert.Single(f.Helm, r => r.Str("action") == "rollback");
        Assert.Equal("original", write["expectedRelease"].Str("uid"));
        Assert.Equal("3", write.Str("expectedRevision"));
        Assert.Equal("1", write.Str("revision"));
    }

    [AvaloniaFact]
    public void HelmInstallReviewsAndMasksBeforeSubmission()
    {
        using var f = new Fixture();
        f.Click("Install chart…");
        f.Field("Release name").Text = "widget";
        f.Field("Chart").Text = "https://example.invalid/chart.tgz";
        f.Click("Preview changes…");
        Assert.Contains("Create", f.Dialog());
        Assert.DoesNotContain("excluded", f.Dialog());
        Assert.True(Assert.Single(f.Helm)["dryRun"]!.GetValue<bool>());
        f.Click("Confirm");
        Assert.Equal(2, f.Helm.Count);
        Assert.False(f.Helm[1]["dryRun"]!.GetValue<bool>());
        Assert.Equal(new string('a', 64), f.Helm[1].Str("expectedChartDigest"));
        Assert.Contains(f.Saved["history"].Items(), item => item.Str("outcome") == "Completed");
    }

    [AvaloniaFact]
    public void HelmUpgradeRestoresLocalDraftWithoutRepositoryCredentials()
    {
        using var f = new Fixture();
        f.OpenRelease();
        f.Click("Upgrade…");
        f.Click("Confirm");
        Assert.True(f.Field("Release name").IsReadOnly);
        Assert.True(f.Field("Release namespace").IsReadOnly);
        f.Field("Chart repository").Text = "https://example.invalid/repository";
        f.Field("Repository password or token").Text = "synthetic-only";
        f.Field("Values YAML").Text = "count: 42";
        f.Click("Save draft");
        Assert.DoesNotContain("synthetic-only", f.Saved.ToJsonString());
        f.Click("Cancel");
        f.Click("Open draft…");
        f.Click("Confirm");
        Assert.Equal("count: 42", f.Field("Values YAML").Text);
        Assert.True(string.IsNullOrEmpty(f.Field("Repository password or token").Text));
        f.Click("Preview changes…");
        f.Click("Confirm");
        var applied = f.Helm.Last();
        Assert.Equal("upgrade", applied.Str("action"));
        Assert.Equal("original", applied["expectedRelease"].Str("uid"));
        Assert.Null(f.Saved["helmDraft"]);
    }

    [AvaloniaFact]
    public void ArchiveCancellationReselectionAndExplicitSubmission()
    {
        using var f = new Fixture();
        f.Click("Open draft…");
        Assert.Contains("No Helm draft", f.Status);
        f.Click("Install chart…");
        f.Field("Release name").Text = "demo";
        f.Click("Choose local archive…");
        Assert.True(f.Field("Chart").IsEnabled);
        f.Archive = [];
        f.Click("Choose local archive…");
        Assert.Contains("nonempty", f.Status);
        f.Archive = new byte[KubernetesApplications.MaxArchive + 1];
        f.Click("Choose local archive…");
        Assert.True(f.Field("Chart").IsEnabled);
        f.Archive = [0, 1, 2];
        f.Click("Choose local archive…");
        Assert.False(f.Field("Chart").IsEnabled);
        f.Click("Save draft");
        f.Click("Cancel");
        f.Click("Open draft…");
        f.Click("Cancel");
        f.Click("Open draft…");
        f.Click("Confirm");
        f.Click("Preview changes…");
        Assert.Contains("Reselect", f.Status);
        Assert.Empty(f.Helm);
        f.Click("Save draft");
        f.Click("Confirm");
        Assert.Equal("demo.tgz", f.Saved["helmDraft"].Str("archiveName"));
        f.Click("Use repository");
        Assert.True(f.Field("Chart").IsEnabled);
        f.Click("Choose local archive…");
        f.Click("Preview changes…");
        f.Click("Cancel");
        Assert.Equal("AAEC", Assert.Single(f.Helm).Str("archive"));
        f.Click("Preview changes…");
        f.Click("Confirm");
        Assert.Equal("AAEC", f.Helm.Last().Str("archive"));
    }

    [AvaloniaFact]
    public void ChartResultsFilterOutInsecureSourcesAndClearCredentialsOnSelection()
    {
        using var f = new Fixture();
        f.Click("Install chart…");
        f.Click("Find on Artifact Hub");
        Assert.Null(f.SearchUrl);
        f.Field("Search Artifact Hub").Text = "test & color";
        f.Click("Find on Artifact Hub");
        Assert.Contains("test%20%26%20color", f.SearchUrl);
        f.Field("Repository password or token").Text = "local-only";
        f.Charts = """
            {"packages":[{"name":"insecure","repository":{"url":"http://example.invalid"}},
            {"name":"widget","version":"2.0.1","repository":{"url":"https://example.invalid/charts"}}]}
            """;
        f.Click("Find on Artifact Hub");
        f.Click("widget 2.0.1  ·  https://example.invalid/charts");
        Assert.Equal("widget", f.Field("Chart").Text);
        Assert.Equal("2.0.1", f.Field("Chart version").Text);
        Assert.Equal("https://example.invalid/charts", f.Field("Chart repository").Text);
        Assert.True(string.IsNullOrEmpty(f.Field("Repository password or token").Text));
        f.Charts = "{}";
        f.Click("Find on Artifact Hub");
        f.Charts = "null";
        f.Click("Find on Artifact Hub");
        f.Field("Search Artifact Hub").Text = new string('a', 201);
        f.Click("Find on Artifact Hub");
        Assert.Contains("Enter a chart name", f.Status);
        Assert.Empty(f.Helm);
    }

    [AvaloniaFact]
    public void StaleChangesAndUnconfirmedWritesNeverReplay()
    {
        using var f = new Fixture();
        f.OpenRelease();
        f.Click("Upgrade…");
        f.Click("Cancel");
        f.Click("Upgrade…");
        f.Click("Confirm");
        f.Field("Chart repository").Text = "https://charts.example.invalid";
        f.Stale = true;
        f.Click("Preview changes…");
        Assert.Contains("changed", f.Status);
        Assert.Equal(0, f.Dialogs);
        f.Stale = false;
        f.MissingPreview = true;
        f.Click("Preview changes…");
        Assert.Contains("No Helm preview", f.Status);
        f.MissingPreview = false;
        f.MissingManifest = true;
        f.Click("Preview changes…");
        Assert.Contains("Unable to review", f.Status);
        f.MissingManifest = false;
        f.Click("Preview changes…");
        f.Field("Values YAML").Text = "count: 3";
        f.Click("Confirm");
        Assert.Contains("settings changed", f.Status);
        f.FailWrite = true;
        f.Click("Preview changes…");
        f.Click("Confirm");
        Assert.Contains("interrupted", f.Status);
        Assert.Single(f.Helm, h => h["dryRun"]?.GetValue<bool>() == false);
        Assert.Contains(f.Saved["history"].Items(), row => row.Str("outcome").StartsWith("Unconfirmed", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void DraftReplacementRequiresConsentAndRetainsTheLastSuccessfulSave()
    {
        using var f = new Fixture();
        f.Click("Install chart…");
        f.Field("Release name").Text = "first";
        f.Click("Save draft");
        f.Field("Release name").Text = "second";
        f.Click("Save draft");
        f.Click("Cancel");
        Assert.Equal("first", f.Saved["helmDraft"].Str("name"));
        f.FailSave = true;
        f.Click("Save draft");
        f.Click("Confirm");
        Assert.Contains("could not save", f.Status);
        f.FailSave = false;
        f.Click("Save draft");
        f.Click("Confirm");
        Assert.Equal("second", f.Saved["helmDraft"].Str("name"));
        f.Click("Cancel");
        f.Click("Open draft…");
        f.Click("Confirm");
        Assert.Equal("second", f.Field("Release name").Text);
    }

    [AvaloniaFact]
    public void DisappearedReleaseStopsDetailAndDraftReview()
    {
        using var f = new Fixture { NoReleases = true };
        f.Click("Load releases");
        f.NoReleases = false;
        f.NoDetails = true;
        f.OpenRelease();
        Assert.Contains("no longer available", f.Status);
        f.NoDetails = false;
        f.OpenRelease();
        f.Click("Upgrade…");
        f.Click("Confirm");
        f.Click("Save draft");
        f.Click("Cancel");
        f.NoDetails = true;
        f.Click("Open draft…");
        f.Click("Confirm");
        Assert.Contains("release changed", f.Status);
        f.NoDetails = false;
        f.ChangedIdentity = true;
        f.Click("Open draft…");
        f.Click("Confirm");
        Assert.Contains("release changed", f.Status);
    }

    [AvaloniaFact]
    public void UnavailableInventoryAndEmptyHistoryAreExplained()
    {
        using var f = new Fixture();
        f.OpenController("Application", JsonNode.Parse("""
            {"resources":[{"name":"unknown","kind":"Uninstalled","namespace":"atlas"}]}
            """)!.AsObject());
        f.Click("Deployment history");
        Assert.True(f.DetailsContain("No deployment history reported by Argo CD."));
        f.Click("Resource inventory");
        f.Click("Uninstalled   atlas / unknown");
        Assert.Contains("API is not available", f.DetailError());
        Assert.Empty(f.Requests);
    }

    [AvaloniaFact]
    public void FluxInventoryWithNoExplicitNamespaceCanOpenTheChild()
    {
        using var f = new Fixture();
        f.OpenController("Kustomization", JsonNode.Parse("""
            {"inventory":{"entries":[{"id":"_public__Service","v":"v1"}]}}
            """)!.AsObject());
        f.Click("Resource inventory");
        f.Click("Service    / public");
        Assert.Equal(2, f.Dialogs);
        Assert.Empty(f.Requests);
    }

    [AvaloniaFact]
    public void ArgoHistoryAndInventoryDriveScopedActions()
    {
        using var f = new Fixture();
        f.Click("Application sets");
        Assert.Contains("unavailable", f.Status);
        f.OpenController("Application", JsonNode.Parse("""
            {"resources":[{"name":"public","kind":"Service","namespace":"atlas"}],
             "history":[{"id":"8","revision":"abc123"},{"id":"7"}]}
            """)!.AsObject());
        f.Click("Resource inventory");
        f.Click("Service   atlas / public");
        Assert.Equal(2, f.Dialogs);
        f.Click("Deployment history");
        f.Click("Hard refresh…");
        f.Click("Cancel");
        Assert.Empty(f.Requests);
        f.Click("Sync deployment 8…");
        f.Click("Confirm");
        var request = Assert.Single(f.Requests);
        Assert.Equal("abc123", request.Str("targetRevision"));
        Assert.Equal("4", request.Str("resourceVersion"));
    }

    [AvaloniaTheory]
    [InlineData(false, "Suspend…", "suspend")]
    [InlineData(true, "Resume…", "unsuspend")]
    [InlineData(false, "Reconcile…", "reconcile")]
    public void FluxControlsUseTheCurrentResource(bool suspended, string button, string expected)
    {
        using var f = new Fixture();
        f.OpenController("Kustomization", new(), suspended);
        f.Click("Resource inventory");
        f.Click(button);
        f.Click("Confirm");
        Assert.Equal(expected, Assert.Single(f.Requests).Str("action"));
    }
}
