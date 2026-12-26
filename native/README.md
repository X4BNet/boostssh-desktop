# Windows SSH dependency

Install the .NET 10 SDK, PowerShell 7 and Visual Studio C++ desktop tools with a Windows SDK. ARM64 cross-compilation also needs the ARM64 MSVC toolset. Use a short checkout path to leave room for native tool paths. Run from the repository root.

```powershell
./native/Build-Libssh.ps1 -RuntimeIdentifier win-x64
dotnet build src/BoostSSH.Transport -c Release
```

The script bootstraps a private vcpkg checkout in `native/.cache` from a checksum-pinned Microsoft source archive. It builds [libssh 0.12.2](https://www.libssh.org/), OpenSSL 3.5.10 and zlib 1.4 from the [pinned ports](https://github.com/microsoft/vcpkg/tree/69ec07cccbefc8b3b475a35d0c356557d9a55f58/ports). OpenSSL, zlib and the C runtime link statically into `ssh.dll`. The client uses only the public libssh C ABI. The transport project copies the native library and embeds its third-party notices from `native/out/<rid>`. Run the native build **before** dotnet build, test or publish. Native libraries and caches stay out of Git.

The [client-only agent patch](patches/libssh-client-agent.patch) enables the existing client callback dispatcher for incoming agent channels with `WITH_SERVER=OFF`. A denied or unsolicited open gets an explicit channel failure. Unrelated channel types retain their normal queue. The patch reuses the upstream refusal handler from `src/server.c` under libssh's existing license. Build-Libssh injects it into a local copy of the pinned vcpkg port and uses a fresh installation root when the patch changes. Keep the matching patch and libssh source available with distributions.

For private key login, libssh receives an already connected socket after host verification. On Windows, both ends are bound exclusively to loopback and verified against each other before closing the listener. Linux uses an unnamed Unix socket pair. The bridge allows one key listing and one signature for the selected SSH username and key. The broker handles the private key.

Forwarding uses a separate broker authorization on the destination terminal. Only the patched Windows build accepts forwarded agent channels. The transport limits each terminal to eight concurrent channels and caps frames at 256 KiB. Terminal EOF, explicit revocation or session closure cancels outstanding requests. Jump and Mosh bootstrap sessions never enable forwarding.

For ARM64 cross-compilation, install Visual Studio component `Microsoft.VisualStudio.Component.VC.Tools.ARM64` and a Windows SDK with ARM64 import libraries on the x64 build host. Run both commands from the repository root.

```powershell
./native/Build-Libssh.ps1 -RuntimeIdentifier win-arm64
./scripts/Publish.ps1 -RuntimeIdentifier win-arm64
```

The publish script checks PE architecture without executing the target. Keep the ARM64 artifact separate and marked **untested**.

The native build includes the unmodified `mosh-client.exe` from [mosh-rs v0.2.0](https://github.com/Arunjay4213/mosh-rs/releases/tag/v0.2.0). The build verifies the release archive checksum, then the app verifies the executable hash before each launch. If updating the dependency, update both architecture pins in `Build-Libssh.ps1` and `MoshLaunch.cs`. Retain the embedded GPLv3 notice and provide access to the [corresponding source](https://github.com/Arunjay4213/mosh-rs/tree/v0.2.0) alongside the download. No runtime download or search of PATH is needed.

Jump routes use up to eight independently authenticated SSH connections. Internal loopback bridges accept the associated libssh socket only and close their listener after accepting it. The upstream SSH server resolves the next host's name. Mosh uses the same authenticated route for its bootstrap command and requires direct UDP connectivity to the destination. Use an IP address as the final Mosh host when connecting through a jump. Only the default Android bootstrap command is supported. Keep launch details out of diagnostic output. See [Mosh launch handling](../src/BoostSSH.Transport/MoshLaunch.cs) and the [third-party notices](../THIRD_PARTY_NOTICES.md).

## X64 integration tests

On Windows 10 and Windows 11 x64, put Python 3.11+ on PATH with Paramiko 5.0.0 in a disposable test environment. Run the transport tests from the root.

```powershell
python -m pip install paramiko==5.0.0
dotnet test tests/BoostSSH.Transport.Tests -c Release --collect:"XPlat Code Coverage"
```

The test project starts a fresh Python process with a generated test host key for each connection. Its server listens only on IPv4 loopback, implements an echo PTY and an in-memory filesystem, and never runs incoming commands or opens outbound TCP connections. An active internet connection is unnecessary once dependencies are restored. Paramiko is a test dependency only.

The jump test runs a second SSH server inside a forwarded channel. The Mosh test checks the literal bootstrap request, a synthetic response, helper validation and the isolated child environment. It does not exercise UDP roaming.

The private login tests cover host trust, key rejection, cancellation and a second authentication factor. The forwarding tests authenticate another isolated SSH transport using a disposable agent key. They also check refused opens, malformed frames, channel limits and revocation while SFTP remains connected.

The transport uses the selected identity or an interactive prompt. The application must check the full public key against its own store and save a trusted key before returning the Save decision. SFTP and local forwarding each use their own channel on the authenticated SSH session. Closing one leaves the shell running. SFTP writes to an exclusive staging file and publishes the closed file by a non-overwriting SFTP v3 rename. A lost connection can leave a hidden staging file.
