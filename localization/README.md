# BoostSSH translations

English is the source language. The other 159 tags follow the [X4B written forms](https://github.com/X4BNet/static-page-i8n/blob/4b17cd5388133ba0947afbaa442d9908a1fe77c9/languages.json), including regional and script variants. The [review index](review.json) records each written form, counts of active and draft entries, usage notes and comparison sources. Counts refer to these catalogs only.

The initial catalog covers common controls, quick connect, saved connections, terminal actions and settings. Coverage varies by language. English remains available for screens and words that have no approved translation. Some languages have both an active file and a draft file. A draft entry is never a fallback.

## Review a translation

1. Find the language in the review index. Check the specified script and region. Compare the wording in the actual screen with the linked applications. Check command verbs, connection states, credentials, port forwarding and command snippets separately. A general application menu may support a verb without supporting its use in an SSH prompt.
2. Keep an uncertain proposal in `drafts/<tag>.json`. When a reviewer can support the wording, move only the reviewed entries into the active catalog. Record the evidence and update the counts. Keep aliases for the same written form aligned.
3. Check the screen with long labels, assistive technology and the language’s text direction. Check English fallback and a related regional locale. Never translate protocol identifiers, user-entered values or server-provided prompts.

These are translation-agent proposals checked against published software usage. The links document terminology and conventions. They do not imply native-speaker approval or endorsement by the referenced applications.

## Desktop packaging

Files in `active/` are named for lowercase BCP 47 tags. Keys are the English UI literals consumed by [Strings.Get](../src/BoostSSH/Strings.cs). A dialog-opening command reuses its base verb and adds an ellipsis. Progress labels such as `Connecting…` have a dedicated entry. The project embeds only active JSON files.

The app uses the current UI culture, then checks its parent cultures. An unreviewed term falls back to its English literal. The lookup stops at script boundaries such as Traditional Chinese and Latin-script Serbian. Pass display text to the lookup and keep control IDs and dialog return tokens stable.

Run the localization tests from the repository root with the .NET 10 SDK.

~~~sh
dotnet test tests/BoostSSH.Tests/BoostSSH.Tests.csproj --filter FullyQualifiedName~LocalizationTests
~~~

## Desktop layout checks

The Windows x64 build exercises the entire [X4B roster](review.json). The parallel Linux
build covers a representative subset with Noto and DejaVu fonts. Both use the Release
assembly produced by `scripts/Test.ps1`. No interactive desktop or internet account is
needed. A local Windows run from the repository root uses the following commands.

~~~powershell
dotnet build tests/BoostSSH.Tests/BoostSSH.Tests.csproj -c Release -p:BaseOutputPath=bin/qa/
python -B scripts/test_localized_ui.py
~~~

On Linux use the [test dependencies](../docs/linux.md) and run
`bash scripts/Test-Keyring.sh python3 -B scripts/test_localized_ui.py --sample`
after building the test assembly. Omit `--sample` to exercise every locale.
The runner uses at most three processes. Each process reuses the Avalonia renderer
and starts a fresh temporary profile for each language. Layout measurements have
separate test reports and do not run a second coverage collector.

The [screen tests](../tests/BoostSSH.Tests/LocaleUiTests.cs) exercise launcher,
settings, editor, management, sync, recovery, agent, log, terminal, file, forwarding,
capture and Kubernetes views. They check clipping, action overlap, automation names,
roles and states, keyboard focus and reading direction. Labels may wrap. A scrollable
viewport can show part of its content. An intentionally shortened value needs a way
to recover the full text. Mirrored windows keep technical values such as hostnames,
fingerprints, commands and terminal output in their original order.

When adding a window or popup, update the construction counts in
[the inventory](../tests/BoostSSH.Tests/LocaleUiInventory.json), register a state in
the appropriate test class and call `Observe` after showing the actual controls.
Each locale must produce the complete state list. The tray menu uses its native
menu model. The OS owns its drawing, file choosers and other system dialogs.

Inspect `artifacts/coverage/locale-ui/` in the platform test evidence. Each worker
writes a JSON line per completed request plus diagnostics and sample screenshots
for layout failures. A request with no active catalog exercises normal fallback.
Draft files stay outside the app. The build steps are capped at nine minutes on
Windows and five minutes on Linux. Keep physical screen reader, display scaling
and native window checks in the [manual review](../design/README.md).
