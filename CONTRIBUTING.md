# Contributing to BoostSSH Desktop

Start with a small example that shows the problem. For a UI issue include the platform, version or commit, display scale, theme, keyboard or pointer actions, and a screenshot with fictional hosts. For a connection issue include the transport and the step that failed. Use [private reporting](SECURITY.md) for security-sensitive behavior.

## Make a change

1. Branch from `main`. Keep each change focused and include regression coverage.
2. Build [on Windows](README.md#build-on-windows) or follow the [Linux guide](docs/linux.md). Keep generated files, personal address books, recordings and signing material out of the checkout.
3. Run the relevant checks below. For UI changes consult the [design guide](design/README.md), retain automation IDs and test both themes at narrow widths and common display scales.
4. Open a pull request with the reason, behavior before and after, affected targets, test commands, results and anything unverified. Update documentation when changing user-visible behavior. Include the upstream source and license for new dependencies or artwork.

The Avalonia client, launcher and supervisor live in [src/BoostSSH](src/BoostSSH/). Both platforms publish the worker using [native/worker](native/worker/). Keep the terminal parser, transport and sync codecs independent of desktop controls. Session windows can move or disappear while a connection remains active. Changes to window lifetime should exercise [reattachment](tests/BoostSSH.Tests/SupervisorTests.cs) and avoid replaying startup commands.

## Test on Windows x64

Use PowerShell 7 at the repository root. Install Python 3.11+ and use a dedicated Python environment with `python` on PATH. Publish x64 first so the native worker matches the source.

```powershell
python -m pip install paramiko==5.0.0
pwsh -NoProfile -STA -File scripts/Generate-Icon.ps1 -Check
python -B -m unittest discover -s scripts
python -B contracts/check.py --pinned
./scripts/Verify-Android.ps1
./scripts/Test.ps1 -NativeWorker -CollectOnly
```

The native test signs into a disposable loopback SSH server and checks terminal output and SFTP. [Test.ps1](scripts/Test.ps1) builds Release assemblies, verifies matching production binary hashes, and merges Coverlet branch results from the test suites. Run the [Linux checks](docs/linux.md#build-and-test) on the same commit. Each platform uses `-CollectOnly` to verify the binaries, modules and test outputs before combining them. Omitting `-NativeWorker` skips the packaged worker check.

### Cross-platform coverage

Download and extract the two test evidence artifacts from the **same** desktop workflow run. From the repository root, supply their extracted directories in this order.

```sh
python -B scripts/coverage.py --combine Windows-test-evidence Linux-test-evidence
```

The [coverage gate](scripts/coverage.py) requires every test suite, rejects inconsistent branch inventories, and counts each production branch once across the two platforms. Its threshold is **90% before rounding**. See `artifacts/coverage/totals.json` and `uncovered.txt`. A single-platform percentage includes branches belonging to the other OS and is useful for diagnosis.

### Shared formats

Read [the contract update instructions](docs/contracts.md) before changing vaults, backups, portable transcripts, connection icons or the Kubernetes release matrix. Preserve existing fixtures and test older data against new readers. Default checks use synthetic inputs from this checkout. Contributors with a matching Android checkout can also run [fresh two-way checks](src/BoostSSH.Sync/README.md#verification). Avoid personal keys or account dumps even in private test runs.

### Packaged interface and recovery

Use an unlocked, dedicated Windows 10 or 11 x64 desktop. The [FlaUI harness](tests/BoostSSH.UiTests/Program.cs) starts isolated profiles, opens real windows and deliberately ends test processes. The last command can open 100 windows.

```powershell
dotnet run --project tests/BoostSSH.UiTests -c Release -- artifacts/win-x64/BoostSSH.exe
dotnet run --no-build --project tests/BoostSSH.UiTests -c Release -- artifacts/win-x64/BoostSSH.exe --launch
dotnet run --no-build --project tests/BoostSSH.UiTests -c Release -- artifacts/win-x64/BoostSSH.exe --capacity --ssh --five-minutes
dotnet run --no-build --project tests/BoostSSH.UiTests -c Release -- artifacts/win-x64/BoostSSH.exe --capacity --ssh --five-minutes --separate
```

Use `--capacity --ssh --profile` for a 60-second run with ten-second CPU samples. Add `--five-minutes` for longer measurements. Record the architecture, OS build, processor count, number of windows, automation clients and artifact hash when comparing results. Idle sessions and active traffic measure different workloads.

## Optional developer configuration

Use a new profile for manual checks. Setting an absolute `BOOSTSSH_DATA_DIR` path selects an independent local profile.

```powershell
$env:BOOSTSSH_DATA_DIR = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
./artifacts/win-x64/BoostSSH.exe
```

For local Google Drive testing, point `BOOSTSSH_GOOGLE_CLIENT` at a desktop OAuth configuration outside the checkout. This overrides the embedded client. Unset it before testing official downloads. Both devices need the same Google project and account. Windows maintainers can still pass `-GoogleDesktopClient` to [Publish.ps1](scripts/Publish.ps1) for an authorized local build.

## Automatic releases

The [desktop workflow](.github/workflows/windows.yml) packages the tested artifacts once the baseline checks, Windows and Linux builds, x64 tests and 90% coverage gate pass. Pull requests and manual workflow runs exercise packaging without publishing.

For official `X4BNet/boostssh-desktop` previews and supported version tags, Windows and Linux CI use the [`store-build` environment](docs/Store.md) secret `BOOSTSSH_GOOGLE_CLIENT_JSON`. The desktop client ID and client secret are recoverable from each launcher. Never supply user tokens, service accounts or recovery keys. Forks, pull requests and ordinary local builds omit the official client.

- A push to `main` creates a `git-<full commit SHA>` prerelease unless the commit already has a version tag. Previews leave the latest stable release in place.
- Each successful push to `main` also submits the dedicated Windows x64 MSIX to the [internal Store flight](docs/Store.md#automatic-internal-updates-from-main). Only members of the configured tester group receive the update after certification.
- Push a version tag such as `v1.2.3` or `1.2.3` to release that commit. A suffix such as `-rc.1` creates a prerelease. Complete the checklist below before tagging.
- Publishing a versioned release in GitHub also triggers the workflow. It fills in missing downloads and preserves the title, notes, existing files and publication state of a manually prepared release.

CI creates new releases as drafts and verifies all five uploads against GitHub's SHA-256 digests before publishing. If an upload fails, rerun the failed job. CI can replace partial files in its own draft. If an existing checksum file conflicts with the downloads, investigate the discrepancy before retrying.

To check all downloads locally, put both Windows executables, the Linux archive, `BoostSSH-notices.zip` and `SHA256SUMS` in one directory and run `sha256sum --check SHA256SUMS` there.

## Release checklist

- Verify [Windows](.github/workflows/windows.yml) and [Linux](.github/workflows/linux.yml) CI at the exact commit. Build from a clean checkout using only documented inputs. Confirm contract pins and the current [feature map](design/Parity.md).
- Test the Windows x64 package on the supported Windows versions. Cross-build ARM64 separately, label it untested and do not execute it. Describe Linux's actual build and runtime limitations.
- For builds with Drive enabled, use disposable test accounts for the [two-device acceptance check](design/Parity.md#live-drive-acceptance). Disclose any checks that did not run.
- Review history, binary contents, build logs and sample data for personal information and private material. Confirm the release has a working private reporting channel.
- Verify the [third-party notices and source materials](THIRD_PARTY_NOTICES.md) against the exact artifacts. Include signing status, exact version, SHA-256 checksums and known limitations. Mark unsigned preview packages clearly.
