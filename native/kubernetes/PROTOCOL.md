# Desktop Kubernetes engine protocol 1

The C# credential broker starts one private versioned engine per connection, for example `boostssh-kube-engine-1.37.exe` on Windows or `boostssh-kube-engine-1.37` on Linux. The broker checks for the user-installed kubectl on PATH first. The engine has no command line configuration, control network listener or interactive local shell. Use redirected stdin and stdout, UTF-8 without BOM and one JSON object per line. Drain or discard stderr separately. Never log the channel or expose it directly to a UI process. Close stdin to shut down. Do not automatically retry writes after losing a response.

The optional local Bash window uses a separate, per-window pipe for supported kubectl queries. Each peer verifies the operating system user, process and executable. The desktop asks for approval before passing each command through the existing broker validation and returning plain text to Bash. Local tools have the permissions of the desktop user. The bridge never supplies the saved profile or an engine channel.

## Build and licensing

Run `python native/kubernetes/package.py win-x64 artifacts/engine/win-x64` from the desktop repository root to reproduce the Windows x64 matrix, or select `win-arm64` or `linux-x64`. The build uses Git and Go 1.27.4 in CI. For one native lane use `python native/kubernetes/build.py --minor 1.37 --rid win-x64 --test --output artifacts/boostssh-kube-engine-1.37.exe`. For cross-compilation omit `--test`. Supply `--source PATH` to use a local Git repository containing the pinned release. Local edits are ignored.

The [GPL-3.0-or-later grant](https://github.com/X4BNet/android-boostssh-kubernetes/blob/196e3f3e8eef78fa4b6a5352b6e7a91906dc8edf/README.md#license) covers the original [Android engine sources](https://github.com/X4BNet/android-boostssh-kubernetes/tree/68eff8a3df7a2cea54870711f8eee4133fde110a). The build uses those Go packages and their per-minor lockfiles directly, without Android JNI or Android executables. Compatibility edits are confined to temporary build copies. Each build produces a dependency notice file covering the selected target, with versions and licenses from the linked module graph. Neither kubectl nor the Helm CLI is part of the engine binary.

### Local verification

Run `dotnet test tests/BoostSSH.Kubernetes.Tests -c Release --filter FullyQualifiedName~KubernetesEngineHostTests` after building the native 1.37 engine for your OS. The test looks for the packaged host in `artifacts/kubernetes/<rid>`. To test a separate trusted build, set `BOOSTSSH_TEST_KUBE_HOST` to the absolute path of that 1.37 executable. The test skips if no host is present. It starts a synthetic HTTPS listener restricted to loopback and verifies that the managed session preserves the API hostname over a forwarded route, sends fixture authorization, retrieves a pod and follows the stream protocol for container logs. It needs no cluster, kubeconfig or credentials.

On Linux, use `bash scripts/Test-Keyring.sh dotnet test tests/BoostSSH.Kubernetes.Tests -c Release` for the complete Kubernetes suite, including protected profile storage. The wrapper creates an isolated D-Bus session and temporary keyring. These tests use headless Avalonia.

## Session and requests

IDs are unique nonempty strings up to 128 bytes. At most 32 active operations per connection, 32 MiB per request line, 32 MiB per response payload and 64 KiB per binary chunk. Wait for the open result before starting work. A session accepts only one configuration. The broker supplies the original HTTPS URL, optional CA certificate, client certificate and unlocked key **as PEM text**, or a bearer token. The default uses system trust. For a tunnel set `dialAddress` to the broker's loopback forward such as `127.0.0.1:50930`. `server` keeps the original HTTPS authority and optional `serverName` is the explicit TLS name override. Only a deliberate per-profile decision may set `insecure`. Do not forward kubeconfig plugins, proxy settings or refresh grants. Refresh an OIDC access token with a new `token` request.

```jsonl
{"id":"1","op":"open","args":{"server":"https://api.example.invalid:6443","token":"fixture-only"}}
{"id":"2","op":"info"}
{"id":"3","op":"test"}
{"id":"4","op":"discover"}
{"id":"5","op":"list","args":{"group":"","version":"v1","resource":"pods","namespace":"default","summary":true}}
{"id":"6","op":"get","args":{"version":"v1","resource":"pods","namespace":"default","name":"demo"}}
{"id":"7","op":"overview","args":{"namespace":"default"}}
{"id":"8","op":"helm","args":{"action":"list","namespace":"default"}}
{"id":"9","op":"token","args":{"token":"renewed-fixture-only"}}
```

An operation ends with `{"id":"5","result":...}` carrying the original Android JSON value, or `{"id":"5","error":"..."}`. Operations can finish out of order. Errors and results may include private server data. Apply broker redaction and access controls before display. Only a successful terminal result confirms success.

The engine accepts `test`, `discover`, `list`, `findResources`, `workloadPods`, `get`, `relations`, `delete`, `patch`, `apply`, `edit`, `operation`, `access`, `overview`, `helm`, `prometheus`, `command`, `files` and `debug` with the [Android request fields](https://github.com/X4BNet/android-boostssh-kubernetes/blob/68eff8a3df7a2cea54870711f8eee4133fde110a/engine/engine.go#L301-L334). Require the same review and preconditions before writes. `info` identifies the actual client-go and Helm versions. `parse`, `validate` and `format` accept `args.text` containing kubeconfig or manifest text, and `format` accepts `args.mask` for redaction. Parsing kubeconfig can return authentication material and belongs inside the broker.

### Resource relationships

`relations` checks the selected object's UID against its current metadata. The desktop adapter includes its `owners` (Kubernetes owner references) alongside the engine's existing `items` (dependents) and `warnings`. This lets the tree follow either direction without requesting whole objects, including Secrets. Warnings indicate partial results, for example when a caller may read an object but cannot list one of the dependent types. The UI presents a summary and keeps the visible branches.

Each expanded branch requests its own metadata once. Expansion is serial and limited to 32 scans, 240 related resources and eight levels per tree. Only selecting a name requests full details. An explicit denial from `access` blocks navigation. When self-review is unavailable, the Kubernetes API still authorizes each read.

## Streams

```jsonl
{"id":"10","op":"logs","args":{"namespace":"default","pod":"demo","uid":"fixture-uid","container":"web","tail":300,"previous":false,"follow":true,"timestamps":true}}
{"id":"11","op":"watch","args":{"version":"v1","resource":"pods","namespace":"default","summary":true,"resourceVersion":"700"}}
{"id":"12","op":"exec","args":{"namespace":"default","pod":"demo","uid":"fixture-uid","container":"web","tty":true,"command":["sh"]}}
{"id":"13","op":"forward","args":{"namespace":"default","service":"api","uid":"fixture-uid","remotePort":443,"localPort":0}}
{"id":"14","op":"files","args":{"namespace":"default","pod":"demo","uid":"fixture-uid","container":"web","action":"list","path":"/app"}}
{"id":"15","op":"download","args":{"namespace":"default","pod":"demo","uid":"fixture-uid","container":"web","path":"/app/readme"}}
{"id":"16","op":"upload","args":{"namespace":"default","pod":"demo","uid":"fixture-uid","container":"web","path":"/app/example"}}
```

Watch, logs, exec, forward, download and upload emit `{"id":"12","event":"open"}` when accepted, including a numeric `port` for forwards. A forward takes either a service or a pod and the matching UID. For attach, send `exec` with `attach:true` and omit the command. For one-shot commands use `command` without TTY or attach to receive stdout, stderr and exit state.

Each output chunk is `{"id":"12","event":"data","data":"..."}` with standard base64 bytes. Boundaries can split UTF-8, terminal escapes and newline-delimited watch records. For in-place file editing `files` supports list, read, write, rename, delete, rmdir and mkdir. Use an absolute path, base64 `data` for writes, and absolute `destination` for rename. Stream large files. Commit a staged download only on terminal success.

Control messages reuse the active ID and have no separate reply. Wait for open before sending input or resizes. Cancellation also works during setup. Explicit EOF is the upload commit signal. A cancelled or failed upload must never send EOF.

```jsonl
{"id":"12","op":"resize","columns":100,"rows":40}
{"id":"16","op":"write","data":"aGVsbG8K"}
{"id":"16","op":"eof"}
{"id":"13","op":"cancel"}
```
