# Portable transcript v1

[Android.json](Android.json) is a single encrypted packet produced by Android's `TranscriptCodec`. The two output events and the destination are synthetic. The public test passphrase is `fixture-π`. No local device key or plaintext epoch key is included.

## Packet

The file is a UTF-8 JSON object. The session ID is `cafebabe-0000-4000-8000-000000000009` and the part ID is `cafebabe-0000-4000-8000-000000000010`. This first packet has `version` 1, `sequence` 0 and an empty `previous` string. Each subsequent packet identifies its predecessor by the lowercase SHA-256 hex digest of the predecessor's exact file bytes.

The random `epoch` UUID must equal the `deviceId` in the envelope stored in `wrapped`. That string contains a [format 2 envelope](../backup/README.md) protecting the 32-byte epoch key with the test passphrase. Preserve the exact decoded string, including field order and JSON escaping. Parsing the envelope and reserializing it can change the authenticated bytes.

The `nonce` contains 12 bytes encoded as Base64. The `data` field contains Base64-encoded AES-256-GCM ciphertext followed by its 16-byte tag. The authenticated additional data joins the following values in UTF-8 with a single LF between them and no trailing newline. The empty previous value still occupies a line.

```text
boostssh-transcript-v1
{session}
{part}
{sequence}
{previous}
{epoch}
{wrapped}
```

## Expected content

Recover the epoch from the packet and passphrase on a fresh reader. The authenticated payload has destination `ssh://alice@app.test:2222`, state `COMPLETE`, start time `1700000000000` and end time `1700000003000`. Times are Unix milliseconds. Verify both events in order, with no trailing newlines.

| Time | Kind | Text |
| --- | --- | --- |
| 1700000001000 | OUTPUT | Hello π |
| 1700000002000 | OUTPUT | 你好 🌍 |

The Android contract runner generates a new packet when called with `--generate --vectors <empty-directory>`. The epoch, wrapped key, nonce and ciphertext change on each run. Compare the recovered payload and stable identifiers when reviewing a refreshed vector.
