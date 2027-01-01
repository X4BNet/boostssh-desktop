# BoostSSH for Linux x64

The Linux build uses the same Avalonia launcher, saved connections, tabs, worker protocol and sync codecs as Windows. It runs on an x86-64 Linux desktop with X11 or XWayland. CI targets Ubuntu 24.04. Use a regular graphical login with an unlocked Secret Service keyring.

## Install and connect

On Ubuntu 24.04, install the native runtime dependencies. Use your desktop’s existing Secret Service provider if it already has one.

```bash
sudo apt-get install libssh-4 libsecret-1-0 gnome-keyring mosh \
  fonts-dejavu-core libfontconfig1 libice6 libsm6 libx11-6 libx11-xcb1 \
  libxext6 libxi6 libxrandr2 libxrender1 libxcursor1
```

On WSL1 with AVX2, install `libsodium23` for backups, transcript recovery and passphrase-protected Kubernetes profiles. This avoids intermittent failures during garbage collection. Native Linux and WSL2 use the existing managed implementation.

Download `BoostSSH-linux-x64.tar.gz` and `SHA256SUMS` from the same [release](https://github.com/X4BNet/boostssh-desktop/releases). In the download directory, verify the archive and check for `BoostSSH-linux-x64.tar.gz: OK` before extracting it.

```bash
sha256sum --check --ignore-missing SHA256SUMS
```

Extract the archive into a new directory. Keep the launcher, worker and libraries together. The .NET runtime is included.

```bash
mkdir boostssh
tar -xzf BoostSSH-linux-x64.tar.gz -C boostssh
./boostssh/BoostSSH
```

1. Enter `sam@build.example:2222` with your own account and server. Press Enter and check the server fingerprint with its administrator before trusting it.
2. Right-click the terminal for **Files**, **Ports** and **Move to window**. Turn on tabs in **Settings** or keep each connection in a separate window.
3. For a local terminal, choose **Local** and enter `bash` or `sh`. Blank selects Bash. A synced local profile that names a Windows shell needs editing before use on Linux. Arbitrary commands and paths are rejected as shell names.

Mosh uses the system `/usr/bin/mosh-client` and requires a compatible server. The host’s libssh version determines available SSH algorithms. If a required algorithm is unavailable, the connection fails. Install kubectl on PATH before using [Kubernetes workspaces](Kubernetes.md).

For [SSH agent forwarding](Agent.md#forward-keys-to-one-remote-terminal), edit a saved SSH connection and choose **Forward SSH keys…**. Use **BoostSSH identities** to host a separate agent for each terminal, or **System SSH agent** to use the agent at `SSH_AUTH_SOCK`. Both use the selected keys only. Forwarding starts off. If your system agent changes sockets, exit BoostSSH and start it again from the updated environment.

Use `./BoostSSH --viewer` to open a local UTF-8 ANSI capture of up to 2 MiB in a read-only terminal. This mode requires no profile or keyring.

## Saved data and sync

By default the profile is under `$XDG_DATA_HOME/BoostSSH`, normally `~/.local/share/BoostSSH`. Set `BOOSTSSH_DATA_DIR` to an absolute, private directory for an isolated profile. A fresh profile gets an opaque `keyring.id` and a random data protection key stored in the desktop’s Secret Service. The key is required to reopen protected data. If the keyring is locked, unlock it and choose **Try again**. If the service is missing, install or enable it and sign in to your desktop again. Removing the keyring entry or ID can make saved data inaccessible.

Current official Linux releases and previews include [Google Drive sync](Windows.md#sharing-configuration-with-android). Choose **Sync** to sign in through your browser. For a one-time transfer, use an [encrypted backup](Windows.md#transfer-an-encrypted-file).

If **Sync paused** says sign-in is unavailable in an older build, finish active sessions and choose **Exit** in the old launcher. [Extract the new package](#install-and-connect) into a fresh directory. Keep your existing profile and keyring entry, start the new launcher and choose **Sync**.

## Platform adapters

| Boundary | Linux implementation |
| --- | --- |
| Worker identity and activation | [ProcessPlatform](../src/BoostSSH/ProcessPlatform.cs) checks Unix socket credentials, parent PID and the executable path. The shared [supervisor](../src/BoostSSH/Supervisor.cs) can reattach after a desktop process crash. |
| Credentials | The [broker](Agent.md#how-the-desktop-handles-a-login) owns the protected profile. The desktop gets a redacted view and uses one-time tickets over a separate control channel. |
| SSH and SFTP | [SocketReadiness](../src/BoostSSH.Transport/SocketReadiness.cs) watches the file descriptor owned by libssh. Authentication, host trust and file operations use the shared transport. |
| Local shell and Mosh | [LocalPty](../src/BoostSSH/LocalPty.cs) selects the [Linux implementation](../src/BoostSSH/LocalPty.Linux.cs). A [native helper](../native/pty/boostssh-pty.c) creates a controlling terminal using `posix_spawn`. |
| Profiles, Kubernetes and transcripts | [ProfileProtection](../src/BoostSSH.Protection/ProfileProtection.cs) selects [Secret Service](../src/BoostSSH.Protection/SecretService.cs) on Linux and current-user DPAPI on Windows. The [interchange formats](contracts.md) stay independent of both. |

Linux currently relies on the desktop environment for the touch keyboard and window-manager behavior. Use the terminal’s **Move to window** command where native title-bar drag merging is unavailable. Logging out or terminating the supervisor ends its sessions.

## Build and test

For local Drive testing, set `BOOSTSSH_GOOGLE_CLIENT` to the absolute path of the matching Google **Desktop** client file outside the checkout before launching the supervisor. Unset it to use the client in an official download.

Use the .NET 10 SDK, Bash, Python 3.11 or newer and an x64 Linux host with glibc 2.34 or newer. PowerShell 7 runs the shared test script. Install the runtime dependencies above and `openssh-client` for the disposable agent test, then use a dedicated Python environment.

```bash
sudo apt-get install build-essential clang zlib1g-dev libsecret-tools dbus \
  xvfb xauth xdotool openbox x11-utils procps python3-venv
venv="$(mktemp -d)"
python3 -m venv "$venv"
source "$venv/bin/activate"
python -m pip install paramiko==5.0.0
python -B contracts/check.py --pinned
bash scripts/Publish-Linux.sh
bash scripts/Test-Keyring.sh pwsh -NoProfile -File scripts/Test.ps1 -NativeWorker -CollectOnly
bash scripts/Test-Keyring.sh xvfb-run -a bash scripts/Smoke-Linux.sh artifacts/BoostSSH-linux-x64.tar.gz
```

The [Linux job](../.github/workflows/linux.yml) uses an isolated home directory, session bus and disposable keyring. The packaged test checks cancellation of the broker’s keyring prompt on a disposable locked profile, opens the launcher and local terminal on a private virtual display, verifies second-instance activation, interrupts the test desktop and checks that the shell retains its PID and state. The [joint coverage check](../CONTRIBUTING.md#cross-platform-coverage) also requires the Windows reports.
