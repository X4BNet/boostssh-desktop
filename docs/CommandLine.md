# Command line and PowerToys search

BoostSSH uses CommandDotNet for its public command line. Run `BoostSSH.exe --help` for the options. Help and invalid syntax return without starting a profile or credential broker. Normal activation opens the launcher. Connection requests work on cold start and forward to an existing instance for the same profile.

```powershell
# Saved connection ID from the opt-in search catalogue:
./BoostSSH.exe --connect 12345678-1234-1234-1234-123456789abc --new-window
./BoostSSH.exe open 12345678-1234-1234-1234-123456789abc --tab

# Ad hoc destinations are not saved:
./BoostSSH.exe ssh alice@build.example:2222 --new-window
./BoostSSH.exe --destination build.example --username alice --port 2222 --protocol mosh
./BoostSSH.exe --destination cmd --protocol local --name "Local work" --tab

# Run a saved startup snippet after the normal confirmation:
./BoostSSH.exe --connect 12345678-1234-1234-1234-123456789abc --snippet 87654321-4321-4321-4321-cba987654321

# Windows: start the configured agent with a notification-area icon:
./BoostSSH.exe --agent
./BoostSSH.exe start-agent
```

Use either `--new-window` or `--tab`. Without either, normal tab preferences apply. Destination options `--username`, `--port`, `--name`, and `--protocol` apply to ad hoc destinations; they cannot silently change a saved destination bound to credentials. Local destinations are supported shell names, not arbitrary shell command strings.

Agent startup retains the configured key selections and application rules. It does not enable keys or permissions. If no usable agent/tray is configured, BoostSSH opens the existing agent settings. The request to keep the agent in the notification area applies to that run. Agent startup is Windows-only.

All connection launches use the Connect button's workflow: PIN unlock, username prompting, Telnet warning, startup-snippet confirmation, local-forward review, sync-conflict checks, revision checks, credential-broker approval, and host-key checking. Scripts, passwords, private keys, and tokens are not accepted as command-line arguments. Unknown or deleted saved IDs produce an actionable message rather than falling back to a cached hostname.

An existing-instance exit code of zero acknowledges a queued request. Authentication, user cancellation, or a later connection failure is reported by the desktop. Requests are bounded, serialized, and acknowledged by the desktop; pending requests survive desktop replacement. The supervisor remembers completed request IDs to avoid replay during recovery.

## Enable connection search

On Windows, open Settings → General and choose **Install into PowerToys…**. The Microsoft Store build already includes the companion; the action selects **Show saved connections in PowerToys search** for you. In a portable build it opens Windows App Installer for a companion package beside BoostSSH, or asks you to select the companion .msix file. Finish installation, save Settings, then run **Reload** in PowerToys Command Palette.

A package named `BoostSSH.CommandPalette.msix` beside the executable is preferred. A single architecture-matching `BoostSSH-CommandPalette-<version>-win-<architecture>[-TEST].msix` is also detected. If multiple versions are present, choose the intended package in the file picker. Windows handles signature verification, publisher trust and installation prompts. Unsigned preview packages still need normal development signing/trust setup. Opening App Installer does not mean installation has completed. Cancelling the file picker or failing to open the installer leaves the search preference unchanged.

The per-user catalogue is in `%LOCALAPPDATA%/BoostSSH/Search/<profile-id>.json`. It contains names, hostnames, ports, usernames, protocols, groups, stable IDs, and a launch target. It contains no credentials, snippets, command bodies, or agent grants. Publishing is local, opt-in, and updated after committed edits, imports, and sync changes. Developer/test profiles selected by `BOOSTSSH_DATA_DIR` are not advertised globally.

PowerToys search lists up to 10,000 connections within a 2 MiB catalogue. Entries with unsupported ports, control characters, or fields longer than 1,024 characters are skipped. Local shells need no network port. These limits apply only to search and leave saved profiles unchanged.

The companion exposes individual connections directly in Command Palette's main search results. It refreshes catalogue changes approximately every two seconds. A connection command passes only its saved ID plus the expected local-profile and vault identities back to BoostSSH. Those checks prevent stale results from opening another address book.

PIN locking withdraws connection entries and leaves an **Unlock BoostSSH** command. Profiles without a PIN keep closed-app search available. Disabling publishing removes the catalogue. PowerToys can retain previously displayed labels in history/pins; unexpected process termination can leave the last published metadata until BoostSSH next updates it. Treat names and destinations as visible to other software running as the same Windows user once publishing is enabled.

## Portable and MSIX installations

For portable BoostSSH, build the standalone companion:

```powershell
python -B scripts/command_palette.py --version 1.0.0 --rid win-x64
```

The unsigned test MSIX is in `artifacts/command-palette/win-x64/`. Sign it using your development certificate and install it on a disposable test system. A production release needs its own reserved package identity and signing/distribution setup; the checked-in identity is explicitly for local validation. This package discovers portable catalogues and invokes the registered BoostSSH executable using an argument list. Reopen BoostSSH after moving its executable so its registration is refreshed.

The existing desktop Store build (`scripts/store.py build`) includes the companion in a `CommandPalette` subdirectory. It has a separate COM class registration and reads only its own package family's catalogue. It activates the desktop by AppUserModelID, so package updates do not leave an executable path pointing at an old WindowsApps version. Portable and Store profiles remain independent, including when both companions are installed.

The core desktop remains independent of the optional Windows SDK project. The companion targets .NET 10 and Windows SDK 26100, with minimum platform 19041; Command Palette itself requires a supported PowerToys/Windows installation. The SDK dependency is pinned to 0.12.260812002. Exact minimum PowerToys compatibility must be established on the installed test versions before production distribution.

## Validation

The normal Windows solution and test script include the companion's Windows-only tests. Linux runs the common suites; the joint coverage gate merges Windows-only companion coverage with the common production modules.

For isolated native UI activation checks, publish the x64 desktop and run:

```powershell
dotnet run --project tests/BoostSSH.UiTests -c Release -- artifacts/win-x64/BoostSSH.exe --launch
```

This seeds a synthetic local connection in a temporary profile and checks cold launch by ID, running-instance ad hoc launch, tab placement, a deleted ID, and shutdown. The normal headless UI suite checks the username, snippet, forward-review, and Settings paths. Follow the existing Store testing guide for installed-package checks; do not use a personal profile for that harness.
