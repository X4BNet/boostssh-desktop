# BoostSSH Windows parity with Android

This map compares the full BoostSSH Android app with the Windows preview. For Linux, see [platform status](../docs/linux.md). Both clients test the [same synthetic records](../docs/contracts.md) for shared formats. A format match alone cannot confirm equivalent behavior in both apps.

**Implemented** covers the named behavior in source and tests. **Partial** identifies missing behavior. **Awaiting platform validation** requires evidence from deployed apps.

## Configuration shared across devices

| Android reference | Windows evidence and status | Acceptance check |
| --- | --- | --- |
| Encrypted local backup | **Implemented** · [Import and export](../src/BoostSSH.Sync/LocalBackup.cs) and [Android format tests](../tests/BoostSSH.Sync.Tests/AndroidInteropTests.cs). | Export on Android, edit on Windows and reopen in Java. Check linked identities, snippets and forwards. A bad passphrase must leave existing data intact. |
| Personal Drive sync | **Awaiting platform validation** · [Vault recovery, changes and retry](../src/BoostSSH/Account.cs) have [simulated Drive tests](../tests/BoostSSH.Sync.Tests/DriveClientTests.cs). | Follow the [live test](#live-drive-acceptance). |
| Shared collections, history and key rotation | **Partial** · [Create, join, publish and leave](../src/BoostSSH/Sharing.cs), with [permission tests](../tests/BoostSSH.Sync.Tests/TeamTests.cs). Invitations, in-place edits, rotation, dated restores and pruning remain. | With two accounts, publish without credentials, downgrade an editor to reader and then revoke access. Verify stale writes fail and the private login stays private. |
| Connection symbols, custom images and emoji | **Implemented** · [Picker](../src/BoostSSH/ConnectionIconPicker.cs), [image handling](../src/BoostSSH/ConnectionIconImage.cs), [offline search](../src/BoostSSH/EmojiSearch.cs), [personal preferences](../src/BoostSSH/ConnectionIcon.cs) and [Android format tests](../tests/BoostSSH.Sync.Tests/AndroidInteropTests.cs). The [renderer tests](../tests/BoostSSH.Tests/BadgeRenderingTests.cs) check flags, joined emoji and the catalog at small sizes. | Set a symbol and flag from the editor and row menu. Confirm recent emoji stay local. Use a dedicated Drive test account, clear the override on Android and verify the desktop default returns. Keep cluster and connection keys distinct. |

### Live Drive acceptance

Use test accounts and a desktop OAuth client in the same Google project as the Android test build. Follow [Windows setup](../docs/Windows.md#sharing-configuration-with-android). Recover one vault on both devices. Edit a grouped profile with a jump route and startup snippet in each direction. Disconnect both, edit one record on Windows and delete it on Android. Reconnect, resolve the conflict and restart both clients. Expect the same records without duplicates, unrequested listeners or granted agent permissions.

## Connections and daily use

After the live Drive check, prioritize honoring imported terminal preferences, reconnecting dropped sessions and verifying forwarding selections against Android.

| Android reference | Windows evidence and status | Next check or gap |
| --- | --- | --- |
| Quick connect and address book | **Implemented** · [Launcher](../src/BoostSSH/Launcher.cs) and [workflow tests](../tests/BoostSSH.Tests/WindowTests.cs) cover quick connect, save, search, duplicate, groups and identity links. | Enter opens a unique match. Ambiguous input must leave the selection editable. |
| SSH trust and authentication | **Implemented** · [libssh shell](../src/BoostSSH.Transport/SshShell.cs) and [loopback tests](../tests/BoostSSH.Transport.Tests/SshShellTests.cs) cover host checks, passwords, keys and jump routes. | Reject changed host keys before authentication. Test a different identity on each hop. |
| SSH agent forwarding | **Implemented** · [Device-local grants](../src/BoostSSH/BrokerAgent.cs) support Off, Selected and All per destination on Windows and Linux. See [setup](../docs/Agent.md#forward-keys-to-one-remote-terminal). | Confirm new devices start with forwarding off after restore. Recheck permissions after changing a route or login. |
| Identity export | **Partial** · [Identity editor](../src/BoostSSH/Editors.cs) imports keys. | Review export controls separately. |
| Session reconnect | **Partial** · [Worker reattachment](../tests/BoostSSH.Tests/SupervisorTests.cs) and [move and detach](../tests/BoostSSH.Tests/WindowTests.cs) preserve a live session. Explicit reconnect after network loss remains. | Restart the desktop without replaying startup commands. A dropped transport should require a new connection. |
| Terminal preferences and shortcut layout | **Partial** · [Synced settings](../tests/BoostSSH.Sync.Tests/AndroidInteropTests.cs) survive import. [New views](../src/BoostSSH/SessionWindow.cs) use `xterm`, [SSH](../src/BoostSSH.Transport/SshOptions.cs) defaults to `xterm-256color` and [Backspace](../src/BoostSSH.TerminalView/TerminalControl.Input.cs) defaults to 127. | Apply saved terminal type and Backspace override. Compare PTY type and emitted F1, Home and Backspace bytes before and after reattachment. Add shortcut editing. |
| Snippet drafts | **Partial** · [Test a draft](../src/BoostSSH/Editors.cs) and [review a saved snippet](../tests/BoostSSH.Tests/TerminalCommandTests.cs) exist. Advanced editing and draft recovery remain. | Return from a test with the draft, selection and undo history intact. Preserve the original startup assignment. |
| Local, remote and SOCKS forwarding | **Partial** · [Reviewed local rules](../src/BoostSSH/SavedForwards.cs) are session-bound. [Tests](../tests/BoostSSH.Tests/PortRuleTests.cs) exclude unsupported modes. | Add remote and SOCKS modes and independent tunnel management. Verify two listeners can stop independently. |
| Remote file workspace | **Partial** · [SFTP](../tests/BoostSSH.Transport.Tests/SshShellTests.cs) and [browser tests](../tests/BoostSSH.Tests/FileUiTests.cs) cover browse, download and upload to new names. | Add editing, working copies and transfer history. Interrupt a save, change the remote file and recover both versions. |
| Transcript upload | **Partial** · [Recording and search](../tests/BoostSSH.Transcripts.Tests/TranscriptTests.cs) and [manual encrypted transfer](../tests/BoostSSH.Transcripts.Tests/DriveTests.cs) exist. | Queue automatic uploads. Restart offline and verify one upload per recording after recovery. |
| Container terminals and Helm | **Partial** · [Pinned official downloads](../tests/BoostSSH.Kubernetes.Tests/VerifiedToolsTests.cs) and [read-only queries](../src/BoostSSH.Kubernetes/ClusterActions.cs) exist. | Validate logs and Helm history on a disposable cluster. Add SSH routes, refreshed credentials, reviewed changes, container terminals, files and Helm operations. |
| Lock, settings and capture protection | **Partial** · [PIN](../tests/BoostSSH.Tests/WindowTests.cs) and theme settings exist. Windows Hello, language selection and protected previews remain. | Check lock, resume and task-switcher previews with two visible windows and one minimized session. |

## Platform and maintenance checks

- **Awaiting platform validation.** [Worker tests](../tests/BoostSSH.Tests/ProcessTests.cs) cover local PTY, Telnet and SSH. [Mosh tests](../tests/BoostSSH.Transport.Tests/SshShellTests.cs) exercise bootstrap. Verify Mosh across a network change.
- Run [packaged FlaUI checks](../tests/BoostSSH.UiTests/Program.cs) on clean Windows 10 and 11 x64 systems. Measure 100 authenticated sessions in separate windows and tabs, restart the desktop and verify worker continuity. Record package hash, memory, CPU and response time under mixed traffic. Package ARM64 without executing it.
- Review changes in Android’s main development branch against this map. If a shared format changes, update the [shared fixtures and checks](../docs/contracts.md), run the [interoperability script](../scripts/Verify-Android.ps1) and check both clients. Enforce [90% global branch coverage](../CONTRIBUTING.md#cross-platform-coverage) across both desktop platforms. Record the tested revision and remaining differences in the change description.

### Optional Android source review

Maintainers with access to an Android checkout can compare the Android main branch with the [reviewed inventory](../scripts/parity-baseline.json). Use the path to the Android checkout in place of `../android-boostssh`.

```powershell
git -C ../android-boostssh fetch origin main
python -B scripts/parity.py --android ../android-boostssh --target origin/main
```

The [inventory check](../scripts/parity.py) reads committed source and test trees. It skips the separate Lite app. A difference calls for review of changed behavior, tests and any affected shared formats. Use `--record` with a reviewed Android commit only after completing that review, then commit the resulting baseline with the desktop changes. Ordinary desktop builds and contract checks do not require the Android checkout.
