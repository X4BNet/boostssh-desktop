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
