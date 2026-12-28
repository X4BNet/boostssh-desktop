using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

public sealed class MutationWindowTests
{
    private sealed class Scenario : IKubeProfiles, IDisposable
    {
        internal readonly KubeWorkspaceWindow Main;
        internal readonly List<WorkspaceMessage> Calls = [];
        internal readonly JsonObject Resource;
        internal readonly ResourceType Type;
        internal Window? Details;
        internal JsonObject Settings = new();
        internal bool Conflict, Denied, Unavailable, BrokenWrite, RejectPreview, Replace, BlockPersistence;
        internal bool Empty, Paged, Stalled, DenyAttach;
        internal Window Dialog => Assert.Single(Main.OwnedWindows, w => w != Details);
        internal string State => Find<TextBlock>(Main, "Workspace.State").Text!;
        internal IEnumerable<WorkspaceMessage> Writes => Calls.Where(m => m.Operation is "operation" or "delete" or "apply" or "edit" or "debug"
            && m.Args["dryRun"]?.GetValue<bool>() != true);

        internal Scenario(string kind = "Deployment", PodToolPanelTests.Files? files = null)
        {
            var (group, type) = kind switch
            {
                "Deployment" => ("apps", "deployments"), "Pod" => ("", "pods"), "Node" => ("", "nodes"),
                "Secret" => ("", "secrets"), _ => ("batch", "cronjobs")
            };
            Type = new ResourceType(group, "v1", type, kind, kind != "Node");
            Resource = JsonNode.Parse("""
                {"metadata":{"uid":"identity","resourceVersion":"19","generation":2,"namespace":"testing","name":"web"},
                 "spec":{"replicas":1,"template":{"spec":{"containers":[{"name":"web","image":"local/test"}]}}},
                 "status":{"observedGeneration":2,"readyReplicas":1,"updatedReplicas":1,"replicas":1}}
                """)!.AsObject();
            Resource["kind"] = kind;
            if (kind == "Node") Resource["metadata"]!.AsObject().Remove("namespace");
            if (kind == "Pod") Resource["spec"] = Resource["spec"]!["template"]!["spec"]!.DeepClone();
            Main = new KubeWorkspaceWindow(new(this, Guid.NewGuid()), new(Guid.NewGuid(), "Fixture", "demo", "testing", "Auto"),
                "https://fixture.invalid", "Direct") { PickWorkspaceFile = files == null ? KubeWorkspaceWindow.PickLocalFile : files.Select };
            Main.Show();
            Dispatcher.UIThread.RunJobs();
        }

        internal Window Inspect()
        {
            Click(Main, "Resources");
            Find<ListBox>(Main, "Workspace.List").SelectedIndex = 0;
            Click(Main, "Details");
            return Details = Assert.Single(Main.OwnedWindows);
        }

        private JsonObject DebugPod()
        {
            if (Type.Resource == "pods")
            {
                var current = Resource.Copy();
                current["spec"]!["ephemeralContainers"] = new JsonArray(new JsonObject { ["name"] = "boostssh-debug-123" });
                return current;
            }
            var pod = JsonNode.Parse("""
                {"kind":"Pod","metadata":{"name":"debug","namespace":"testing","uid":"debug-uid","resourceVersion":"5",
                "labels":{"app.kubernetes.io/managed-by":"boostssh"}},"spec":{"nodeName":"web","containers":[{"name":"debugger"}]}}
                """)!.AsObject();
            if (Replace) pod["metadata"]!["uid"] = "replacement";
            return pod;
        }

        private JsonArray Preview(WorkspaceMessage message)
        {
            var row = new JsonObject
            {
                ["name"] = "web", ["reference"] = WorkspaceResources.Target(Type, Resource), ["target"] = "test-web",
                ["before"] = Resource.Copy(), ["object"] = Resource.Copy()
            };
            row["object"]!["spec"]!["replicas"] = 3;
            if (message.Args["dryRun"]!.GetValue<bool>())
            {
                if (RejectPreview) row["error"] = "private diagnostic";
                if (Conflict && message.Args["forceTargets"] == null)
                {
                    row["ownershipConflicts"] = new JsonArray("spec.replicas");
                    row["error"] = "field conflict";
                }
            }
            else if (BrokenWrite) row["outcome"] = "Unknown";
            return new JsonArray(row);
        }

        public Task<WorkspaceFrame> ExchangeAsync(WorkspaceMessage message, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(message with { Args = message.Args.Copy() });
            if (message.Operation == "preferences" && message.Args["save"] is JsonObject settings)
            {
                if (BlockPersistence) throw new InvalidDataException("Fixture locked");
                Settings = settings.Copy();
            }
            var item = Resource.Copy();
            if (Replace) item["metadata"]!["uid"] = "other";
            var second = Resource.Copy();
            second["metadata"]!["uid"] = "two";
            second["metadata"]!["name"] = "worker";
            var args = message.Args;
            JsonNode result = message.Operation switch
            {
                "preferences" => Settings.Copy(),
                "discover" => new JsonObject { ["resources"] = new JsonArray(new JsonObject
                    { ["group"] = Type.Group, ["version"] = "v1", ["resource"] = Type.Resource, ["kind"] = Type.Kind,
                        ["namespaced"] = Type.Namespaced, ["verbs"] = new JsonArray("list", "get") }) },
                "list" when Empty => new JsonObject { ["items"] = new JsonArray() },
                "list" when Stalled || Paged && args.Str("continue") == "" => new JsonObject
                    { ["items"] = new JsonArray(item), ["metadata"] = new JsonObject { ["continue"] = "page-two" } },
                "list" when Paged => new JsonObject { ["items"] = new JsonArray(second) },
                "list" => new JsonObject { ["items"] = new JsonArray(item, second), ["metadata"] = new JsonObject() },
                "get" when args.Str("name") == "debug" => DebugPod(),
                "get" => item,
                "apply" or "edit" => Preview(message),
                "format" => JsonValue.Create(args.Str("text"))!,
                "validate" => new JsonArray(item),
                "delete" when Unavailable => new JsonObject { ["dryRunUnavailable"] = true },
                "delete" => new JsonObject { ["result"] = "Deletion check passed" },
                "access" => new JsonObject { ["status"] = new JsonObject
                    { ["allowed"] = !Denied && !(DenyAttach && args.Str("subresource") == "attach") } },
                "debug" => DebugPod(),
                _ => new JsonObject()
            };
            return Task.FromResult(new WorkspaceFrame("result", result));
        }
        public KubeProfileView[] List() => [];
        public KubeProfileView Import(byte[] data) => throw new NotSupportedException();
        public KubeProfileView[] Save(KubeEdit edit) => throw new NotSupportedException();
        public KubeProfileView[] Remove(Guid id) => throw new NotSupportedException();
        public Task<string> RunAsync(KubeEdit edit, Query query, QueryProgress progress, CancellationToken token) =>
            throw new NotSupportedException();
        public void Close() { }
        public void Dispose()
        {
            foreach (var window in Main.OwnedWindows.ToArray()) window.Close();
            Main.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static T Find<T>(Window window, string id) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == id);
    private static T Only<T>(Window window) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>());
    private static void Click(Window window, string label)
    {
        Dispatcher.UIThread.RunJobs();
        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == label && b.IsEffectivelyVisible);
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void ReviewBindsTheDraftAndConflictsRequireASecondDryRun()
    {
        using var s = new Scenario { Conflict = true };
        Click(s.Main, "Apply YAML…");
        var editor = s.Dialog;
        var field = Find<TextBox>(editor, "Kube.Manifest");
        var yaml = s.Resource.ToJsonString();
        field.Text = yaml;
        Click(editor, "Validate");
        Click(editor, "Format");
        Click(editor, "Save draft");
        Assert.Contains("identity", s.Settings.Str("manifestDrafts"));
        field.Text = "other";
        Click(editor, "Restore draft");
        Assert.Equal(yaml, field.Text);
        Click(editor, "Discard draft");
        Assert.Empty(s.Settings["manifestDrafts"]!.AsObject());
        Click(editor, "Save draft");
        Click(editor, "Review changes…");
        Assert.Empty(s.Writes);
        Click(s.Dialog, "Confirm");
        Assert.Empty(s.Writes);
        Assert.Contains("spec.replicas", Only<TextBox>(s.Dialog).Text);
        Click(s.Dialog, "Apply");
        var write = Assert.Single(s.Writes);
        Assert.Equal("apply", write.Operation);
        Assert.Equal(yaml, write.Args.Str("manifest"));
        Assert.True(write.Args["forceTargets"]!["test-web"]!.GetValue<bool>());
        Assert.Equal("19", write.Args["expected"]!["test-web"].Str("resourceVersion"));
        Assert.Empty(s.Settings["manifestDrafts"]!.AsObject());
        Assert.Equal("Accepted", s.Settings["history"]![0].Str("outcome"));
    }

    [AvaloniaFact]
    public void FailedValidationRevocationAndUncertainCommitsNeverReplay()
    {
        using var s = new Scenario { RejectPreview = true };
        void Start()
        {
            Click(s.Main, "Apply YAML…");
            Find<TextBox>(s.Dialog, "Kube.Manifest").Text = s.Resource.ToJsonString();
            Click(s.Dialog, "Review changes…");
        }
        Start();
        Assert.DoesNotContain("private diagnostic", s.State);
        Assert.Empty(s.Writes);
        s.RejectPreview = false;
        Start();
        Click(s.Dialog, "Cancel");
        Assert.Empty(s.Writes);
        Start();
        s.BlockPersistence = true;
        Click(s.Dialog, "Apply");
        Assert.Empty(s.Writes);
        s.BlockPersistence = false;
        s.BrokenWrite = true;
        Start();
        Click(s.Dialog, "Apply");
        Assert.Single(s.Writes);
        Assert.Contains("Unconfirmed", s.Settings["history"]![0].Str("outcome"));
        Assert.DoesNotContain("private diagnostic", s.Settings.ToJsonString());
    }

    [AvaloniaFact]
    public async Task OutlineNavigatesAcrossDocumentsWithoutModifyingOrSubmittingDrafts()
    {
        using var s = new Scenario();
        Click(s.Main, "Apply YAML…");
        var editor = s.Dialog;
        var source = Find<TextBox>(editor, "Kube.Manifest");
        const string yaml = """
            apiVersion: v1
            kind: Secret
            metadata:
              name: first
            stringData:
              hidden: private-value
            --- # second resource
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: second}
            data:
              content: |
                ---
                inline text
            """;
        source.Text = yaml;
        Click(editor, "Outline");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!editor.GetVisualDescendants().OfType<ComboBox>().Any(c => c.IsEffectivelyVisible))
            await Task.Delay(10, timeout.Token);
        var picker = Find<ComboBox>(editor, "Kube.ManifestOutline");
        var entries = picker.Items.Cast<ManifestPosition>().ToList();
        Assert.Equal(6, entries.Count);
        Assert.DoesNotContain(entries, x => x.Label.Contains("private-value"));
        Assert.Contains("Secret/first", entries[0].Label);
        Assert.Contains("ConfigMap/second", entries[3].Label);
        picker.SelectedIndex = 5;
        Click(editor, "Go to");
        Assert.Equal(yaml.LastIndexOf("data:", StringComparison.Ordinal), source.CaretIndex);
        picker.SelectedIndex = 0;
        Click(editor, "Go to");
        Assert.Equal(0, source.CaretIndex);
        Assert.Equal(yaml, source.Text);
        source.Text = "kind: Pod";
        Dispatcher.UIThread.RunJobs();
        Assert.False(picker.IsEffectivelyVisible);
        Assert.Empty(picker.Items);
        Click(editor, "Cancel");
        Assert.DoesNotContain(s.Calls, m => m.Operation is "validate" or "format" or "apply" or "edit");
    }

    [AvaloniaFact]
    public async Task AnInvalidOutlineNeverEchoesTheDraftOrRequiresAClusterRequest()
    {
        using var s = new Scenario();
        Click(s.Main, "Apply YAML…");
        var editor = s.Dialog;
        var field = Find<TextBox>(editor, "Kube.Manifest");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        async Task CheckStatus(string fragment)
        {
            Click(editor, "Outline");
            while (!editor.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(fragment) == true))
                await Task.Delay(10, timeout.Token);
        }
        await CheckStatus("Enter a manifest");
        field.Text = "data: [private-value";
        await CheckStatus("Check the YAML syntax");
        Assert.Equal("data: [private-value", field.Text);
        Assert.DoesNotContain(editor.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("private-value") == true);
        field.Text = "kind: Pod";
        await CheckStatus("Select a document or section");
        Click(editor, "Close outline");
        Assert.False(Find<ComboBox>(editor, "Kube.ManifestOutline").IsEffectivelyVisible);
        Click(editor, "Cancel");
        Assert.DoesNotContain(s.Calls, m => m.Operation is "validate" or "format" or "apply" or "edit");
    }

    [AvaloniaFact]
    public async Task ImportingYamlReplacesOnlyTheEditorAndRequiresReviewBeforeWriting()
    {
        using var folder = new TestFolder();
        var files = new PodToolPanelTests.Files();
        using var s = new Scenario(files: files);
        Click(s.Main, "Apply YAML…");
        var editor = s.Dialog;
        var field = Find<TextBox>(editor, "Kube.Manifest");
        field.Text = "unsaved";
        Click(editor, "Import file…");
        Assert.Equal("unsaved", field.Text);
        files.Open = Path.Combine(folder.Root, "manifest.yaml");
        var yaml = s.Resource.ToJsonString();
        File.WriteAllText(files.Open, yaml);
        Click(editor, "Import file…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (field.Text != yaml) await Task.Delay(10, timeout.Token);
        Click(editor, "Cancel");
        Assert.Empty(s.Writes);
        Assert.DoesNotContain(s.Calls, m => m.Operation == "apply");
        Assert.Equal("", field.Text);
    }

    [AvaloniaFact]
    public void ConflictsCanBeCancelledAndStaleReviewsCannotWrite()
    {
        using var s = new Scenario { Conflict = true };
        Click(s.Main, "Apply YAML…");
        Find<TextBox>(s.Dialog, "Kube.Manifest").Text = s.Resource.ToJsonString();
        Click(s.Dialog, "Review changes…");
        Click(s.Dialog, "Cancel");
        Assert.Single(s.Calls, m => m.Operation == "apply");
        Assert.Empty(s.Writes);

        s.Conflict = false;
        Click(s.Main, "Apply YAML…");
        var field = Find<TextBox>(s.Dialog, "Kube.Manifest");
        field.Text = s.Resource.ToJsonString();
        Click(s.Dialog, "Review changes…");
        field.Text = "different";
        Click(s.Dialog, "Apply");
        Assert.Empty(s.Writes);
        Assert.Equal("", field.Text);
    }

    [AvaloniaFact]
    public void SecretEditingRequiresConsentAndRestoringDraftDoesNotApplyIt()
    {
        using var s = new Scenario("Secret");
        var details = s.Inspect();
        int earlier = s.Calls.Count(m => m.Operation == "format");
        Click(details, "Edit YAML…");
        Click(s.Dialog, "Cancel");
        Assert.Equal(earlier, s.Calls.Count(m => m.Operation == "format"));
        Click(details, "Edit YAML…");
        Click(s.Dialog, "Confirm");
        var editor = s.Dialog;
        var field = Find<TextBox>(editor, "Kube.Manifest");
        field.Text = "draft only";
        Click(editor, "Save draft");
        Click(editor, "Cancel");
        Assert.Empty(s.Writes);
        Click(details, "Edit YAML…");
        Click(s.Dialog, "Confirm");
        editor = s.Dialog;
        Click(editor, "Restore draft");
        Assert.Equal("draft only", Find<TextBox>(editor, "Kube.Manifest").Text);
        Click(editor, "Discard draft");
        Click(editor, "Cancel");
        Assert.Empty(s.Settings["manifestDrafts"]!.AsObject());
        Assert.Empty(s.Writes);
    }

    [AvaloniaFact]
    public void InvalidScaleOrReplacedRolloutAndCancelledEditorsNeverChangeAWorkload()
    {
        using var s = new Scenario();
        var details = s.Inspect();
        Click(details, "Scale…");
        Only<TextBox>(s.Dialog).Text = "not a count";
        Click(s.Dialog, "Scale");
        Assert.Single(details.OwnedWindows).Close();
        Click(details, "Edit containers…");
        Click(s.Dialog, "Cancel");
        Click(details, "Edit containers…");
        Click(s.Dialog, "Edit");
        Click(s.Dialog, "Cancel");
        Click(details, "Bulk actions…");
        Click(s.Dialog, "Cancel");
        s.Replace = true;
        Click(details, "Rollout status…");
        Assert.Single(details.OwnedWindows).Close();
        Assert.Empty(s.Writes);
    }

    [AvaloniaFact]
    public void ScaleRestartRollbackEditAndRolloutUseTheInspectedIdentity()
    {
        using var s = new Scenario();
        var details = s.Inspect();
        Click(details, "Scale…");
        Only<TextBox>(s.Dialog).Text = "3";
        Click(s.Dialog, "Scale");
        Assert.Equal("3", Assert.Single(s.Writes).Args.Str("replicas"));
        Click(details, "Restart…");
        Click(s.Dialog, "Restart");
        Click(details, "Roll back…");
        Only<TextBox>(s.Dialog).Text = "4";
        Click(s.Dialog, "Roll back");
        Assert.Equal("4", s.Writes.Last().Args.Str("revision"));
        Click(details, "Pause…");
        Click(s.Dialog, "Cancel");
        Assert.Equal(3, s.Writes.Count());
        Click(details, "Rollout status…");
        Assert.Contains(s.Dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("Complete") == true);
        Click(s.Dialog, "Close");
        Click(details, "Edit YAML…");
        Click(s.Dialog, "Review changes…");
        Click(s.Dialog, "Apply");
        Assert.Equal("edit", s.Writes.Last().Operation);
        Click(details, "Edit containers…");
        Click(s.Dialog, "Edit");
        s.Dialog.GetVisualDescendants().OfType<TextBox>().First().Text = "fixture/web:v2";
        Click(s.Dialog, "Review YAML…");
        Assert.Contains("fixture/web:v2", Find<TextBox>(s.Dialog, "Kube.Manifest").Text);
        Click(s.Dialog, "Review changes…");
        Click(s.Dialog, "Apply");
        Assert.All(s.Writes, m =>
        {
            Assert.Equal("identity", m.Args.Str("uid"));
            Assert.Equal("19", m.Args.Str("resourceVersion"));
        });
    }

    [AvaloniaFact]
    public void BulkRestartAndDeleteCheckEveryTargetAndStopBeforeUnconfirmedWrites()
    {
        using var s = new Scenario();
        var details = s.Inspect();
        void Choose(bool delete)
        {
            Click(details, "Bulk actions…");
            Only<ComboBox>(s.Dialog).SelectedIndex = delete ? 1 : 0;
            foreach (var entry in s.Dialog.GetVisualDescendants().OfType<CheckBox>()) entry.IsChecked = true;
            Click(s.Dialog, "Review");
        }
        Choose(false);
        Click(s.Dialog, "Cancel");
        Assert.Empty(s.Writes);
        Choose(false);
        Click(s.Dialog, "Confirm");
        Assert.Equal(2, s.Writes.Count());
        Assert.All(s.Writes, m => Assert.Equal("restart", m.Args.Str("action")));
        Choose(true);
        Assert.Equal(2, s.Calls.Count(m => m.Operation == "delete"));
        Click(s.Dialog, "Confirm");
        Assert.Equal(4, s.Writes.Count());
        Assert.All(s.Writes.Skip(2), m => Assert.Equal("19", m.Args.Str("expectedResourceVersion")));
        s.Unavailable = true;
        Choose(true);
        Assert.Equal(4, s.Writes.Count());
        Assert.Single(details.OwnedWindows).Close();
        Click(details, "Bulk actions…");
        Click(s.Dialog, "Review");
        Assert.Equal(4, s.Writes.Count());
        Assert.Single(details.OwnedWindows).Close();
    }

    [AvaloniaFact]
    public void BulkSelectionUsesContinuationAndNeverApprovesAnEmptyOrStalledList()
    {
        using var s = new Scenario("Pod");
        var details = s.Inspect();
        s.Empty = true;
        Click(details, "Bulk actions…");
        Assert.Single(details.OwnedWindows).Close();
        s.Empty = false;
        s.Stalled = true;
        Click(details, "Bulk actions…");
        Assert.Single(details.OwnedWindows).Close();
        s.Stalled = false;
        s.Paged = true;
        Click(details, "Bulk actions…");
        Assert.Equal("page-two", s.Calls.Last(m => m.Operation == "list").Args.Str("continue"));
        Assert.Equal("Delete", Assert.Single(Only<ComboBox>(s.Dialog).Items));
        var choices = s.Dialog.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.Equal(2, choices.Length);
        choices[1].IsChecked = true;
        Click(s.Dialog, "Review");
        Assert.Empty(s.Writes);
        Click(s.Dialog, "Confirm");
        Assert.Equal("worker", Assert.Single(s.Writes).Args.Str("name"));
    }

    [AvaloniaFact]
    public void DebugDefaultsMatchAndroidAndPrivilegedReviewCanBeDeclinedWithoutSendingRequests()
    {
        using var s = new Scenario("Pod");
        var details = s.Inspect();
        Click(details, "Debug…");
        var picker = Find<ComboBox>(s.Dialog, "Kube.DebugPreset");
        var image = Find<TextBox>(s.Dialog, "Kube.DebugImage");
        Assert.Equal("nicolaka/netshoot:latest", image.Text);
        var mode = Find<ComboBox>(s.Dialog, "Kube.DebugProfile");
        Assert.Equal(0, mode.SelectedIndex);
        Assert.Equal(5, mode.ItemCount);
        picker.SelectedIndex = 1;
        Assert.Equal("debian:trixie", image.Text);
        picker.SelectedIndex = 2;
        Assert.Equal("busybox:1.37.0", image.Text);
        picker.SelectedIndex = 3;
        Assert.Equal("", image.Text);
        image.Text = "local/approved:stable";
        Click(s.Dialog, "Review");
        Assert.Contains("elevated", s.Dialog.Title);
        var message = string.Join(" ", s.Dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.Contains("local/approved:stable", message);
        Assert.Contains("privileged with all capabilities", message);
        Click(s.Dialog, "Cancel");
        Assert.Empty(s.Writes);
        Assert.DoesNotContain(s.Calls, m => m.Operation == "access");
    }

    [AvaloniaFact]
    public void DebugCreationAndAttachRequirePermissionForTheExactNamespaceAndSubresource()
    {
        using var s = new Scenario("Pod") { DenyAttach = true };
        var details = s.Inspect();
        Click(details, "Debug…");
        Find<ComboBox>(s.Dialog, "Kube.DebugProfile").SelectedIndex = 2;
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Start with elevated access");
        Assert.Empty(s.Writes);
        var permissions = s.Calls.Where(m => m.Operation == "access").Select(m => m.Args).ToArray();
        Assert.Equal(2, permissions.Length);
        Assert.Equal("update", permissions[0].Str("action"));
        Assert.Equal("ephemeralcontainers", permissions[0].Str("subresource"));
        Assert.Equal("create", permissions[1].Str("action"));
        Assert.Equal("attach", permissions[1].Str("subresource"));
        Assert.All(permissions, p =>
        {
            Assert.Equal("web", p.Str("name"));
            Assert.Equal("pods", p.Str("resource"));
            Assert.Equal("testing", p.Str("namespace"));
        });
        Assert.Single(details.OwnedWindows).Close();
        s.DenyAttach = false;
        Click(details, "Debug…");
        Find<ComboBox>(s.Dialog, "Kube.DebugProfile").SelectedIndex = 4;
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Start");
        Click(s.Dialog, "Cancel");
        Assert.Equal("restricted", Assert.Single(s.Writes).Args.Str("profile"));
    }

    [AvaloniaFact]
    public void NodeDebugUsesTheRequestedNamespaceAndNeverFallsBackAfterDenial()
    {
        using var s = new Scenario("Node") { Denied = true };
        var details = s.Inspect();
        Click(details, "Debug…");
        Assert.Equal("busybox:1.37.0", Find<TextBox>(s.Dialog, "Kube.DebugImage").Text);
        Assert.Equal(1, Find<ComboBox>(s.Dialog, "Kube.DebugProfile").SelectedIndex);
        Find<TextBox>(s.Dialog, "Kube.DebugNamespace").Text = "other";
        Click(s.Dialog, "Review");
        Assert.Contains(s.Dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("/host") == true);
        Click(s.Dialog, "Start with elevated access");
        var review = Assert.Single(s.Calls, m => m.Operation == "access");
        Assert.Equal("other", review.Args.Str("namespace"));
        Assert.Equal("create", review.Args.Str("action"));
        Assert.Equal("pods", review.Args.Str("resource"));
        Assert.Empty(review.Args.Str("name"));
        Assert.Empty(review.Args.Str("subresource"));
        Assert.Empty(s.Writes);
        Assert.Single(details.OwnedWindows).Close();
    }

    [AvaloniaFact]
    public void PodDeletionAndDebugRequireExplicitApprovalAndPermission()
    {
        using var s = new Scenario("Pod");
        var details = s.Inspect();
        Click(details, "Delete…");
        Click(s.Dialog, "Cancel");
        Assert.Empty(s.Writes);
        s.Unavailable = true;
        s.Denied = true;
        Click(details, "Delete…");
        Assert.Empty(s.Writes);
        Assert.Single(details.OwnedWindows).Close();
        s.Denied = false;
        Click(details, "Force delete…");
        Click(s.Dialog, "Confirm");
        Assert.True(Assert.Single(s.Writes).Args["forceDelete"]!.GetValue<bool>());
        Click(details, "Debug…");
        s.Dialog.GetVisualDescendants().OfType<TextBox>().First(t => AutomationProperties.GetName(t) == "Debug image").Text = "local/debug";
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Start with elevated access");
        Click(s.Dialog, "Cancel");
        Assert.Equal("debug", s.Writes.Last().Operation);
        Assert.Equal("web", s.Writes.Last().Args.Str("container"));
        Assert.Null(s.Settings["debugPods"]);
    }

    [AvaloniaFact]
    public void CancelledDebugAndAReplacedDiagnosticPodDoNotOpenAnAttachStream()
    {
        using var s = new Scenario("Node");
        var details = s.Inspect();
        Click(details, "Debug…");
        Click(s.Dialog, "Cancel");
        Click(details, "Debug…");
        Find<ComboBox>(s.Dialog, "Kube.DebugPreset").SelectedIndex = 3;
        Click(s.Dialog, "Review");
        Assert.Single(details.OwnedWindows).Close();
        Assert.Empty(s.Writes);
        Click(details, "Debug…");
        Find<TextBox>(s.Dialog, "Kube.DebugImage").Text = "local/debug";
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Start with elevated access");
        s.Replace = true;
        Click(s.Dialog, "Confirm");
        Assert.Contains("debug container changed", s.State);
        Assert.DoesNotContain(s.Calls, c => c.Operation is "attach" or "exec");
        Click(details, "Clean up debug pods…");
        Click(s.Dialog, "Cancel");
        Assert.Single(s.Writes);
    }

    [AvaloniaFact]
    public void NodeDrainAndTemporaryPodCleanupNeverDeleteAReplacement()
    {
        using var s = new Scenario("Node");
        var details = s.Inspect();
        Click(details, "Drain…");
        Click(s.Dialog, "Drain");
        Assert.False(Assert.Single(s.Writes).Args["deleteLocalData"]!.GetValue<bool>());
        Click(details, "Clean up debug pods…");
        Assert.Contains("No temporary", s.State);
        Click(details, "Debug…");
        Find<TextBox>(s.Dialog, "Kube.DebugImage").Text = "local/debug";
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Start with elevated access");
        Click(s.Dialog, "Cancel");
        Assert.Single(s.Settings["debugPods"].Items());
        s.Replace = true;
        Click(details, "Clean up debug pods…");
        Click(s.Dialog, "Review");
        Assert.Single(details.OwnedWindows).Close();
        Assert.DoesNotContain(s.Writes, m => m.Operation == "delete");
        s.Replace = false;
        Click(details, "Clean up debug pods…");
        Click(s.Dialog, "Review");
        Click(s.Dialog, "Confirm");
        Assert.Empty(s.Settings["debugPods"].Items());
        Assert.Equal("debug-uid", s.Writes.Last().Args.Str("uid"));
    }
}
