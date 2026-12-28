# Disposable Kubernetes and Helm tests

The [Linux CI workflow](../../../.github/workflows/linux.yml) runs these tests after publishing the Linux x64 application. It starts a fresh Kubernetes 1.37 API server and etcd, then exercises the [desktop protocol](../PROTOCOL.md) through the same engine binary packaged with BoostSSH. A missing or skipped scenario fails the build. The desktop release and Store workflows both depend on this Linux job.

## Run locally

Use an unprivileged Linux x64 account or WSL with Go 1.26 or later, Python 3.9+, curl and an executable `/tmp`. Run from the repository root after building the Linux desktop.

```sh
python3 -B native/kubernetes/integration/run.py
```

To build just the required 1.37 engine and run the tests with that file, use the following commands.

```sh
python3 -B native/kubernetes/build.py --minor 1.37 --rid linux-x64 \
  --output artifacts/test/boostssh-kube-engine-1.37
python3 -B native/kubernetes/integration/run.py --engine artifacts/test/boostssh-kube-engine-1.37
```

Use only a trusted engine. The runner downloads the [Kubernetes SIGs envtest archive](https://github.com/kubernetes-sigs/controller-tools/releases/download/envtest-v1.37.0/envtest-v1.37.0-linux-amd64.tar.gz) for the test process. It verifies the pinned [upstream SHA-512](https://raw.githubusercontent.com/kubernetes-sigs/controller-tools/HEAD/envtest-releases.yaml) before extracting the three required binaries. The Go fixture verifies each binary's SHA-256 before starting it. For an existing archive, add `--archive /path/to/envtest-v1.37.0-linux-amd64.tar.gz`. Go fetches module dependencies during setup. With dependencies already cached, set `GOPROXY=off` to run with the local archive offline.

This test setup does not install a client or modify the user's PATH. The desktop application still requires a user-installed kubectl.

## What runs

- **ConfigMap** checks API discovery, preview without persistence, reviewed creation, listing, retrieval and deletion bound to the resource UID and version.
- **OwnershipAndStaleReviews** reads owner and dependent metadata in both directions, rejects stale edits and deletions after a concurrent update, verifies a fresh review succeeds and rejects the old identity after a same-name replacement.
- **Helm** uses two local chart versions to test previews, install, upgrade, history, rollback and uninstall. Swapping chart bytes or submitting an obsolete release revision, UID or resource version must leave both the release and its ConfigMap unchanged.
- **Watch** creates an object between list and watch, then checks the add, update and delete events, cancellation and continued use of the same connection.

The fixture clears inherited settings, disables existing-cluster mode, requires loopback endpoints and issues fresh test credentials. A dedicated kubectl reads back object contents and versions independently of the engine. It uses a private kubeconfig created only for this run. The local chart requires no external registry. Cleanup stops the engine, API server and etcd and removes the temporary directories.

This suite covers the packaged Go engine. UI, broker authorization, workload scheduling and controller reconciliation require separate tests.

## Run a single scenario

With an extracted, verified envtest archive, run a specific subtest directly from this directory. Both flags require absolute paths. Bare `go test` skips the fixture so it cannot silently select an existing cluster.

```sh
GOWORK=off GOTOOLCHAIN=local go test -v -count=1 -timeout=4m -run '^TestWorkspace$/^Helm$' . \
  -args -engine /absolute/path/boostssh-kube-engine-1.37 \
  -assets /absolute/path/controller-tools/envtest
```
