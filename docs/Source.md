# BoostSSH Desktop source and redistribution

BoostSSH Desktop is licensed under the [GNU GPL version 3 or later](../LICENSE) (`GPL-3.0-or-later`). The [shared contract fixtures](../contracts/LICENSE) use Apache-2.0. Other components retain their own licenses.

## Get the source for your version

Open [BoostSSH Desktop releases](https://github.com/X4BNet/boostssh-desktop/releases), select the matching release or `git-<commit>` preview and download **Source code (zip)** under **Assets**. For a Microsoft Store installation, the package’s `Notices/Source.txt` identifies the exact revision. Keep the release tag and commit ID with your copy.

You can also download a [GitHub source archive](https://docs.github.com/en/repositories/working-with-files/using-files/downloading-source-code-archives) directly. Replace `TAG` with the full tag, including any leading `v`, or `COMMIT` with the 40-character commit ID.

```text
https://github.com/X4BNet/boostssh-desktop/archive/refs/tags/TAG.zip
https://github.com/X4BNet/boostssh-desktop/archive/COMMIT.zip
```

## Build from the extracted source

Read the [Windows prerequisites](../README.md#build-on-windows). In PowerShell 7 at the repository root, build the native dependencies first, then choose the desired output.

```powershell
./native/Build-Libssh.ps1 -RuntimeIdentifier win-x64
./scripts/Publish.ps1 -RuntimeIdentifier win-x64
```

For the dedicated [Store build](Store.md), run `python -B scripts/store.py build 1.0.0 --source-commit COMMIT` after the native build. Substitute your release version and its full 40-character revision. Git checkouts detect the commit automatically. For Linux, follow the [Linux build and test instructions](linux.md#build-and-test). Signing credentials and Google OAuth configuration are separate from the source. Ordinary builds can run without Google sign-in.

The source ZIP contains BoostSSH’s code, tests and build recipes. The build also uses external dependencies. See the [third-party source and license inventory](../THIRD_PARTY_NOTICES.md) in the matching revision. The [native build](../native/README.md) uses [libssh 0.12.2](https://www.libssh.org/files/0.12/libssh-0.12.2.tar.xz), the [client patch](../native/patches/libssh-client-agent.patch), pinned vcpkg ports for libssh, OpenSSL and zlib, and the unmodified [Mosh client](https://github.com/Arunjay4213/mosh-rs/tree/v0.2.0).

## Redistribute a build

- Retain the license texts, copyrights and third-party notices. Keep `BoostSSH-notices.zip` with portable Windows downloads and the included notices with MSIX and Linux packages.
- Identify and date your changes. Provide recipients with the exact corresponding source, including required dependency sources, patches and build scripts. For downloads, put clear source links next to each binary and keep the files available at no extra charge. Verify access without a maintainer account.
- Review [GPLv3 sections 4–6](../LICENSE), [LGPLv2.1 sections 4–6](https://opensource.org/license/lgpl-2-1) for libssh and the [release checklist](../CONTRIBUTING.md#release-checklist).
