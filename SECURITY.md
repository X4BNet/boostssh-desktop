# Reporting a security issue

Please keep sensitive reports out of public issues, discussions, pull requests and CI logs.

Use this repository’s **Security → Report a vulnerability** option when available. If the option is unavailable, contact an X4BNet maintainer through an existing private channel. If you need a contact, ask for a private reporting channel in an issue without describing the problem.

Include the affected release or commit, target OS and architecture, relevant feature, what happened, expected behavior and the smallest steps to reproduce with a test account. Tell us whether the issue affects a shared format so we can coordinate with the Android and contracts maintainers.

Use fictional hosts and disposable profiles. Omit private keys, passwords, recovery codes, vault contents, Google authorization links, tokens, kubeconfigs, personal addresses and terminal recordings. Treat screenshots, logs and crash dumps as sensitive. If a credential has already been shared, use the issuing service’s recovery or revocation process.

## Scope

This client is in preview. Reports about the current source, distributed packages, host identity verification, session isolation, stored data, sync and build integrity are welcome. Please include the last known working version if you have one. We do not promise a fixed response time or support window for preview builds.

Maintainers should acknowledge the report privately, confirm the affected builds, coordinate changes in all affected clients and agree on disclosure timing with the reporter. Publish fixes and redacted guidance without attaching sensitive reproductions.
