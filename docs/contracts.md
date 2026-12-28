# Shared format verification

The [BoostSSH Contracts project](https://github.com/X4BNet/boostssh-contracts) owns synthetic vault and local backup examples from both clients, an encrypted Android transcript, connection icon preferences and the common Kubernetes tool matrix. The [pin](../contracts/source.json) identifies the exact commit. Its [Apache-2.0 license](../contracts/LICENSE) covers the included fixtures, specifications and checker.

A normal checkout contains the entire test snapshot and requires no cross-repository token. Verify the snapshot with Python 3.11 or later.

```sh
python -B contracts/check.py --pinned
```

## Run the client checks

```sh
dotnet test tests/BoostSSH.Sync.Tests -c Release
dotnet test tests/BoostSSH.Transcripts.Tests -c Release
```

The .NET tests import and merge the vault pair and read encrypted backups. The transcript test opens an Android-created recording and verifies the session metadata and Unicode text. The Windows coverage run also exercises the icon decoder and [Kubernetes tool choices](../tests/BoostSSH.Kubernetes.Tests/VerifiedToolsTests.cs). See [fresh cross-client checks](../src/BoostSSH.Sync/README.md#verification) to exercise writers in both directions using a separate Android checkout.

## Update the snapshot

The [shared group contract](../contracts/formats/groups/README.md) defines the
personal catalog used by SSH and Kubernetes profiles. Broker and launcher
tests consume `ConnectionGroups.json` to check matching, mixed counts, folding,
search and membership edits. The [Kubernetes contract](../contracts/formats/kubernetes/README.md)
covers the encrypted address book, shared copies and protected credentials.
Fresh cross-client tests pass a routed multi-context profile and a locked profile
through the Android and desktop vault and backup codecs.

Use a clean checkout of the contracts repository at a reviewed commit. From that checkout, run the following commands once for each client you maintain. Replace the path with your client checkout.

```sh
python -B export.py ../boostssh-desktop
python -B export.py ../boostssh-desktop --check
```

Return to the client, run its tests, review the entire `contracts/` diff and commit it together with any compatibility changes. Use the same contracts revision in both consumers. The export checks the Git content and the manifest. An existing client pin and files must verify before replacement. Resolve any local edits first. Changes to the format examples belong in the contracts repository.

Never use a live Drive account, a real recovery key or a personal profile as test input. The synthetic examples contain published test secrets.
