# Kubernetes

## Portable profiles

[KubernetesProfiles.json](KubernetesProfiles.json) contains synthetic records
for the [group catalog](../groups/ConnectionGroups.json). The first profile
uses an SSH route and two groups. The second connects directly and retains
another context. The wrapper's `version`, `recordType` and `backupField`
describe the example. Only the rows under `kubernetesProfiles` are payload data.

Use the existing [Drive vault](../vault/) record key
`KubernetesProfile:<uuid>` and the same revisions, merge and deletion rules
used for SSH entries. The [encrypted backup](../backup/) payload has an optional
`kubernetesProfiles` array. Each row has a stable `id` UUID, `modified` in Unix
milliseconds and a `values` map of strings.

| Value | Meaning |
| --- | --- |
| `name` | Saved display name |
| `context` | Selected context name, possibly empty for manual configuration |
| `namespace` | Selected namespace |
| `server` | HTTPS endpoint matching the selected configuration |
| `sshConnectionId` | SSH connection UUID or an empty string for direct access. A missing referenced connection must never imply direct access. |
| `pin` | `Auto` or the Kubernetes minor such as `1.37` (Android engine `137`) |
| `groupIds` | JSON array of unique, sorted bare group UUIDs |
| `configuration` | JSON object with the selected normalized kubeconfig |
| `contexts` | Optional JSON array of other contexts, each with a unique `name`, `namespace` and nested `configuration` object |

Keep profiles within 2 MiB. A client that edits the selected context must
preserve other contexts. The normalized configuration has a `server`, optional
`serverName` and PEM `ca`, a boolean `insecure` flag and an `authentication`
method. Omitted TLS flags default to verified TLS.

| Authentication | Portable fields |
| --- | --- |
| `token` | Static bearer `token` |
| `certificate` | Inline PEM `certificate` and `key`. See [passphrase protection](#passphrase-protection) for encrypted private keys. |
| `oidc` | `oidcIssuer`, `oidcClient` and space-separated `oidcScopes`. Sign in locally on each device. |

Treat all contexts as secret. Use only the existing encrypted storage and
transfer paths. Exclude raw source files, local paths, plugins, executable
commands, OIDC grants or cached tokens, dial addresses, sessions and history.
Importing a profile must never launch a command or connect automatically.

When migrating, resolve [legacy group IDs](../groups/) first. Reuse the
profile UUID, record successful migration durably and respect existing
deletions on retries. If a profile cannot be represented safely, retain the
original on the source device pending migration. Never remove protection to
enable sync.

## Passphrase protection

BoostSSH supports two independent passphrases. A **private key passphrase**
opens an encrypted PEM. A **profile passphrase** locks the selected credentials
and all alternate contexts. These are BoostSSH extensions to the saved profile.
Do not include them in a kubeconfig passed to the Kubernetes client.

Keep an imported encrypted PEM encrypted. If the key needs a passphrase and
none is saved, request it at use time. Persist a remembered key passphrase only
inside the protected payload below. Use the unlocked key only in the local
connection scope. Never silently convert a protected profile or key to an
unprotected one on import, edit, copy, backup or sync.

### Portable credential envelope, version 2

The selected `configuration` JSON object keeps public connection settings such
as `authentication`, `server`, `ca` and the issuer. It gains one nested object
named `passphraseProtection` with exactly three members.

| Member | Encoding |
| --- | --- |
| `version` | JSON integer `2` |
| `wrappedKey` | [Backup format 2, schema 1](../backup/) object. Its plaintext is one random 32-byte data key. Set `deviceId` to `boostssh.kubernetes.credentials.v1`. |
| `secrets` | `pp1:` followed by standard Base64 of a fresh 12-byte nonce, the AES-256-GCM ciphertext under that data key and its 16-byte authentication tag, concatenated in that order |

The additional authenticated data for `secrets` is the UTF-8 encoding of
`boostssh.kubernetes.credentials.v1:<profile-uuid>:credentials.v2` with the
canonical lowercase hyphenated UUID substituted, no brackets or newline.
Use the backup codec's original additional data for `wrappedKey`. Verify both
tags before accepting or using credentials.

The plaintext of `secrets` is a UTF-8 JSON object with only applicable members
from `token`, `certificate`, `key`, `keyPassphrase` and `contexts`. Here
`contexts` is an array of alternate contexts in the same shape as above.
Apply the normal allowlist on unlock, including all alternate contexts.
Reject clear credentials alongside the envelope, nonempty outer `contexts`,
nested envelopes and runtime grants such as `oidcState`. Reject unknown
versions and malformed packets without attempting a plaintext fallback.

An unchanged protected record can sync while locked. Preserve its encrypted
bytes when editing unrelated metadata. Copies that change the UUID require
unlock and a fresh seal under the destination UUID. Block that operation when
the credentials are unavailable. Earlier local envelopes stay local until an
authenticated migration can remove device state and seal the portable fields.
Keep credentials unavailable on a wrong passphrase, cancellation or failure.

[ProtectedProfile.json](ProtectedProfile.json) uses a synthetic client certificate
and an encrypted PKCS#8 key, plus an alternate token context. Its `profile`
is the only wire row. The public test `passphrase` and expected `secrets`
are separate test inputs. Consumers should check unlock and the encrypted key,
reject a different profile UUID or a changed packet, and confirm that a locked
round trip preserves the envelope. Never use these test credentials elsewhere.

## Client selection

[releases.json](releases.json) records the version choices that Android and desktop make for the same Kubernetes minor release. The protocol number identifies the Android engine interface. The array maps each unique minor to its exact kubectl and Helm versions. Order matches the Android release inventory.

Android checks these three fields against its native release lock. Desktop checks the same fields against its tool catalog. Per-platform binary hashes, download locations and executable formats belong in each client. This file is test data and never authorizes a download.

When adding a release line, update the two catalogs, confirm binary provenance in each project, then revise this file and run both consumers’ tests before advancing their pins.
