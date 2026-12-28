# Drive vault vectors

[Android.json](Android.json) and [Windows.json](Windows.json) describe two states of one synthetic vault. Each file packages a test-only recovery code, a key-wrap envelope in `header` and an encrypted `snapshot`. The wrapper is for tests. Drive stores the two envelopes as separate objects. All example keys and data are disposable and public. Never use them with personal data.

## Envelope v3

The UTF-8 JSON fields are `formatVersion` (3), `purpose` (`key-wrap` or `snapshot`), `vaultId`, `epoch`, `installationId`, `sequence`, `snapshotId`, `salt`, `nonce` and `ciphertext`. IDs are UUID strings. Epoch and sequence are positive integers. Salt (16 bytes), nonce (12 bytes) and ciphertext with its 16-byte authentication tag use standard Base64.

A BSR1 code encodes 32 random bytes and the first four bytes of their SHA-256 checksum as uppercase hexadecimal after `BSR1-`. The recovery secret unwraps a 32-byte vault root. The root opens snapshots. Each envelope derives an AES-256-GCM key through HKDF-SHA256 with its salt and the appropriate input secret. The UTF-8 info string joins these lines with LF and no trailing newline. Braces mark values substituted from the envelope.

```text
BoostSSH Drive HKDF v3
{purpose}
{vaultId}
{epoch}
```

The authenticated additional data uses the same line convention.

```text
BoostSSH Drive v3
{purpose}
{vaultId}
{epoch}
{installationId}
{sequence}
{snapshotId}
{salt}
{nonce}
```

## Snapshot v2

After authentication, the snapshot contains `payloadVersion` 2, the same `vaultId`, a device clock and revision arrays under `records`. Record names combine the type and UUID with a colon. Each revision identifies its device and counter, causal context, deletion status and, for a live revision, a record. Merging the two example snapshots in either order must yield the same visible data without conflicts.

The starting connection named Android uses `alice@app.test:2222`, a linked identity, a Greeting snippet containing `echo '你好'`, an automatic 8080 to 80 forward and [icon preferences](../icons/README.md). The desktop snapshot renames it Edited, adds a Windows connection for `bob@win.test`, changes the connection badge to `cloud|🧪` and retains the cluster image with a new flag. Both clients must preserve the original connection and identity IDs, port and snippet. The desktop bundle wraps the same root with a fresh synthetic recovery code.

Fixture checks compare authenticated records and merge results. Fresh random salts, keys, nonces and IDs make byte-for-byte regeneration inappropriate.

The initial vectors predate [Kubernetes profile sync](../kubernetes/#portable-profiles).
New snapshots can include `KubernetesProfile:<uuid>` entries in the same records
map, with the same revision and deletion rules. Upgrade every writer before
enabling sync of cluster profiles. Older readers may reject an unfamiliar record type.
