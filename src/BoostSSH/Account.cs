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
    private string Key => "Google." + clientId;
    internal string ClientId => clientId;
    public Task StoreAsync<T>(string key, T value)
    {
        if (value is TokenResponse { RefreshToken.Length: > 0 } token)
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
    public Task ClearAsync() { profiles.Remove(Key); return Task.CompletedTask; }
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
    private readonly SemaphoreSlim serial = new(1, 1);
    private HttpClient? http;
    private DriveSyncClient? client;
    private RefreshStore? credentials, teamCredentials;
    private HttpClient? teamHttp;
    private DriveSyncClient? teams;
    public SyncState State { get; private set; }
    public bool Busy { get; private set; }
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

    internal async Task Import(Stream source, string password,
        Action<SyncState, SyncState, Action>? commitImport, CancellationToken cancellationToken)
    {
        if (!await serial.WaitAsync(0)) throw new InvalidOperationException("A sync operation is already running.");
        try
        {
            Busy = true;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellationToken);
            var previous = State;
            var next = await LocalBackup.ImportAsync(previous, source, password, cancellation.Token);
            void Publish()
            {
                cancellation.Token.ThrowIfCancellationRequested();
                Commit(next);
            }
            // The broker validates the complete merge and publishes it under
            // the same authorization lock. A rejected import never reaches disk.
            if (commitImport == null) Publish();
            else commitImport(previous, next, Publish);
            if (State.IsLinked) Schedule();
        }
        finally { Busy = false; serial.Release(); Changed?.Invoke(); }
    }

    private void Commit(SyncState state)
    {
        // A pending upload checkpoint must reach encrypted durable storage before POST.
        var bytes = state.Export();
        try { lock (profiles) profiles.Set("vault", bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        State = state;
    }

    public void Edit(Action<SyncState> change) => Edit(change, null);

    internal void Edit(Action<SyncState> change, Action<SyncState, SyncState, Action>? commitEdit)
    {
        if (Busy) throw new InvalidOperationException("Sync in progress. Please try again when it completes.");
        if (Broker != null)
        {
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
        var bytes = previous.Export();
        try
        {
            var next = SyncState.Import(bytes);
            change(next);
            // The broker publishes an approved draft under its authorization
            // lock, so revocation cannot race between validation and storage.
            if (commitEdit == null) Commit(next);
            else commitEdit(previous, next, () => Commit(next));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        Changed?.Invoke();
        if (State.IsLinked) Schedule();
    }

    private async void Schedule()
    {
        if (!AutoSchedule) return;
        delay?.Cancel();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        delay = pending;
        try { await Task.Delay(TimeSpan.FromSeconds(5), pending.Token); }
        catch (OperationCanceledException) { return; }
        finally { if (delay == pending) delay = null; }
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
            if (Busy) return false;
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

    private async Task<DriveSyncClient> Google(bool interactive, CancellationToken ct)
    {
        if (ClientFactory != null) return ClientFactory(false, Commit);
        if (client != null) return client;
        var config = ConfiguredClient();
        credentials = new RefreshStore(profiles, config.ClientId);
        if (!interactive && await credentials.GetAsync<TokenResponse>("user") is null)
            throw new InvalidOperationException("Select Sync to reconnect to Google Drive.");
        // A fresh SDK receiver owns each browser attempt. Never reuse a callback
        // or expose the browser URL from an exception in the desktop UI.
        UserCredential auth;
        try
        {
            auth = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                new GoogleAuthorizationCodeFlow.Initializer { ClientSecrets = config },
                ["https://www.googleapis.com/auth/drive.appdata"], "user", true, ct, credentials, CodeReceiver);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception e)
        {
            credentials = null;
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
        http = new HttpClient(new Access(auth));
        return client = new DriveSyncClient(http, Commit);
    }

    internal async Task<HttpClient> TranscriptClient()
    {
        if (!State.IsLinked) throw new InvalidOperationException("Connect Google Drive first.");
        await Google(true, shutdown.Token);
        return http ?? throw new InvalidOperationException("Reconnect Google Drive.");
    }

    private async Task<DriveSyncClient> TeamClient(CancellationToken ct)
    {
        if (ClientFactory != null) return ClientFactory(true, Commit);
        if (teams != null) return teams;
        var config = ConfiguredClient();
        teamCredentials = new RefreshStore(profiles, config.ClientId + ".collections");
        var auth = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            new GoogleAuthorizationCodeFlow.Initializer { ClientSecrets = config },
            ["https://www.googleapis.com/auth/drive.appdata", "https://www.googleapis.com/auth/drive"],
            "collections", true, ct, teamCredentials, null);
        teamHttp = new HttpClient(new Access(auth));
        return teams = new DriveSyncClient(teamHttp, Commit);
    }

    public async Task<TeamView?> Shared(Func<DriveSyncClient, SyncState, CancellationToken, Task<TeamView?>> operation)
    {
        if (!State.IsLinked) throw new InvalidOperationException("Connect your personal Drive vault first.");
        if (!await serial.WaitAsync(0)) throw new InvalidOperationException("Sync already in progress.");
        try
        {
            Busy = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var client = await TeamClient(timeout.Token);
            return await operation(client, State, timeout.Token);
        }
        finally { Busy = false; serial.Release(); Changed?.Invoke(); }
    }

    public Task SaveCollection(Func<DriveSyncClient, SyncState, CancellationToken, Task<SyncState>> update)
    {
        return Shared(async (client, personal, token) =>
        {
            var linked = await update(client, personal, token);
            Commit(linked);
            Commit(await client.SyncAsync(linked, token));
            return null;
        });
    }

    public async Task BackgroundSync()
    {
        if (!State.IsLinked || Busy || shutdown.IsCancellationRequested) return;
        try { await Run(false, null); }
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
        string? recoveryCode = null)
    {
        if (Broker != null)
        {
            await RemoteSync(interactive, choose, recoveryCode);
            return;
        }
        if (!await serial.WaitAsync(0))
        {
            if (recoveryCode != null) throw new InvalidOperationException("Wait for sync to finish before recovering.");
            return;
        }
        Busy = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            var ct = timeout.Token;
            // Google stops its loopback listener as soon as this token is cancelled.
            // Only the user, the sign-in window or shutdown may end the browser wait.
            DriveSyncClient google;
            if (interactive && client == null && ClientFactory == null)
            {
                using var browser = CancellationTokenSource.CreateLinkedTokenSource(ct);
                signIn = browser;
                Status = "Keep this window open and finish Google sign-in in your browser.";
                try
                {
                    Changed?.Invoke();
                    google = await Google(true, browser.Token);
                }
                catch (OperationCanceledException) when (browser.IsCancellationRequested)
                {
                    Status = "Sign-in cancelled. Close the old browser tab and select Sync to try again.";
                    return;
                }
                finally { signIn = null; }
            }
            else
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                google = await Google(interactive, ct);
            }
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            Status = "Connecting to Google Drive…";
            Changed?.Invoke();
            if (recoveryCode != null)
                Commit(await google.RecoverAsync(State, recoveryCode, ct));
            else if (!State.IsLinked)
            {
                if (choose == null) return;
                var vaults = await google.DiscoverAsync(ct);
                // Finding the personal recovery key on a second device can take
                // longer than a network operation. Shutdown still cancels this token.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                var selection = await choose(vaults);
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                if (selection == null) { Status = "Saved on this PC"; return; }
                var (vault, code) = selection.Value;
                if (vault != null)
                {
                    var restored = await google.RestoreAsync(vault, code, ct);
                    restored.MergeLocal(State);
                    Commit(restored);
                }
                else
                {
                    if (vaults.Count > 0) throw new InvalidOperationException("Select an existing vault.");
                    Commit(await google.CreateAsync(code, State, ct));
                }
            }
            Status = "Syncing encrypted configuration…";
            Commit(await google.SyncAsync(State, ct));
            // A manual or periodic sync already included the pending edits.
            // Keep their retry scheduled if the operation failed.
            delay?.Cancel();
            Status = State.Conflicts.Count > 0 ? $"{State.Conflicts.Count} conflicts · choose Sync to review"
                : $"Synced at {DateTime.Now:t}";
        }
        catch (Exception e) { Status = Failure(e); throw; }
        finally { Busy = false; serial.Release(); Changed?.Invoke(); }
    }

    public void SignOut()
    {
        if (Busy) throw new InvalidOperationException("Wait for sync to finish.");
        delay?.Cancel();
        if (Broker != null) { Update(Broker.Call<AccountView>("signout")); return; }
        string clientId = credentials?.ClientId ?? ConfiguredClient().ClientId;
        (credentials ?? new RefreshStore(profiles, clientId)).ClearAsync().GetAwaiter().GetResult();
        (teamCredentials ?? new RefreshStore(profiles, clientId + ".collections")).ClearAsync().GetAwaiter().GetResult();
        credentials = teamCredentials = null;
        teamHttp?.Dispose();
        teams = null;
        http?.Dispose();
        http = null;
        client = null;
        Status = "Signed out · local records retained";
        Changed?.Invoke();
    }

    public void Dispose()
    {
        shutdown.Cancel();
        teamHttp?.Dispose();
        http?.Dispose();
    }
}
