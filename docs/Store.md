# BoostSSH on the Microsoft Store

The free Windows x64 edition uses its own self-contained folder build. The launcher, worker, SQLite, libssh and Mosh are ordinary package files. The portable EXE and Linux packages remain separate downloads. The Windows ARM64 cross-build remains untested and is excluded from this Store package.

## Get a candidate

Use **Actions → Desktop builds and tests → Run workflow** on `main`. Set `store_version` to the intended release version, for example `1.0.0`. This builds a candidate without submitting it or creating a Git tag. The [workflow](../.github/workflows/windows.yml) also builds the MSIX for versioned releases after the baseline tests, x64 test suites and combined 90% branch gate.

- **Microsoft-Store-x64** contains an unsigned MSIX and its SHA-256 file. Only a package built with the Partner Center identity can be submitted. A filename ending in `-TEST.msix` indicates local validation identity. CI omits the Google client from those test packages.
- **Store-listing** contains the [English listing](../store/listing/en-US.json), [review notes](../store/listing/certification.md), logo, four generated screenshots and `supported-languages.txt` read from the unpacked MSIX. Check them against the candidate before upload. No reviewer credentials belong in this repository.

The [package manifest](../store/AppxManifest.xml) requests full trust for the desktop app, broker and worker processes. It keeps the signed-in user's privileges. On a Store update the WSL relay resolves the new installation version. Moving the package to another drive requires exporting the helper again. Store profiles are independent of the portable app. See [migration and recovery](Windows.md).

## Local build

Use the [Windows build prerequisites](../README.md#build-on-windows) and Python 3.11 or later. From a clean checkout run the following commands.

```powershell
./native/Build-Libssh.ps1 -RuntimeIdentifier win-x64
python -B scripts/store.py build 1.0.0
```

See [Source](Source.md) for building from a ZIP. The output is in `artifacts/store/`. The build verifies native file hashes, the worker pin, Google resource presence, architecture-specific notices and the unpacked contents. Regenerate the four PNGs from the shared vector with `pwsh -NoProfile -STA -File scripts/Generate-Icon.ps1 -StoreDirectory store/Assets`. CI checks them against the vector.

## First publication

1. In an enrolled [Partner Center](https://partner.microsoft.com/dashboard/apps-and-games/overview) account, reserve **BoostSSH** as a Windows MSIX product. Use the exact identity and display values from **Product identity**. If the reserved name differs, update the display name in the manifest and listing as well.
2. Set the GitHub environment variables below in **store-build**. Keep deployment restricted to the trusted default branch and release tags. Provide the approved Google desktop client for the same project as the Android app. The desktop client ID and client secret are recoverable from the distributed app. Never supply a service account, personal authorization token, recovery key or the Android app configuration.
3. Run the candidate workflow on `main`. Check the hash, identity, version, [source access](Source.md) and signed-package checks below. Use `--require-production` for a local build that must fail on a missing Partner Center identity. Missing or incomplete credentials fail a real identity build.
4. In Partner Center, set the base price to **Free** without a trial. Use **Private audience** with the approved internal testing group only. Leave **Make this product public on** unchecked. Choose **Don't publish this submission until I select Publish now** under **Submission Options**. Review markets and [encryption export rules](https://learn.microsoft.com/en-us/windows/apps/develop/security/export-restrictions-cryptography). Complete the age questionnaire, add the [Windows privacy URL](https://x4bnet.github.io/boostssh/privacy-windows.html), license, support details, assets and reviewer notes. Supply any temporary review account through the private credentials form only.
5. Upload the CI-built package in Partner Center and submit for certification there. [Microsoft requires the first publication through Partner Center](https://learn.microsoft.com/en-us/windows/apps/publish/msstore-dev-cli/overview). Review the certification report, installed-package checks, tester membership and private audience before separately selecting **Publish now** for internal testing.

## Internal testing

Testers sign in to Microsoft Store with the **personal Microsoft account** registered in the known user group, then open the product’s direct Store link. Keep tester addresses out of source control. Members receive updates through the Store. To grant or revoke access, edit membership in Partner Center. Keep the audience private and leave the public release date unset. [Microsoft's private audience guidance](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/visibility-options) explains why a public release cannot later become private. GitHub source and downloadable previews remain public.

| Environment | Kind | Name | Value |
| --- | --- | --- | --- |
| store-build | Variable | `STORE_IDENTITY_NAME` | Package/Identity/Name |
| store-build | Variable | `STORE_PUBLISHER` | Package/Identity/Publisher including CN= |
| store-build | Variable | `STORE_PUBLISHER_DISPLAY_NAME` | Package/Properties/PublisherDisplayName |
| store-build | Secret | `BOOSTSSH_GOOGLE_CLIENT_JSON` | Installed desktop client JSON for the BoostSSH project, shared by production MSIX builds and official Windows and Linux GitHub downloads, including previews |
| microsoft-store | Variable | `STORE_PRODUCT_ID` | Microsoft Store Product ID |
| microsoft-store | Secrets | `AZURE_AD_TENANT_ID`, `SELLER_ID`, `AZURE_AD_APPLICATION_CLIENT_ID` | Tenant ID, numeric Windows seller ID from **Legal info → Developer**, and the application (client) ID |

## Languages on the product page

Partner Center reads the languages supported by the app from the [MSIX manifest](../store/AppxManifest.xml). English (US) comes first and is the fallback for untranslated labels. The [Store description and screenshots](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/add-and-edit-store-listing-info) are maintained separately.

For each [active translation](../localization/active), check its written form in [the review index](../localization/review.json) against [Microsoft's supported codes](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements#supported-languages). Update the manifest and the mapping test in [test_store.py](../scripts/test_store.py) together. Exclude draft-only languages. Filipino, Norwegian Bokmål and some Traditional Chinese locales have equivalent aliases. West Frisian remains embedded and is mentioned in the English listing because Microsoft has no matching package code.

To refresh the [localized Store pages](../store/listing/translations), upload the MSIX to a private draft and save the package. Complete the English listing first. Choose **Export listings** in Partner Center. Keep both CSV files outside the repository because the export can include account-specific asset references.

```sh
python -B scripts/store_listings.py path/to/export.csv path/to/import.csv
```

The script checks the language columns against the manifest. It writes a new CSV with localized descriptions, summaries and four screenshot captions per language. It retains English, the default column and existing localized images. Missing screenshots, the logo and license terms use the English listing's assets and text. Keep the four screenshots in the order in [en-US.json](../store/listing/en-US.json). Review changes before [importing the CSV](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/import-and-export-store-listings). Check that each language is complete in Partner Center. The translations are machine-assisted and should be reviewed by speakers of each language before a public release.

## GitHub authentication for updates

1. [Associate the tenant](https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/associate-existing-azure-ad-tenant-with-partner-center-account) with the Windows developer account that owns the product. Register a single-tenant application for the Store submission job. Follow [Microsoft's Partner Center setup](https://learn.microsoft.com/en-us/windows/apps/publish/msstore-dev-cli/github-actions?tabs=msix) to assign the application the **Manager** role in Partner Center. This grants access beyond a single submission. Restrict who can approve deployments, change workflows or push version tags. No Azure subscription role is required by the workflow.
2. In Entra, add a [federated identity credential](https://learn.microsoft.com/en-us/entra/workload-id/workload-identity-federation-create-trust) with issuer `https://token.actions.githubusercontent.com` and audience `api://AzureADTokenExchange`. Use the exact subject for this repository's protected `microsoft-store` environment. Verify it against [GitHub's OIDC configuration](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims) before granting access. With the current GitHub defaults, `gh api repos/X4BNet/boostssh-desktop/actions/oidc/customization/sub` returns the immutable repository prefix. Append `:environment:microsoft-store` to that prefix. For this repository the full subject is `repo:X4BNet@72488347/boostssh-desktop@1512372601:environment:microsoft-store`. Choose **Other issuer** if the GitHub form generates a different subject. Avoid wildcards.
3. Keep the reviewed tag environment separate from the internal flight environment below. Only submission jobs request a short-lived GitHub OIDC assertion. Keep tokens out of logs, command arguments and artifacts. Neither route requires a Microsoft client secret.

## Automatic internal updates from main

Every push to `main` in `X4BNet/boostssh-desktop` queues a dedicated x64 MSIX after baseline checks, Windows and Linux tests and 90% combined branch coverage pass. CI verifies the package hash from the same run. The [flight client](../scripts/store_flight.py) submits that package to **BoostSSH Internal Testers**. Microsoft [delivers flight updates](https://learn.microsoft.com/en-us/windows/apps/publish/package-flights) to the selected group after certification. A green delivery job confirms submission. Check **Manage package flights** for certification and delivery status.

1. Publish the first private version as described above. In Partner Center, open **Engage → Customer groups → BoostSSH Internal Testers**. Confirm the membership and copy the `groupId` from the group link. Keep the base product private with no public release date.
2. Restrict the GitHub environment `microsoft-store-internal` to the **branch** `main` only. Set its variable `STORE_PRODUCT_ID` and secrets `AZURE_AD_TENANT_ID`, `AZURE_AD_APPLICATION_CLIENT_ID` and `STORE_GROUP_ID`. Use the same tenant and application as the tag environment.
3. Add a second Entra federated credential with the same issuer and audience and the exact immutable repository prefix followed by `:environment:microsoft-store-internal`. Anyone who can change workflows on main can exercise the application’s Manager role. Restrict write access accordingly. Removing this credential pauses automatic delivery without altering tag review.

The first run creates the named flight if needed. The client checks the product identity, version, exact single group and draft before committing. It never changes the base listing or falls back to a general submission. An existing draft, failed certification or different group configuration requires review. Avoid editing API submissions in the portal. If a previous build is still in certification the next run waits up to five hours. After a timeout, rerun the failed job once the previous submission clears.

The [workflow queue](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency) keeps up to 100 waiting runs. Run 55 uses `1.0.55.0`. The minor field increments every 65,535 runs and the last field is reserved for Microsoft. Retries keep their original version. Before advancing the base version or resetting the workflow counter, ensure the next flight version exceeds the published packages. Pull requests, manual candidates, tags and release events do not publish to this flight.

An empty initial flight draft can be completed by the delivery job. Drafts that already contain packages or belong to a flight with published history still require review in Partner Center; the job does not replace them.

## Test the installed package

Use a fresh disposable, unlocked Windows 10 or 11 x64 test system with the Windows App Certification Kit, PowerShell 7.3+ and .NET 10. From an elevated PowerShell prompt, run against an existing pilot installation or pass `-PackagePath` with a locally signed MSIX already trusted by the test system. Supply the actual package identity name.

```powershell
./scripts/Test-Store.ps1 -PackageName $env:STORE_IDENTITY_NAME -DisposableProfile
```

The [test](../scripts/Test-Store.ps1) activates the AppUserModelID, verifies the installed process, exercises the isolated profile and desktop recovery through FlaUI and checks the WACK report in `artifacts/store-tests`. Add `-WslDistro Ubuntu` for the optional WSL visibility and relay smoke check. The harness requires an empty account. Do not run it on a personal profile.

Also test existing OpenSSH exports and WSL sessions across an update, SSH, SFTP, local forwarding, trusted shells, agent consent, Mosh, Kubernetes approval and cancellation, [Drive recovery on two devices](Windows.md#sharing-configuration-with-android), and uninstall alongside a disposable portable profile. Retain only redacted evidence. A successful pack and unpack cannot verify installed behavior.

## Reviewed version tag updates

After the first version is published, configure the **microsoft-store** environment above with version-tag deployment rules and reviewer approval. Set the **repository** variable `STORE_SUBMIT_UPDATES` to `true` to enable [Microsoft Store Developer CLI](https://learn.microsoft.com/en-us/windows/apps/publish/msstore-dev-cli/github-actions?tabs=msix) submissions. Keep it unset to prepare packages only.

Push a stable release tag such as `v1.2.3` for a reviewed commit. The job verifies the same run's artifact hash and requires a privately published free product without a pending submission. Avoid concurrent edits in Partner Center while it runs. The [submission script](../scripts/submit_store.py) uploads the package, sets a manual publishing hold and checks the draft ID, private visibility, price, package and hold before sending it for certification. If validation fails, inspect the pending draft in Partner Center before retrying.

Monitor certification in Partner Center. Before enabling tag submissions and before each release, verify the tester groups and absence of a scheduled public release directly in Partner Center. The submission API does not expose those controls. A maintainer must choose **Publish now** for this base product update. Manual runs, release events, prerelease tags and `git-*` tags do not trigger this job. Avoid resubmitting an already accepted version.

Use increasing [Store versions](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements) with nonzero major, fields at most 65535 and a final zero reserved for Microsoft. For example `v1.2.3` maps to `1.2.3.0`. Previews like `v1.2.3-rc.1` use that same numeric value for validation only. Nonrepresentable tags such as `v0.9.1` still produce portable releases.
