# Third-party notices and sources

This inventory describes the desktop source tree and build inputs. Dependencies and their assets retain their own licenses and notices. The resolved versions and native files can differ by target. For a binary release, collect the actual license texts, notices and corresponding sources for the artifacts being distributed.

## Assets in this repository

| Asset | Origin | Notice |
| --- | --- | --- |
| [Noto Color Emoji](src/BoostSSH/Fonts/README.md) | Unmodified Google font 2.057, copyright 2022 Google Inc. | [SIL Open Font License 1.1](src/BoostSSH/Fonts/OFL.txt) |
| [Terminal fonts](src/BoostSSH/Fonts/Terminal/) | Unmodified Nerd Font assets also bundled with BoostSSH Android. Cascadia, Inconsolata, Fira Code, Droid Sans Mono, OpenDyslexic, JetBrains Mono, Roboto Mono and Source Code Pro retain their embedded names and notices. | [Font licenses and copyright notices](assets/licenses/Terminal-fonts.txt) |
| [Offline emoji search](assets/emoji-search/) | Generated from [Unicode CLDR 48.0.0](https://github.com/unicode-org/cldr-json/tree/48.0.0) and the [Unicode Emoji 17.0 list](https://unicode.org/Public/17.0.0/emoji/emoji-test.txt). Copyright © 2004–2025 Unicode, Inc. | [Unicode License v3](assets/license_unicode_cldr.txt) |

The emoji licenses are available in the connection icon picker under **Emoji licenses**. Terminal font notices are also available under **Settings → Terminal → Font licenses**.

The [generator](scripts/generate-emoji-search.py) uses the CLDR packages `cldr-annotations-full`, `cldr-annotations-derived-full` and `cldr-core`. To regenerate the catalog, run `python scripts/generate-emoji-search.py --cache <external-cache-directory>` with Python 3. Review the resulting changes and run the [catalog](tests/BoostSSH.Tests/EmojiCatalogTests.cs) and [renderer](tests/BoostSSH.Tests/EmojiRenderingTests.cs) tests.

The [launcher and connection vectors](assets/drawable/) come from the BoostSSH Android artwork. [Generate-Icon.ps1](scripts/Generate-Icon.ps1) builds the desktop ICO from the launcher vector. Third-party product names and symbols identify supported products and platforms. Their use does not imply endorsement.

## Windows native components

The [Windows native build](native/Build-Libssh.ps1) pins the vcpkg archive, dependency ports and Mosh package hashes. The [build configuration](native/libssh-build.cmake) links libssh dynamically and OpenSSL and zlib statically into `ssh.dll`. The native build writes license texts to `native/out/<rid>/NOTICES.txt`. The [transport project](src/BoostSSH.Transport/BoostSSH.Transport.csproj) embeds this file as `BoostSSH.Transport.NOTICES.txt`.

| Component | Upstream source | License and build inputs |
| --- | --- | --- |
| libssh 0.12.2 | [Source archive](https://www.libssh.org/files/0.12/libssh-0.12.2.tar.xz) | LGPL-2.1-only per the [pinned port and patches](https://github.com/microsoft/vcpkg/tree/69ec07cccbefc8b3b475a35d0c356557d9a55f58/ports/libssh). The Windows build applies the [BoostSSH client agent patch](native/patches/libssh-client-agent.patch). |
| OpenSSL 3.5.10 | [Source](https://github.com/openssl/openssl/tree/openssl-3.5.10) | Apache-2.0, [port and patches](https://github.com/microsoft/vcpkg/tree/69ec07cccbefc8b3b475a35d0c356557d9a55f58/ports/openssl) |
| zlib 1.4 | [Source](https://github.com/madler/zlib/tree/v1.4) | Zlib, [port and patches](https://github.com/microsoft/vcpkg/tree/69ec07cccbefc8b3b475a35d0c356557d9a55f58/ports/zlib) |
| mosh-rs 0.2.0 | [Source](https://github.com/Arunjay4213/mosh-rs/tree/v0.2.0) and [release archives](https://github.com/Arunjay4213/mosh-rs/releases/tag/v0.2.0) | GNU GPL v3 license text from the release archive. The worker launches the unmodified `mosh-client.exe` as a separate process. |

The Windows toolchain also uses Microsoft Visual C++ runtime components. See [native builds and integration tests](native/README.md) for build prerequisites and architecture information.

## Linux native components

The Linux archive includes BoostSSH’s [POSIX PTY helper](native/pty/boostssh-pty.c) and a copy of SQLite from the same SQLitePCLRaw runtime pack used by the app. The worker uses it to record SSH transcripts. Both .NET runtime notice sets are included under `dotnet/`.

Linux uses system-provided [libssh](https://www.libssh.org/), [libsecret](https://gitlab.gnome.org/GNOME/libsecret), GLib, [Mosh](https://mosh.org/), glibc and X11 libraries. Install these through your distribution. The [Linux guide](docs/linux.md) lists runtime and test dependencies.

On WSL1 with AVX2, the desktop uses the system [libsodium](https://doc.libsodium.org/password_hashing/default_phf) library for Android-compatible passphrase derivation. The Linux archive does not include this library.

## .NET and NuGet

Both publish scripts select [.NET](https://github.com/dotnet/runtime) 10.0.16. Self-contained builds include runtime code. Preserve the runtime pack’s `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` for the published target, including the matching NativeAOT components. The Windows publish script reads the worker’s resolved NuGet package folders and copies these texts to `artifacts/notices/<rid>/`. The Windows CI archive includes that directory alongside the standalone executable and `native/out/<rid>/NOTICES.txt`.

These entries identify the main runtime dependencies from the [desktop](src/BoostSSH/BoostSSH.csproj), [terminal](src/BoostSSH.Terminal/BoostSSH.Terminal.csproj), [sync](src/BoostSSH.Sync/BoostSSH.Sync.csproj), [Kubernetes](src/BoostSSH.Kubernetes/BoostSSH.Kubernetes.csproj) and [transcript](src/BoostSSH.Transcripts/BoostSSH.Transcripts.csproj) projects.

| Package or family | Version in the Windows dependency graph | Project license or included notice |
| --- | --- | --- |
| [CommandDotNet](https://github.com/bilal-fazlani/commanddotnet) | 8.1.1 | [MIT](assets/licenses/CommandDotNet-MIT.txt) |
| [PowerToys Command Palette extension SDK](https://github.com/microsoft/PowerToys) | 0.12.260812002 | [MIT](assets/licenses/CommandPalette-MIT.txt) |
| [CsWinRT](https://github.com/microsoft/CsWinRT) | 2.3.1 | MIT |
| [Shmuelie.WinRTServer](https://github.com/shmuelie/WinRTServer) | 2.1.1 | MIT |
| [Avalonia](https://github.com/AvaloniaUI/Avalonia), including Desktop and Fluent themes | 12.2.2 | MIT |
| [XTerm.NET](https://github.com/tomlm/XTerm.NET) | 3.0.7 | MIT. Copyright © 2025 Tom Laird-McConnell. The terminal assembly embeds the package’s LICENSE and THIRD-PARTY-NOTICES.txt for xterm.js, wcwidth and libX11 Xcms. |
| [Google APIs .NET Client](https://github.com/googleapis/google-api-dotnet-client) | 1.80.0 | Apache-2.0 |
| [Duende IdentityModel.OidcClient and IdentityModel](https://github.com/DuendeSoftware/foss) | 7.1.1 and 8.1.0 | [Apache-2.0](https://www.apache.org/licenses/LICENSE-2.0). © Duende Software. |
| [Bouncy Castle C#](https://github.com/bcgit/bc-csharp) | 2.7.0 | MIT |
| [SSH.NET](https://github.com/sshnet/SSH.NET/tree/eaa52dba9555ca1ce57972557277c46733987dc5) | 2026.0.1 | [MIT](#sshnet-license). The agent uses SSH.NET to read and sign with SSH keys. The SSH transport uses libssh. |
| [ModelContextProtocol.Core](https://github.com/modelcontextprotocol/csharp-sdk/tree/4e4544d127659e0966aeaa404c12932cc0e1572f) | 2.5.0 | [Apache-2.0](https://www.apache.org/licenses/LICENSE-2.0). © Model Context Protocol a Series of LF Projects, LLC. |
| [Microsoft.Extensions.AI.Abstractions](https://github.com/dotnet/extensions/tree/ec513f282588f3913b27da41b51bca01c333b3a7) | 11.1.0 | MIT. © Microsoft Corporation. All rights reserved. |
| [Microsoft.Extensions.Logging.Abstractions, Microsoft.Extensions.DependencyInjection.Abstractions and System.Diagnostics.DiagnosticSource](https://github.com/dotnet/runtime) | 11.0.1 | MIT, same license text as the .NET runtime |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) and [System.Security.Cryptography.ProtectedData](https://github.com/dotnet/runtime) | 10.0.16 | MIT |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet) | 18.1.2 | MIT |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw), including the bundled SQLite native asset | 2.1.14 | Apache-2.0 for SQLitePCLRaw. See also [SQLite copyright](https://www.sqlite.org/copyright.html). |
| [SkiaSharp and HarfBuzzSharp](https://github.com/mono/SkiaSharp) | 3.119.4 and 8.3.1.3 | MIT for the bindings. Retain the notices of the [Skia](https://skia.googlesource.com/skia/+/main/LICENSE) and [HarfBuzz](https://github.com/harfbuzz/harfbuzz/blob/main/COPYING) native libraries and their dependencies. |
| [ANGLE Windows native assets](https://github.com/AvaloniaUI/angle) | 2.1.27548.20260419 | Package LICENSE, copyright 2018 The ANGLE Project Authors |
| [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | 13.0.4 | MIT |
| [MicroCom.Runtime](https://github.com/kekekeks/MicroCom) | 0.11.7 | MIT |
| [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) | 0.94.1 | MIT |
| [System.CodeDom and System.Management](https://github.com/dotnet/runtime) | 7.0.0 and 7.0.2 | MIT |

Inspect `obj/project.assets.json` after restoring the target. Use `dotnet list src/BoostSSH/BoostSSH.csproj package --include-transitive` to review the managed dependency graph. Inspect native assets and the worker separately. Build and test tools such as vcpkg, xUnit, Coverlet, FlaUI and Paramiko are development inputs.

## SSH.NET license

[Upstream license](https://github.com/sshnet/SSH.NET/blob/eaa52dba9555ca1ce57972557277c46733987dc5/LICENSE)

```text
The MIT License (MIT)

Copyright (c) Renci, Oleg Kapeljushnik, Gert Driesen and contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Optional external tools

The [companion SSH agent](docs/Agent.md) can be used with separately installed OpenSSH clients. The [BoostSSH WSL helper](assets/agent/boostssh-agent.py) uses the distribution's Python 3 and WSL interop tools. BoostSSH does not bundle OpenSSH, Python or WSL.

The optional [AI assistant integration](docs/AI.md) can register the app with a separately installed Codex CLI. BoostSSH does not bundle Codex or a model.

BoostSSH looks for user-installed [kubectl](https://github.com/kubernetes/kubernetes) and [Helm](https://github.com/helm/helm) on PATH. Neither CLI is included. The shared [BoostSSH Kubernetes engine](https://github.com/X4BNet/android-boostssh-kubernetes/tree/68eff8a3df7a2cea54870711f8eee4133fde110a) is built from its pinned Go source. The [engine license](https://github.com/X4BNet/android-boostssh-kubernetes/blob/196e3f3/LICENSE) covers BoostSSH code under GPL-3.0-or-later. See the per-version `boostssh-kube-notices-*.txt` files for dependency notices, including client-go and Helm. [Build instructions](docs/Kubernetes.md#build-and-test).

## Before distributing binaries

Keep this inventory current with the actual release. Include the applicable copyright notices and license texts, the generated native notices, corresponding source packages, patches, build instructions and tool versions. Confirm that recipients can access those materials alongside each binary. Review the exact platform packages, any statically linked components and any modified dependencies before release.
