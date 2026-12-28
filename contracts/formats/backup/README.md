# Encrypted local backups

[AndroidLocal.json](AndroidLocal.json) and [WindowsLocal.json](WindowsLocal.json) are standalone encrypted backup files produced by the two clients. Both contain synthetic examples. Their public test passphrase is `fixture-π`. Do not use it outside tests.

## Format 2, schema 1

The UTF-8 JSON object contains `formatVersion` 2, `schemaVersion` 1, a UUID `backupId`, a `deviceId`, an ISO 8601 UTC `createdAt` timestamp, `kdf` and `cipher`.

- `kdf` uses `name` equal to `argon2id`, a 16-byte random `salt`, `memoryKiB` 65536, `iterations` 3 and `parallelism` 1. The UTF-8 passphrase derives a 32-byte key using Argon2 version 1.3.
- `cipher` uses `name` equal to `AES-256-GCM`, a 12-byte `nonce` and `ciphertext` containing the encrypted payload followed by the 16-byte tag. Binary fields use standard Base64. Readers handle padded and unpadded strings.
- Authenticated additional data joins `formatVersion`, `schemaVersion`, `backupId`, `deviceId` and `createdAt` as UTF-8 strings with a single LF between fields and no trailing newline. Preserve the timestamp's exact spelling.

Check the envelope and authenticate the complete ciphertext before applying any rows. The decrypted object has `payloadVersion` 1 and arrays of records such as connections, identities, links, forwards, snippets and preferences. It has a separate purpose and key source from the [Drive vault](../vault/README.md).

The optional `kubernetesProfiles` array contains [portable Kubernetes records](../kubernetes/#portable-profiles).
Its absence in older files means the writer supplied no cluster records. Keep
previously local clusters safe when importing a backup from before migration.

## Expected import

The Android file contains one connection at `app.test`, one identity, one snippet and one saved automatic forward. The desktop file preserves the linked identity and forward, renames the connection Edited, adds a Desktop snippet containing `echo 'π'` and updates the connection and cluster badges. The additional Windows connection in the Drive example is absent from these local backups.
