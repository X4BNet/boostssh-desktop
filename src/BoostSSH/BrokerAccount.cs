using Avalonia.Controls;
using Avalonia.Threading;
using BoostSSH.Sync;
using System.Text.Json;

namespace BoostSSH;

internal sealed partial class Account
{
    internal BrokerChannel? Broker => profiles.Broker;
    internal long Revision { get; private set; }
    internal bool AutoSchedule { get; init; } = true;
    private bool remoteSignOut;
    private bool remotePending;
    private int remoteTeamRequests;
    internal Func<IReadOnlyList<DriveVault>, Task<(DriveVault? Vault, string Code)?>>? ChooseVault;

    internal void RefreshBroker()
    {
        if (Broker != null) Update(Broker.Call<AccountView>("view"));
    }

    // A checkpoint may have downloaded changes while its upload is still
    // pending. Request the redacted projection only if the broker advanced.
    internal void RefreshDuringSync()
    {
        if ((Busy || Volatile.Read(ref remoteTeamRequests) != 0) &&
            Broker?.Call<AccountView?>("view", Revision) is { } latest) Update(latest);
    }

    internal void KubernetesChanged()
    {
        RefreshBroker();
        if (State.IsLinked) Schedule();
    }

    private void Update(AccountView result)
    {
        if (result.Revision < Revision) return;
        if (result.Revision != Revision)
        {
            State = SyncState.Import(result.Data);
            State.LinkedView = result.Linked;
            Revision = result.Revision;
        }
        Status = result.Status;
        remoteSignOut = result.CanSignOut;
        remotePending = result.Pending;
        Changed?.Invoke();
    }

    private async Task RemoteSync(bool interactive,
        Func<IReadOnlyList<DriveVault>, Task<(DriveVault? Vault, string Code)?>>? choose, string? code,
        CancellationToken token)
    {
        ChooseVault = choose;
        if (interactive && !(remoteSignOut && State.IsLinked))
        {
            signIn = new();
            Status = "Keep this window open and finish Google sign-in in your browser.";
        }
        else Status = "Syncing encrypted configuration…";
        Changed?.Invoke();
        try
        {
            var result = await Broker!.Request<AccountView>("sync", new SyncRequest(interactive, choose != null, code), token);
            token.ThrowIfCancellationRequested();
            if (result.Linked && result.Revision >= Revision) FinishSync(result.Pending);
            Update(result);
        }
        catch when (!token.IsCancellationRequested) { RefreshAfterFailure(); throw; }
        finally
        {
            signIn?.Dispose();
            signIn = null;
            ChooseVault = null;
        }
    }

    internal Task Backup(string file, string password, bool export) => Backup(file, password, export, null, default);

    internal async Task Backup(string file, string password, bool export,
        AuthorizeChange? authorize, CancellationToken cancellationToken,
        SyncState? exportState = null)
    {
        if (Broker != null)
        {
            Update(await Broker.Request<AccountView>("backup", new BackupRequest(file, password, export), cancellationToken));
            if (!export && State.IsLinked) Schedule();
        }
        else if (export) await AtomicFile.Write(file,
            stream => LocalBackup.ExportAsync(exportState ?? State, stream, password, cancellationToken), true);
        else
        {
            await using var input = File.OpenRead(file);
            await Import(input, password, authorize, cancellationToken);
        }
    }

    private void RefreshAfterFailure()
    {
        // A link or upload checkpoint may already be durable even if Drive
        // never acknowledged it. Keep the original error if the window locked.
        try { RefreshBroker(); }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException or IOException) { }
    }

    internal async Task<CollectionView?> Team(TeamRequest request)
    {
        if (Broker != null)
        {
            // Publish is bound to the revision reviewed by the user. Other
            // collection commands can start from the latest personal view.
            if (request.Action != "publish") RefreshDuringSync();
            CollectionView? result;
            // Joining or creating a collection may commit a personal link
            // before its Drive upload returns to this window.
            Interlocked.Increment(ref remoteTeamRequests);
            try { result = await Broker.Request<CollectionView?>("team", request with { Revision = Revision }); }
            catch
            {
                RefreshAfterFailure();
                if (remotePending) Schedule();
                throw;
            }
            finally { Interlocked.Decrement(ref remoteTeamRequests); }
            RefreshBroker();
            if (remotePending) Schedule();
            return result;
        }
        var view = await TeamOperation(request);
        return view == null ? null : CollectionView.From(view) with { Identities = [..view.Identities] };
    }

    internal async Task<TeamView?> TeamOperation(TeamRequest request, Action? validate = null,
        CancellationToken cancellationToken = default)
    {
        switch (request.Action)
        {
            case "join":
                await SaveCollection((api, state, ct) => api.JoinCollectionAsync(state, request.Id, request.Code!, ct),
                    validate, cancellationToken);
                return null;
            case "create":
                await SaveCollection((api, state, ct) => api.CreateCollectionAsync(state, request.Id, request.Name!, request.Code!, ct),
                    validate, cancellationToken);
                return null;
            case "read": return await Shared(async (api, state, ct) => await api.OpenCollectionAsync(state, request.Id, ct),
                    validate, cancellationToken);
            case "publish":
                return await Shared(async (api, state, ct) => await api.PublishConnectionAsync(state, request.Id,
                    state.PreviewPublication(request.Name!, request.Include), ct),
                    validate, cancellationToken);
            default: throw new InvalidDataException();
        }
    }
}

internal sealed partial class App
{
    private IReadOnlyList<Window> AvailableOwners => lifetime?.Windows ??
        (launcher == null ? Array.Empty<Window>() : new[] { launcher });

    internal async Task<object?> FromBroker(string op, JsonElement payload)
    {
        if (op == "vaults")
        {
            var choices = payload.Deserialize<DriveVault[]>()!;
            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Account.ChooseVault == null || unlocking != null) return null;
                var picked = await Account.ChooseVault(choices);
                return picked == null ? null : new VaultSelection(picked.Value.Vault, picked.Value.Code);
            });
        }
        if (op == "passphrase")
        {
            string name = payload.GetString()!;
            return await Dispatcher.UIThread.InvokeAsync(async () =>
                unlocking == null && AvailableOwners.LastOrDefault() is { } owner
                    ? await Ui.Ask(owner, name, "Private key passphrase", true) : null);
        }
        if (op != "approve") throw new InvalidDataException();
        var request = payload.Deserialize<AgentCallerRequest>()!;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (quitting || unlocking != null || Control == null) return new AgentCallerAnswer();
            if (agentTray != null && AvailableOwners.Count == 0) ShowLauncher();
            Window? owner = AvailableOwners.LastOrDefault(w => w.IsActive) ?? launcher ?? AvailableOwners.FirstOrDefault();
            if (owner == null) return new AgentCallerAnswer();
            owner.Activate();
            var answer = await AgentPrompt.Ask(owner, request, Control.Closed);
            return unlocking == null && !quitting ? answer : new AgentCallerAnswer();
        });
    }
}
