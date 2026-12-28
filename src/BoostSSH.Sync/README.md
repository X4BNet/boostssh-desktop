# BoostSSH configuration compatibility

The Windows client reads and writes the Android Drive format. It uses Google's Drive v3 API with the same app data folder, application properties and immutable object names as Android. Each device has its own installation UUID and sequence numbers.

## Connecting

Use a Google desktop OAuth client from the same Google Cloud project as Android. Choose the same Google account on both devices. Personal sync requests the Drive app data scope. Opening a team folder requires separate consent for the Drive scope, plus access to the same personal vault.

For an existing vault, select it and enter its BSR1 recovery code. On a new account, save the generated recovery code before creating the vault. An empty listing can also mean the wrong Google account or Google Cloud project. Check those before creating a new vault.

The library never obtains or saves Google tokens. The desktop account component authenticates HTTP requests and protects local state with Windows DPAPI. The byte array returned by SyncState.Export contains sensitive plaintext. Protect it immediately and clear the array after use.

Local edits stay available while Drive transfers run. Each operation starts from a snapshot and the account reconciles intervening edits before committing a result. For a personal upload, the client advances its baseline to the exact checkpoint it sent. Changes made after that point remain pending when Drive acknowledges the upload. Team and personal operations retain separate upload reservations and keep the highest verified receipts for each installation in the same epoch.

## What crosses devices

* Personal Drive snapshots carry profiles, jump routes, groups and memberships, logins, startup snippets, saved forwards, host records, team links, private login assignments and the Android preference allowlist. [Kubernetes profiles](../../docs/Kubernetes.md#sync-and-passphrases) include portable kubeconfigs and credentials. Device locks, agent forwarding permissions, OIDC sessions, local session state and terminal font size stay off Drive.
* The Windows mapper preserves Android's saved autoStart port-forward flag. Loading a vault never starts a forward or grants SSH agent access. Conflicting host and forwarding records stay unavailable until reviewed.
* Team views require a fresh folder permission and vault check. The durable personal state keeps the team link, authenticated sequence history, membership IDs and any encrypted pending publication. It does not embed the team's address book. Publishing duplicates only the reviewed profile and its dependencies with fresh IDs. Logins and their keys are excluded unless explicitly selected. Startup snippets may themselves contain sensitive text.
* Local files use the separate Android format 2 backup envelope and format 1 payload. A backup passphrase is independent of the Drive recovery code. Import verifies the complete authentication tag before parsing rows and returns a merged copy. Absence never deletes an existing record. A newer row wins and a deletion wins a timestamp tie. The desktop caller writes to a temporary file before replacing a destination.

## Failure handling and limits

Every current-epoch snapshot is authenticated before selecting the newest sequence for its installation. Conflicting sequence assignments, older histories, incomplete listings and changed recovery headers stop the pass. The account checkpoints an encrypted pending snapshot before upload. A retry reconciles an accepted upload, reuses identical staged content or reserves a later sequence for changed content. The upload receipt and a full byte-for-byte read-back must match.

A conflict keeps the concurrent alternatives until the reviewed versions are explicitly resolved. An edit racing a deletion can be recovered under a fresh UUID. The client prevents silent fallback to a direct route or an alternate login.

This implementation supports personal sync, joining and creating team folders, opening team profiles, leaving a team and publishing reviewed copies. Drive permission invitations, in-place edits to team records, key rotation management, browsing older Drive backups and retention pruning remain outside this implementation. Team creation interrupted between folder creation and the verified header can leave an empty folder. A changed key requires recovery with the current code. The local file importer rejects an unsafe resulting route or orphaned dependency instead of silently removing it.

## Verification

Run the [.NET 10 tests](../../tests/BoostSSH.Sync.Tests) from the repository root.

```powershell
dotnet test tests/BoostSSH.Sync.Tests/BoostSSH.Sync.Tests.csproj -c Release
```

The tests read synthetic Drive and local backup vectors from [the pinned contracts](../../contracts/formats/). These files are available without an Android checkout. For the optional cross-client check, run [Verify-Android.ps1](../../scripts/Verify-Android.ps1) with `-AndroidRoot` pointing to a compatible Android checkout. This path needs JDK 21 and Python 3. It uses fresh synthetic data and runs the Android and desktop codecs in both directions. For a sibling Android checkout that includes `scripts/contracts/verify.py`, run the following command.

```powershell
./scripts/Verify-Android.ps1 -AndroidRoot ../android-boostssh
```

See [contract maintenance](../../docs/contracts.md) for the update procedure. The HTTP tests use an in-memory Drive handler. Verify live authorization and device synchronization separately with the [two-device check](../../design/Parity.md#live-drive-acceptance).
