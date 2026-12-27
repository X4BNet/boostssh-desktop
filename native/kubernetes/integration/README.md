# Live Kubernetes workspace test

This opt-in test runs the [desktop engine protocol](../PROTOCOL.md) against a fresh Kubernetes API server and etcd. It runs as an unprivileged user on Linux x64, including WSL 2. The standalone Go module is independent of desktop packaging and normal CI.

## Prerequisites

- Go 1.26 or later and an executable `/tmp` with room for the temporary control plane.
- A trusted local Linux x64 BoostSSH 1.37 engine. Follow the [single-lane build instructions](../PROTOCOL.md#build-and-licensing) with `--minor 1.37 --rid linux-x64`.
- A local copy of [envtest v1.37.0 for Linux x64](https://github.com/kubernetes-sigs/controller-tools/releases/download/envtest-v1.37.0/envtest-v1.37.0-linux-amd64.tar.gz). Obtain it separately and verify its SHA-512 against the [Kubernetes SIGs release index](https://raw.githubusercontent.com/kubernetes-sigs/controller-tools/HEAD/envtest-releases.yaml) before extraction.

```text
1d1c453633b72c161a5d5a886cde7ac850be1a2ac796a9e1d4ffacacc64868295bdd2d57aa66cd0c158f5ce510f5dfe3fbc61ac21bd3dcfb875bd70658aa663a
```

Use the extracted `controller-tools/envtest` directory containing `etcd`, `kube-apiserver` and `kubectl`. The test verifies each copy against the SHA-256 hashes pinned in `environment_test.go` before executing it. It never downloads Kubernetes tools or changes your installed clients.

## Run

From this directory, download the test module’s Go dependencies once if needed. This step may contact the Go module proxy.

```sh
GOWORK=off GOTOOLCHAIN=local go mod download
```

Supply both absolute paths. The test skips when both flags are omitted and fails if only one path is supplied. Disable test caching so each run uses a new control plane.

```sh
GOWORK=off GOTOOLCHAIN=local GOPROXY=off go test -v -count=1 -timeout=3m \
  -engine /absolute/path/boostssh-kube-engine-1.37 \
  -assets /absolute/path/controller-tools/envtest
```

The test clears inherited environment settings, creates a private temporary home and kubeconfig path, disables existing-cluster mode and verifies loopback endpoints. Only the temporary control plane supplies credentials. Cleanup closes the host, stops the control plane and removes the test directory.

The checks cover discovery, ConfigMap create and delete previews, reviewed creation, list and get, and deletion bound to the UID and resource version. Two in-memory Helm charts contain only a ConfigMap. The test checks chart digests, previews, install, upgrade, release identity, revision history, rollback and uninstall. It verifies live ConfigMap values after each change. Helm stores its release records in the disposable cluster.

The scope is the Go host. Desktop UI, broker authorization, workload scheduling, cluster controllers and external registries require separate testing.
