using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace BoostSSH.Kubernetes.Tests;

[Collection(typeof(ClusterProtectionCollection))]
public sealed class WorkspaceCredentialsTests
{
    private static ClusterContext Sample => new("dev", "default", "https://cluster.example.invalid", null, "sample", null, null);
    private static byte[] Data(ClusterSetup value) => JsonSerializer.SerializeToUtf8Bytes(value);
    private static KubeEdit Edit(KubeProfileView view) => new(view.Id, view.Name, view.Context, view.Namespace, view.Pin)
        { Generation = view.Generation, SshConnectionId = view.SshConnectionId };
    private static string Token(int lifeSeconds)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new { exp = DateTimeOffset.UtcNow.AddSeconds(lifeSeconds).ToUnixTimeSeconds() });
        return "fixture." + Convert.ToBase64String(json).TrimEnd('=') + ".fixture";
    }

    [Fact]
    public void RetargetAndCredentialReplacementRotateGenerationWithoutBreakingLabelEdits()
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var created = profiles.Create(Data(new(Sample)));
        var renamed = Assert.Single(profiles.Save(Edit(created) with { Name = "Custom label" }));
        Assert.Equal(created.Generation, renamed.Generation);
        var route = Assert.Single(profiles.Save(Edit(renamed) with { SshConnectionId = "bastion" }));
        Assert.NotEqual(renamed.Generation, route.Generation);
        Assert.Throws<InvalidDataException>(() => profiles.ResolveWorkspace(Edit(renamed)));
        Assert.Throws<InvalidDataException>(() => profiles.Create(Data(new(Sample, route.Id))));
        var request = new ClusterSetup(Sample with { Token = "rotated" }, Replace: route.Id, Generation: route.Generation);
        var changed = profiles.Create(Data(request));
        Assert.Equal("Custom label", changed.Name);
        Assert.Equal("bastion", changed.SshConnectionId);
        Assert.NotEqual(route.Generation, changed.Generation);
        Assert.Throws<InvalidDataException>(() => profiles.Save(Edit(route)));
        Assert.Throws<InvalidDataException>(() => profiles.Create(Data(request)));
        Assert.Equal("rotated", profiles.ResolveWorkspace(Edit(changed)).Selected.Token);
        Assert.Null(profiles.Renewal(profiles.ResolveWorkspace(Edit(changed))));
    }

    [Fact]
    public async Task SwitchingAnImportedContextInvalidatesQueriesAndRedactsOutputForTheNewClient()
    {
        using var tmp = new TestFolder();
        int calls = 0;
        var profiles = new KubeProfiles(tmp.Root, (_, p, _, _, _) =>
        {
            calls++;
            Assert.Equal("Other", p.Selected.Name);
            return Task.FromResult("KEY S0VZ Q0VSVA==");
        });
        var draft = profiles.Import(Encoding.UTF8.GetBytes(KubeConfigTests.Config));
        var old = Edit(Assert.Single(profiles.Save(Edit(draft))));
        Assert.Throws<InvalidDataException>(() => profiles.Save(old with { Context = "unknown" }));
        Assert.Throws<InvalidDataException>(() => profiles.Save(old with { Name = " " }));
        var current = Edit(Assert.Single(profiles.Save(old with { Context = "Other" })));
        Assert.NotEqual(old.Generation, current.Generation);
        Task<string> Query(KubeEdit edit, string ns) => profiles.RunAsync(edit, new(Operation.ConnectionInfo, ns),
            new(_ => { }), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => Query(old, old.Namespace));
        await Assert.ThrowsAsync<InvalidDataException>(() => Query(current, "wrong-namespace"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Query(current with { SshConnectionId = "route" }, current.Namespace));
        Assert.Equal(0, calls);
        Assert.Equal("[redacted] [redacted] [redacted]", await Query(current, current.Namespace));
        Assert.Equal(1, calls);
    }

    private sealed class Groups : IKubeGroups
    {
        internal KubeGroupView[] Available = [new("a", "Personal"), new("b", "Work")];
        public KubeGroupView[] List() => Available;
        public string[] Resolve(string[] selected, string[] names)
        {
            Assert.Equal("Personal", Assert.Single(names));
            return [.. selected, "a"];
        }
    }

    [Fact]
    public void GroupCatalogPrunesRemovedAndDuplicateReferencesWithoutChangingTheProfileTarget()
    {
        using var tmp = new TestFolder();
        var catalog = new Groups();
        var profiles = new KubeProfiles(tmp.Root) { SharedGroups = catalog };
        var created = profiles.Create(Data(new(Sample)));
        Assert.Equal(catalog.Available, profiles.Groups());
        profiles.Save(Edit(created) with { GroupIds = ["b", "a"], NewGroupNames = ["Personal"] });
        Assert.Equal(new[] { "b", "a" }, Assert.Single(profiles.List()).GroupIds);
        catalog.Available = [new("a", "Renamed")];
        var current = Assert.Single(profiles.List());
        Assert.Equal("a", Assert.Single(current.GroupIds));
        Assert.Equal(created.Generation, current.Generation);
        Assert.Equal("a", Assert.Single(Assert.Single(new LocalProfiles(tmp.Root).Load()).GroupIds));
    }

    [Fact]
    public Task PassphraseCanOnlyBeRemovedOrChangedAfterUnlockingTheSameTarget() =>
        WizardProfileProcess.Check(CheckPassphraseChanges);

    internal static Task CheckPassphraseChanges(CancellationToken token)
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var plain = profiles.Create(Data(new(Sample)));
        Assert.Throws<InvalidDataException>(() => profiles.Protect(plain.Id, plain.Generation, []));
        Assert.Throws<InvalidDataException>(() => profiles.Protect(plain.Id, Guid.NewGuid(), "not-used"u8.ToArray()));
        var password = "one"u8.ToArray();
        var locked = profiles.Protect(plain.Id, plain.Generation, password);
        Assert.True(locked.Protected);
        Assert.False(password.AsSpan().ContainsAnyExcept((byte)0));
        Assert.Null(Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Token);
        profiles.Close();
        Assert.Throws<InvalidDataException>(() => profiles.Protect(plain.Id, plain.Generation, []));
        profiles.Unlock(plain.Id, "one"u8.ToArray());
        profiles.Protect(plain.Id, plain.Generation, "two"u8.ToArray());
        profiles.Close();
        Assert.Throws<InvalidDataException>(() => profiles.Unlock(plain.Id, "one"u8.ToArray()));
        profiles.Unlock(plain.Id, "two"u8.ToArray());
        var unsealed = profiles.Protect(plain.Id, plain.Generation, []);
        Assert.False(unsealed.Protected);
        profiles.Close();
        Assert.False(Assert.Single(profiles.List()).Locked);
        Assert.Equal("sample", Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Token);
        return Task.CompletedTask;
    }

    [Fact]
    public Task ConcurrentEditorsDoNotSharePassphrasesOrUnlockedKeys() =>
        WizardProfileProcess.Check(CheckConcurrentEditors);

    internal static async Task CheckConcurrentEditors(CancellationToken ct)
    {
        using var first = new TestFolder();
        using var second = new TestFolder();
        async Task Exercise(string root, string password)
        {
            var source = new KubeProfiles(root);
            var profile = source.Create(Data(new(Sample, Passphrase: password)));
            var target = new KubeProfiles(root);
            Assert.True(Assert.Single(target.List()).Locked);
            var before = Assert.Single(new LocalProfiles(root).Load()).Protection!;
            Assert.False(target.Unlock(profile.Id, Encoding.UTF8.GetBytes(password)).Locked);
            var after = Assert.Single(new LocalProfiles(root).Load());
            Assert.Equal(before.WrappedKey, after.Protection!.WrappedKey);
            source.Close();
            Assert.True(Assert.Single(source.List()).Locked);
            Assert.Equal("sample", (await target.ResolveCredentialsAsync(after, ct)).Selected.Token);
            target.Close();
            Assert.True(Assert.Single(target.List()).Locked);
        }
        await Task.WhenAll(Task.Run(() => Exercise(first.Root, "first 🔐"), ct),
            Task.Run(() => Exercise(second.Root, "second 🔑"), ct));
    }

    [Fact]
    public async Task SessionRenewsOnceAfterEditorClosesWithoutExposingOrReusingARefreshGrant()
    {
        using var tmp = new TestFolder();
        var oidc = new ClusterOidc("https://auth.example.invalid", "client", "openid");
        int refreshed = 0, pushed = 0;
        var profiles = new KubeProfiles(tmp.Root)
        {
            SignIn = (c, _) => Task.FromResult(c with { Token = Token(10), Oidc = oidc with { Refresh = "old" } }),
            Renew = (c, _) =>
            {
                Assert.Equal("old", c.Oidc!.Refresh);
                Interlocked.Increment(ref refreshed);
                return Task.FromResult(c with { Token = Token(3600), Oidc = oidc with { Refresh = "next" } });
            }
        };
        var view = profiles.Create(Data(new(Sample with { Token = null, Oidc = oidc }, Passphrase: "fixture")));
        var ct = TestContext.Current.CancellationToken;
        var r = await profiles.ResolveCredentialsAsync(profiles.ResolveWorkspace(Edit(view)), ct);
        Assert.True(r.UsesOidc);
        Assert.Null(r.Selected.Oidc);
        using var first = profiles.Renewal(r)!;
        using var second = profiles.Renewal(r)!;
        profiles.Close();
        Assert.True(Assert.Single(profiles.List()).Locked);
        Task Push(string token, CancellationToken user)
        {
            Assert.StartsWith("fixture.", token);
            Interlocked.Increment(ref pushed);
            return Task.CompletedTask;
        }
        await Task.WhenAll(first.BeforeRequest(Push, ct), first.BeforeRequest(Push, ct), second.BeforeRequest(Push, ct));
        Assert.Equal(1, refreshed);
        Assert.Equal(2, pushed);
        Assert.Null(Assert.Single(new LocalProfiles(tmp.Root).Load()).Selected.Oidc);
        Assert.True(Assert.Single(profiles.List()).Locked);
        Assert.DoesNotContain("next", JsonSerializer.Serialize(profiles.List()));
    }

    [Fact]
    public async Task ExpiredSessionRejectsReplacementAndDoesNotStartANewBrowserLogin()
    {
        using var tmp = new TestFolder();
        int renewed = 0;
        var oidc = new ClusterOidc("https://auth.example.invalid", "client", "openid");
        var profiles = new KubeProfiles(tmp.Root)
        {
            SignIn = (c, _) => Task.FromResult(c with { Token = Token(1) }),
            Renew = (c, _) => { renewed++; throw new InvalidOperationException(); }
        };
        var view = profiles.Create(Data(new(Sample with { Token = null, Oidc = oidc })));
        var ct = TestContext.Current.CancellationToken;
        var profile = await profiles.ResolveCredentialsAsync(profiles.ResolveWorkspace(Edit(view)), ct);
        using var lease = profiles.Renewal(profile)!;
        profiles.Create(Data(new(Sample, Replace: view.Id)));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => lease.BeforeRequest((_, _) => Task.CompletedTask, ct));
        Assert.Contains("not sent", error.Message);
        Assert.Equal(0, renewed);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClusterOidc.RefreshAsync(Sample with { Token = null, Oidc = oidc }, ct));
    }

    [Fact]
    public async Task ClosingAWorkspaceDuringRenewalRevokesTheLeaseAndSkipsThePendingRequest()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var ct = TestContext.Current.CancellationToken;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? copy = null;
        var sends = 0;
        using var lease = new WorkspaceRenewal(DateTimeOffset.MinValue, key, async (bytes, token) =>
        {
            copy = bytes;
            ready.SetResult();
            await finish.Task.WaitAsync(token);
            return Sample with { Token = Token(3600) };
        });
        var pending = lease.BeforeRequest((_, _) => { sends++; return Task.CompletedTask; }, ct);
        await ready.Task.WaitAsync(ct);
        lease.Dispose();
        Assert.False(key.AsSpan().ContainsAnyExcept((byte)0));
        Assert.NotSame(key, copy);
        finish.SetResult();
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        Assert.NotNull(copy);
        Assert.False(copy.AsSpan().ContainsAnyExcept((byte)0));
        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task AChangedTargetRejectsAnOutstandingBrowserSignInBeforeSavingAnything()
    {
        using var tmp = new TestFolder();
        var oidc = new ClusterOidc("https://auth.example.invalid", "client", "openid");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var profiles = new KubeProfiles(tmp.Root)
        {
            SignIn = async (context, token) =>
            {
                ready.SetResult();
                await finish.Task.WaitAsync(token);
                return context with { Token = Token(3600), Oidc = oidc with { Refresh = "old-grant" } };
            }
        };
        var created = profiles.Create(Data(new(Sample with { Token = null, Oidc = oidc })));
        var ct = TestContext.Current.CancellationToken;
        var pending = profiles.ResolveCredentialsAsync(profiles.ResolveWorkspace(Edit(created)), ct);
        await ready.Task.WaitAsync(ct);
        var changed = profiles.Create(Data(new(Sample with { Token = "new-token" }, Replace: created.Id)));
        finish.SetResult();
        await Assert.ThrowsAsync<InvalidDataException>(() => pending);
        var current = profiles.ResolveWorkspace(Edit(changed)).Selected;
        Assert.Null(current.Oidc);
        Assert.Equal("new-token", current.Token);
    }

    [Fact]
    public async Task ExpiryErrorsDoNotExposeDiagnosticsOrTriggerTheSendCallback()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var count = 0;
        var ct = TestContext.Current.CancellationToken;
        using (var lease = new WorkspaceRenewal(DateTimeOffset.MinValue, key, (_, _) => throw new Exception("sensitive")))
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => lease.BeforeRequest((_, _) =>
                { count++; return Task.CompletedTask; }, ct));
            Assert.DoesNotContain("sensitive", error.Message);
            Assert.Equal(0, count);
        }
        Assert.False(key.AsSpan().ContainsAnyExcept((byte)0));
        using var invalid = new WorkspaceRenewal(DateTimeOffset.MinValue, null, (_, _) => Task.FromResult(Sample));
        await Assert.ThrowsAsync<InvalidDataException>(() => invalid.BeforeRequest((_, _) => Task.CompletedTask, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invalid.BeforeRequest((_, _) => Task.CompletedTask,
            new CancellationToken(true)));
    }

    [Fact]
    public void RecoveryDraftsAreLocalEncryptedAndBoundToResourceIdentityAndGeneration()
    {
        using var tmp = new TestFolder();
        var profiles = new KubeProfiles(tmp.Root);
        var profile = profiles.Create(Data(new(Sample)));
        var edit = Edit(profile);
        var args = new JsonObject { ["name"] = "web", ["uid"] = "old", ["resourceVersion"] = "23" };
        string id = ManifestDrafts.Id(edit, "edit", args);
        var preferences = new JsonObject();
        preferences["manifestDrafts"] = ManifestDrafts.Updated(preferences, id, "private fixture", "previous");
        profiles.Preferences(edit.Id, preferences);
        var loaded = profiles.Preferences(edit.Id);
        Assert.Equal("private fixture", ManifestDrafts.Get(loaded, id).Str("text"));
        Assert.DoesNotContain("private fixture", Encoding.UTF8.GetString(File.ReadAllBytes(
            Directory.GetFiles(profiles.WorkspaceRoot, "view-*.dat").Single())));
        args["resourceVersion"] = "36";
        Assert.Equal(id, ManifestDrafts.Id(edit, "edit", args));
        foreach (var changed in new[] { edit with { Generation = Guid.NewGuid() }, edit with { Context = "other" },
            edit with { SshConnectionId = "changed" } })
            Assert.Null(ManifestDrafts.Get(loaded, ManifestDrafts.Id(changed, "edit", args)));
        args["uid"] = "different";
        Assert.Null(ManifestDrafts.Get(loaded, ManifestDrafts.Id(edit, "edit", args)));
        Assert.Throws<InvalidDataException>(() => ManifestDrafts.Updated(loaded, id, "", null));
        Assert.Throws<InvalidDataException>(() => ManifestDrafts.Updated(loaded, id, new string('x', 525000), null));
        loaded["manifestDrafts"] = ManifestDrafts.Updated(loaded, id, null, null);
        Assert.Null(ManifestDrafts.Get(loaded, id));
    }
}
