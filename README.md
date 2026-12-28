# BoostSSH Desktop

WARNING: This is still a WIP. Do not use this yet.

BoostSSH is a desktop SSH client with a quick-connect field, a saved address book and detachable terminals. It uses C#, .NET 10, Avalonia and libssh. On Windows and Linux each connection runs in a separate worker so that a restarted desktop can reattach to active sessions.

| Target | Status | Build |
| --- | --- | --- |
| Windows 10 (1809+) and 11, x64 | Unsigned preview. Standalone EXE. | [Windows CI](.github/workflows/windows.yml) |
| Windows ARM64 | Cross-compiled only. Untested. | [Windows CI](.github/workflows/windows.yml) |
| Linux x64 | Desktop preview with SSH, SFTP, local shells and recovery. [Installation and requirements](docs/linux.md). | [Linux CI](.github/workflows/linux.yml) |

## Download

Choose a version or a `git-<commit>` preview from [Releases](https://github.com/X4BNet/boostssh-desktop/releases). Download `BoostSSH-win-x64.exe` for Windows or `BoostSSH-linux-x64.tar.gz` for Linux. The separate Windows ARM64 build is untested.

These builds are unsigned. Compare the SHA-256 hash of your download with `SHA256SUMS`. Keep `BoostSSH-notices.zip` with the Windows executable. The Linux archive includes its notices.

For the dedicated Windows x64 MSIX, see [Store packaging and validation](docs/Store.md). Read the [Windows privacy policy](https://x4bnet.github.io/boostssh/privacy-windows.html) and [get the source for your version](docs/Source.md).

## Connect

1. Start the downloaded EXE on Windows or `./BoostSSH` on Linux. Enter an SSH destination such as `sam@build.example:2222` and press Enter. Choose **Save…** to keep it for later.
2. Check the server fingerprint against a trusted source before accepting a new host key.
3. Right-click the terminal or press **Shift+F10** for files, local port forwarding, snippets and session controls. Connections open in separate windows by default. Use **Move to window** to combine terminals, or turn on tabs in **Settings**.

For [SSH agent forwarding](docs/Agent.md#forward-keys-to-one-remote-terminal), choose BoostSSH keys or a system agent per connection. Windows can also forward a WSL agent or [provide keys to local applications](docs/Agent.md#set-up-windows-powershell).

Choose **Info…** from a terminal tab's right-click menu to see connection status, negotiated SSH ciphers and key exchange, PQC status, and live terminal bytes received/sent. Mosh shows its UDP endpoint and encryption separately from the SSH bootstrap; Telnet identifies its unencrypted transport. Counts cover terminal payload, excluding network overhead, file transfers and forwards. Latency is unavailable when the transport does not expose it.

**[Kubernetes workspaces](docs/Kubernetes.md)** require a user-installed kubectl on PATH. Choose Kubernetes beside Saved connections. The desktop uses the shared Android engine for interactive cluster features.

See [command-line launching and PowerToys search](docs/CommandLine.md) for saved-ID/ad hoc activation, agent startup, and the optional Command Palette companion.

To use Codex or another [local AI assistant](docs/AI.md), open **Settings → AI assistants**. Share selected SSH connections by alias, send a one-time terminal excerpt or review a proposed edit. Assistant access starts off.

See the [Windows guide](docs/Windows.md) for keyboard shortcuts, icons, groups, connection logs and settings. The [feature map](design/Parity.md) lists known differences from Android.

## Share configuration with Android

Official Windows and Linux [downloads](https://github.com/X4BNet/boostssh-desktop/releases), including new `git-<commit>` previews, have [Google Drive sync](docs/Windows.md#sharing-configuration-with-android) built in. Choose **Sync** and sign in with the same Google account as on Android. SSH and [encrypted backup files](docs/Windows.md#transfer-an-encrypted-file) work without a Google account.

The [shared format tests](docs/contracts.md) use a pinned set of synthetic files checked into this repository. Building and running these tests requires neither a Google account nor access to the Android repository.

## Build on Windows

Use an x64 Windows machine with PowerShell 7, Git, CMake, the [.NET 10 SDK](global.json), Visual Studio C++ desktop tools and the Windows SDK. A short checkout path helps the native toolchain. From the repository root, run these commands in PowerShell.

```powershell
./native/Build-Libssh.ps1 -RuntimeIdentifier win-x64
./scripts/Publish.ps1 -RuntimeIdentifier win-x64
```

The output is `artifacts/win-x64/BoostSSH.exe`. It includes the runtime, a NativeAOT worker and native dependencies that extract on launch. For ARM64 cross-compilation and SSH dependency details, see [native builds](native/README.md). For Linux, follow [the Linux build guide](docs/linux.md).

## Test and contribute

After publishing x64, install Python 3.11 or newer and use a disposable Python environment for the loopback tests.

```powershell
python -m pip install paramiko==5.0.0
./scripts/Test.ps1 -NativeWorker -CollectOnly
```

CI enforces at least **90% global branch coverage** using the Windows and Linux x64 suites. [Contributing](CONTRIBUTING.md) covers cross-client checks, packaged UI tests and the release checklist. Follow the [design guide](design/README.md) for interface work.

Use the [security reporting instructions](SECURITY.md) for sensitive issues. See [third-party notices](THIRD_PARTY_NOTICES.md) for dependencies and bundled assets.

## License

BoostSSH Desktop is free software. You can redistribute it and modify it under the GNU General Public License as published by the Free Software Foundation, either version 3 of the License or, at your option, any later version (SPDX `GPL-3.0-or-later`). It comes without warranty. See [LICENSE](LICENSE) for the terms.

The [shared format fixtures and verifier](contracts/) use [Apache-2.0](contracts/LICENSE). Fonts, data and third-party components retain their [respective licenses](THIRD_PARTY_NOTICES.md).

## Terminal settings per connection

Open **Terminal settings…** in a terminal's context menu to change font, font size, color scheme, margins, input and bell settings. The desktop editor provides a live preview and Save/Cancel controls.

Check **Save terminal settings in this connection** in the connection editor to use a separate profile. Its first terminal edit copies current global settings before applying the change. Until that edit it follows global settings. Unchecking uses global settings again and retains the saved copy for reuse. Connection profiles are included in Drive sync and encrypted backups; Android and desktop keep separate font size values in the profile.
