using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Util.Store;
using BoostSSH.Sync;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BoostSSH;

/// <summary>Google's installed app OAuth flow with PKCE. Bind the local refresh token to
/// the chosen desktop client. Access tokens stay in the library's in-memory credential.</summary>
internal sealed class RefreshStore(Profiles profiles, string clientId) : IDataStore
{
    private bool revoked;
    private string Key => "Google." + clientId;
    internal string ClientId => clientId;
    public Task StoreAsync<T>(string key, T value)
    {
        lock (profiles)
            if (!revoked && value is TokenResponse { RefreshToken.Length: > 0 } token)
                profiles.Set(Key, token.RefreshToken);
        return Task.CompletedTask;
    }
    public Task<T> GetAsync<T>(string key)
    {
        var refresh = profiles.Get<string>(Key);
        if (refresh is null || typeof(T) != typeof(TokenResponse)) return Task.FromResult(default(T)!);
        return Task.FromResult((T)(object)new TokenResponse { RefreshToken = refresh });
    }
    public Task DeleteAsync<T>(string key) => ClearAsync();
    public Task ClearAsync()
    {
        lock (profiles) if (!revoked) profiles.Remove(Key);
        return Task.CompletedTask;
    }

    internal void Revoke()
    {
        lock (profiles)
        {
            revoked = true;
            profiles.Remove(Key);
        }
    }
}

internal sealed partial class Account : IDisposable
{
    private sealed class Access(UserCredential credential) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is not { Scheme: "https", Host: "www.googleapis.com" or "drive.googleapis.com" })
                throw new InvalidOperationException("Unexpected Drive endpoint.");
            var token = await credential.GetAccessTokenForRequestAsync(null, ct);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await base.SendAsync(request, ct);
        }
    }

    internal Func<bool, Action<SyncState>, DriveSyncClient>? ClientFactory { get; set; }
    private readonly Profiles profiles;
    // Only operations publishing to the same Drive destination must queue.
    // Neither network semaphore protects the local address book.
    private readonly SemaphoreSlim personalWriter = new(1, 1), teamWriter = new(1, 1);
    private readonly SemaphoreSlim authorizing = new(1, 1);
    private CancellationTokenSource driveSession = new();
    private HttpClient? http;
    private RefreshStore? credentials, teamCredentials;
    private HttpClient? teamHttp;
    private volatile SyncState state = null!;
    public SyncState State { get => state; private set => state = value; }
    internal object StateGate { get; } = new();
    internal event Action<bool>? StatePublished;
    public bool Busy => personalWriter.CurrentCount == 0 || teamWriter.CurrentCount == 0;
    public string Status { get; private set; }
    public event Action? Changed;
    private CancellationTokenSource? delay;
    private readonly CancellationTokenSource shutdown = new();
    private CancellationTokenSource? signIn;
    internal ICodeReceiver? CodeReceiver { get; set; }
    internal bool SigningIn => signIn != null;
    internal void CancelSignIn()
    {
        if (Broker != null) _ = Broker.Request<bool>("cancel");
        else signIn?.Cancel();
    }

    public Account(Profiles profiles)
    {
        this.profiles = profiles;
        if (Broker != null)
        {
            State = SyncState.CreateLocal();
            Status = "Locked";
            return;
        }
        byte[]? data = profiles.Get<byte[]>("vault");
        try { State = data == null ? SyncState.CreateLocal() : SyncState.Import(data); }
        finally { if (data != null) CryptographicOperations.ZeroMemory(data); }
        Status = State.IsLinked ? "Google Drive connected" : "Saved on this PC";
    }

    public Task Import(Stream source, string password) => Import(source, password, null, default);

    // Prepare (and, if necessary, prompt) outside the gate. The returned check
    // verifies the caller and the reviewed revision inside the final write.
    internal delegate Action AuthorizeChange(SyncState previous, SyncState next);

    internal async Task Import(Stream source, string password,
        AuthorizeChange? authorize, CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellationToken);
        var previous = State;
        var next = await LocalBackup.ImportAsync(previous, source, password, cancellation.Token);
        var current = State;
        if (current != previous)
        {
            next = SyncState.Reconcile(previous, next, current);
            previous = current;
        }
        Commit(previous, next, false, cancellation.Token, authorize?.Invoke(previous, next));
        Changed?.Invoke();
        if (State.IsLinked) Schedule();
    }

    // Published states are immutable. Build and serialize outside the write section,
    // then check the snapshot again before durably publishing. The personal writer
    // alone owns Drive receipts, recovery headers and staged upload sequences.
    private void Commit(SyncState baseline, SyncState candidate, bool personal, CancellationToken token,
        Action? validate = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var observed = State;
            var next = observed == baseline ? candidate : personal
                ? SyncState.Reconcile(baseline, observed, candidate)
                : SyncState.Reconcile(baseline, candidate, observed);
            // Comparing large kubeconfigs and encoding the vault can take longer
            // than the publication itself. Readers keep using the old snapshot.
            bool changed = !SyncState.SameContent(observed, next);
            var bytes = next.Export();
            try
            {
                lock (StateGate)
                {
                    token.ThrowIfCancellationRequested();
                    if (observed != State) continue;
                    validate?.Invoke();
                    profiles.Set("vault", bytes);
                    State = next;
                    StatePublished?.Invoke(changed);
                    return;
                }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public void Edit(Action<SyncState> change) => Edit(change, null);

    internal void Edit(Action<SyncState> change, AuthorizeChange? authorize)
    {
        if (Broker != null)
        {
            RefreshDuringSync();
            var draft = State.Copy();
            draft.LinkedView = State.LinkedView;
            var changes = new List<WindowEdit>();
            draft.Capture = x => changes.Add(WindowEdit.Capture(x));
            change(draft);
            if (changes.Count > 0) Update(Broker.Call<AccountView>("edit", new EditBatch(Revision, [..changes])));
            if (State.IsLinked) Schedule();
            return;
        }
        var previous = State;
        var next = previous.Copy();
        change(next);
        Commit(previous, next, false, shutdown.Token, authorize?.Invoke(previous, next));
        Changed?.Invoke();
        if (State.IsLinked) Schedule();
    }

    private void FinishSync(bool pending)
    {
        if (pending) Schedule();
        else CancelSchedule();
    }

    private void CancelSchedule()
    {
        lock (StateGate) delay?.Cancel();
    }

    private async void Schedule()
    {
        if (!AutoSchedule) return;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        lock (StateGate)
        {
            delay?.Cancel();
            delay = pending;
        }
        try { await Task.Delay(TimeSpan.FromSeconds(5), pending.Token); }
        catch (OperationCanceledException) { return; }
        finally { lock (StateGate) if (delay == pending) delay = null; }
        if (!pending.IsCancellationRequested) await BackgroundSync();
    }

    private const string DesktopResource = "BoostSSH.GoogleDesktop";
    private const string Unavailable = "Google Drive sign-in is unavailable in this build. Install the latest BoostSSH build configured for Drive or transfer an encrypted backup file in Settings.";

    // Release builds go straight to OAuth. The environment override is for development.
    // Keep compatibility with desktop clients installed by earlier previews.
    internal ClientSecrets ConfiguredClient()
    {
        if (Environment.GetEnvironmentVariable("BOOSTSSH_GOOGLE_CLIENT") is string path)
            return ReadClient(path);
        using var embedded = typeof(Account).Assembly.GetManifestResourceStream(DesktopResource);
        if (embedded != null) return ReadClient(embedded);
        return profiles.Get<ClientSecrets>("Drive.DesktopClient") ??
            ReadClient(Path.Combine(Paths.Root, "google-desktop.json"));
    }

    // Discovery can succeed before the user enters their vault recovery key.
    internal bool CanSignOut
    {
        get
        {
            if (Broker != null) return remoteSignOut;
            if (credentials != null) return true;
            try { return profiles.Get<string>("Google." + ConfiguredClient().ClientId) != null; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException)
            { return false; }
        }
    }

    internal static ClientSecrets ReadClient(string file)
    {
        if (!File.Exists(file)) throw new InvalidOperationException(Unavailable);
        using var input = File.OpenRead(file);
        return ReadClient(input);
    }

    internal static ClientSecrets ReadClient(Stream input)
    {
        using var json = JsonDocument.Parse(input);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object ||
            !installed.TryGetProperty("client_id", out var id) || id.ValueKind != JsonValueKind.String ||
            !installed.TryGetProperty("client_secret", out var secret) || secret.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()) || string.IsNullOrWhiteSpace(secret.GetString()))
            throw new InvalidDataException(Unavailable);
        return new ClientSecrets { ClientId = id.GetString(), ClientSecret = secret.GetString() };
    }

    private async Task<DriveSyncClient> Google(bool interactive, Action<SyncState> checkpoint, CancellationToken ct)
    {
        if (ClientFactory != null) return ClientFactory(false, checkpoint);
        await authorizing.WaitAsync(ct);
        try { return new DriveSyncClient(http ?? await Authorize(interactive, ct), checkpoint); }
        finally { authorizing.Release(); }
    }

    private async Task<HttpClient> Authorize(bool interactive, CancellationToken ct)
    {
        var config = ConfiguredClient();
        var store = new RefreshStore(profiles, config.ClientId);
        lock (StateGate)
        {
            ct.ThrowIfCancellationRequested();
            credentials = store;
        }
        if (!interactive && await store.GetAsync<TokenResponse>("user") is null)
            throw new InvalidOperationException("Select Sync to reconnect to Google Drive.");
        // A fresh SDK receiver owns each browser attempt. Never reuse a callback
        // or expose the browser URL from an exception in the desktop UI.
        UserCredential auth;
        try
        {
            auth = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                new GoogleAuthorizationCodeFlow.Initializer { ClientSecrets = config },
                ["https://www.googleapis.com/auth/drive.appdata"], "user", true, ct, store, CodeReceiver);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception e)
        {
            lock (StateGate) if (credentials == store) credentials = null;
            ct.ThrowIfCancellationRequested();
            string reason = e switch
            {
                TokenResponseException { Error.Error: "access_denied" } => "Google Drive access was declined.",
                NotSupportedException => "Could not open your default browser.",
                System.Net.HttpListenerException or System.Net.Sockets.SocketException =>
                    "BoostSSH could not receive the browser response on this PC.",
                _ => "Google sign-in did not finish."
            };
            throw new InvalidOperationException(reason + " Close the old browser tab and select Sync to try again.");
        }
        lock (StateGate)
        {
            ct.ThrowIfCancellationRequested();
            return http = new HttpClient(new Access(auth));
        }
    }

    internal async Task<HttpClient> TranscriptClient()
    {
        if (!State.IsLinked) throw new InvalidOperationException("Connect Google Drive first.");
        using var session = DriveCancellation(default);
        await Google(true, _ => { }, session.Token);
        session.Token.ThrowIfCancellationRequested();
        return http ?? throw new InvalidOperationException("Reconnect Google Drive.");
    }

    private async Task<DriveSyncClient> TeamClient(Action<SyncState> checkpoint, CancellationToken ct)
    {
        if (ClientFactory != null) return ClientFactory(true, checkpoint);
        if (teamHttp != null) return new DriveSyncClient(teamHttp, checkpoint);
        var config = ConfiguredClient();
        var store = new RefreshStore(profiles, config.ClientId + ".collections");
        lock (StateGate)
        {
            ct.ThrowIfCancellationRequested();
            teamCredentials = store;
        }
        var auth = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            new GoogleAuthorizationCodeFlow.Initializer { ClientSecrets = config },
            ["https://www.googleapis.com/auth/drive.appdata", "https://www.googleapis.com/auth/drive"],
            "collections", true, ct, store, null);
        lock (StateGate)
        {
            ct.ThrowIfCancellationRequested();
            teamHttp = new HttpClient(new Access(auth));
            return new DriveSyncClient(teamHttp, checkpoint);
        }
    }

    private CancellationTokenSource DriveCancellation(CancellationToken caller)
    {
        lock (StateGate)
            return CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, driveSession.Token, caller);
    }

    // The server acknowledges exactly what the client sent, not edits made after
    // its last checkpoint. Advance this baseline independently of the live view.
    private sealed class DrivePass(Account owner, CancellationToken token, bool personal)
    {
        internal SyncState Baseline = owner.State;
        internal bool Personal = personal;
        internal void Save(SyncState next)
        {
            owner.Commit(Baseline, next, Personal, token);
            Baseline = next;
        }
    }

    public Task<TeamView?> Shared(Func<DriveSyncClient, SyncState, CancellationToken, Task<TeamView?>> operation) =>
        Shared(operation, null, default);

    private Task<TeamView?> Shared(Func<DriveSyncClient, SyncState, CancellationToken, Task<TeamView?>> operation,
        Action? validate, CancellationToken cancellationToken) =>
        WithTeam((client, pass, token) => operation(client, pass.Baseline, token), validate, cancellationToken);

    private async Task<TeamView?> WithTeam(Func<DriveSyncClient, DrivePass, CancellationToken, Task<TeamView?>> operation,
        Action? validate, CancellationToken cancellationToken)
    {
        if (!State.IsLinked) throw new InvalidOperationException("Connect your personal Drive vault first.");
        using var timeout = DriveCancellation(cancellationToken);
        var token = timeout.Token;
        await teamWriter.WaitAsync(token);
        try
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var pass = new DrivePass(this, token, false);
            var client = await TeamClient(pass.Save, token);
            lock (StateGate)
            {
                token.ThrowIfCancellationRequested();
                validate?.Invoke();
                pass.Baseline = State;
            }
            return await operation(client, pass, token);
        }
        finally { teamWriter.Release(); Changed?.Invoke(); }
    }

    public Task SaveCollection(Func<DriveSyncClient, SyncState, CancellationToken, Task<SyncState>> update) =>
        SaveCollection(update, null, default);

    private Task SaveCollection(Func<DriveSyncClient, SyncState, CancellationToken, Task<SyncState>> update,
        Action? validate, CancellationToken cancellationToken)
    {
        return WithTeam(async (client, pass, token) =>
        {
            pass.Save(await update(client, pass.Baseline, token));
            // The link is durable. An overlapping personal sync retains it as
            // a pending edit and schedules the upload using its own sequence.
            if (!await personalWriter.WaitAsync(0, token)) { Schedule(); return null; }
            try
            {
                pass.Personal = true;
                pass.Baseline = State;
                pass.Save(await client.SyncAsync(pass.Baseline, token));
            }
            finally { personalWriter.Release(); }
            return null;
        }, validate, cancellationToken);
    }

    public async Task BackgroundSync()
    {
        if (!State.IsLinked || shutdown.IsCancellationRequested) return;
        try { await Run(false, null); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Status = "Sync paused · " + Failure(e); Changed?.Invoke(); }
    }

    internal static string Failure(Exception e) => e switch
    {
        InvalidOperationException or InvalidDataException or FormatException => e.Message,
        OperationCanceledException => "Cancelled",
        AuthenticationTagMismatchException => "Check the recovery code. The encrypted data could not be verified.",
        _ => "Could not verify the vault. Check your connection and Google authorization."
    };

    public async Task Run(bool interactive, Func<IReadOnlyList<DriveVault>, Task<(DriveVault? Vault, string Code)?>>? choose,
        string? recoveryCode = null, CancellationToken cancellationToken = default)
    {
        using var timeout = DriveCancellation(cancellationToken);
        var ct = timeout.Token;
        await personalWriter.WaitAsync(ct);
        try
        {
            if (Broker != null)
            {
                await RemoteSync(interactive, choose, recoveryCode, ct);
                return;
            }
            var pass = new DrivePass(this, ct, true);
            // Google stops its loopback listener as soon as this token is cancelled.
            // Only the user, the sign-in window or shutdown may end the browser wait.
            DriveSyncClient google;
            if (interactive && http == null && ClientFactory == null)
            {
                using var browser = CancellationTokenSource.CreateLinkedTokenSource(ct);
                signIn = browser;
                Status = "Keep this window open and finish Google sign-in in your browser.";
                try
                {
                    Changed?.Invoke();
                    google = await Google(true, pass.Save, browser.Token);
                }
                catch (OperationCanceledException) when (browser.IsCancellationRequested)
                {
                    if (!ct.IsCancellationRequested) Status = "Sign-in cancelled. Close the old browser tab and select Sync to try again.";
                    return;
                }
                finally { signIn = null; }
            }
            else
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                google = await Google(interactive, pass.Save, ct);
            }
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            Status = "Connecting to Google Drive…";
            Changed?.Invoke();
            pass.Baseline = State;
            if (recoveryCode != null)
                pass.Save(await google.RecoverAsync(pass.Baseline, recoveryCode, ct));
            else if (!pass.Baseline.IsLinked)
            {
                if (choose == null) return;
                var vaults = await google.DiscoverAsync(ct);
                // Finding the personal recovery key on a second device can take
                // longer than a network operation. Shutdown still cancels this token.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                var selection = await choose(vaults);
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                ct.ThrowIfCancellationRequested();
                pass.Baseline = State;
                if (selection == null) { Status = "Saved on this PC"; return; }
                var (vault, code) = selection.Value;
                if (vault != null)
                {
                    var restored = await google.RestoreAsync(vault, code, ct);
                    restored.MergeLocal(pass.Baseline);
                    pass.Save(restored);
                }
                else
                {
                    if (vaults.Count > 0) throw new InvalidOperationException("Select an existing vault.");
                    pass.Save(await google.CreateAsync(code, pass.Baseline, ct));
                }
            }
            Status = "Syncing encrypted configuration…";
            pass.Baseline = State;
            pass.Save(await google.SyncAsync(pass.Baseline, ct));
            lock (StateGate)
            {
                ct.ThrowIfCancellationRequested();
                FinishSync(State.HasPendingChanges);
                Status = State.Conflicts.Count > 0 ? $"{State.Conflicts.Count} conflicts · choose Sync to review"
                    : State.HasPendingChanges ? "Saved on this PC" : $"Synced at {DateTime.Now:t}";
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { Status = Failure(e); throw; }
        finally { personalWriter.Release(); Changed?.Invoke(); }
    }

    public void SignOut()
    {
        lock (StateGate)
        {
            var previous = driveSession;
            driveSession = new();
            previous.Cancel();
            previous.Dispose();
            CancelSchedule();
            if (Broker == null)
            {
                string clientId = credentials?.ClientId ?? ConfiguredClient().ClientId;
                (credentials ?? new RefreshStore(profiles, clientId)).Revoke();
                (teamCredentials ?? new RefreshStore(profiles, clientId + ".collections")).Revoke();
                credentials = teamCredentials = null;
                teamHttp?.Dispose();
                http?.Dispose();
                teamHttp = http = null;
                Status = "Signed out · local records retained";
            }
        }
        if (Broker != null) Update(Broker.Call<AccountView>("signout"));
        else Changed?.Invoke();
    }

    public void Dispose()
    {
        shutdown.Cancel();
        teamHttp?.Dispose();
        http?.Dispose();
    }
}
