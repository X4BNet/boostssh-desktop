// Linux x64 integration fixture. Never fall back to a user kubeconfig or existing cluster.
package integration

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"net"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"testing"
	"time"

	"sigs.k8s.io/controller-runtime/pkg/envtest"
)

var (
	engine = flag.String("engine", "", "absolute path to the trusted Linux x64 BoostSSH 1.37 engine")
	assets = flag.String("assets", "", "directory containing upstream Linux x64 envtest v1.37.0 binaries")
)

func check(t *testing.T, err error) {
	t.Helper()
	if err != nil {
		t.Fatal(err)
	}
}

// Copy before verifying so the processes run the exact bytes checked here.
// Individual SHA-256 values come from the SHA-512-verified upstream archive.
func verifyAssets(t *testing.T, dir string) {
	for name, expected := range map[string]string{
		"kube-apiserver": "6207beb6d74effa86ccfdbd624c1699477755993d6056e41f90b65e6341b7f78",
		"etcd":           "6f27ae12fec11d33dafbce9ca8dff02bd15447355dac90b311270896e72513fa",
		"kubectl":        "6129359f4e1f3848a5572ccb0b26cf28b8ca08cef38c95a765b2f64a2c961a2f",
	} {
		src, err := os.Open(filepath.Join(*assets, name))
		check(t, err)
		defer src.Close()
		dst, err := os.OpenFile(filepath.Join(dir, name), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0700)
		check(t, err)
		digest := sha256.New()
		_, err = io.Copy(io.MultiWriter(dst, digest), src)
		check(t, dst.Close())
		check(t, err)
		if fmt.Sprintf("%x", digest.Sum(nil)) != expected {
			t.Fatalf("%s does not match upstream envtest v1.37.0", name)
		}
	}
}

type object = map[string]any

// The test cases run sequentially on a single protocol stream and use the
// current subtest for diagnostics. Never print the credential-bearing payloads.
type engineClient struct {
	enc    *json.Encoder
	dec    *json.Decoder
	serial int
	config string
}

type response struct {
	ID, Error, Event string
	Result           any
	Data             []byte
}

func (r *engineClient) send(t *testing.T, op string, args object) string {
	t.Helper()
	r.serial++
	id := strconv.Itoa(r.serial)
	check(t, r.enc.Encode(object{"id": id, "op": op, "args": args}))
	return id
}

func (r *engineClient) read(t *testing.T, id string) response {
	t.Helper()
	var frame response
	check(t, r.dec.Decode(&frame))
	if frame.ID != id {
		t.Fatalf("unexpected response ID for request %s", id)
	}
	return frame
}

func (r *engineClient) exchange(t *testing.T, op string, args object, reject bool) any {
	t.Helper()
	id := r.send(t, op, args)
	frame := r.read(t, id)
	if frame.Event != "" {
		t.Fatalf("unexpected stream response to request %s (%s)", id, op)
	}
	if reject {
		if frame.Error == "" || frame.Result != nil {
			t.Fatalf("request %s (%s) should have been rejected", id, op)
		}
	} else if frame.Error != "" || frame.Result == nil {
		t.Fatalf("engine request %s (%s) failed", id, op)
	}
	return frame.Result
}

func (r *engineClient) do(t *testing.T, op string, args object) any {
	t.Helper()
	return r.exchange(t, op, args, false)
}

func (r *engineClient) reject(t *testing.T, op string, args object) {
	t.Helper()
	r.exchange(t, op, args, true)
}

func start(t *testing.T) *engineClient {
	if *assets == "" && *engine == "" {
		t.Skip("supply both -assets and -engine to opt in")
	}
	if runtime.GOOS != "linux" || runtime.GOARCH != "amd64" || os.Geteuid() == 0 {
		t.Fatal("use an unprivileged Linux x64 account")
	}
	if !filepath.IsAbs(*assets) || !filepath.IsAbs(*engine) {
		t.Fatal("supply absolute -engine and -assets paths")
	}
	stat, err := os.Stat(*engine)
	check(t, err)
	if !stat.Mode().IsRegular() || stat.Mode()&0111 == 0 {
		t.Fatal("the selected engine must be executable")
	}

	// This standalone test module owns its process. Discard all ambient cluster,
	// binary overrides, proxies and Helm configuration before starting services.
	os.Clearenv()
	dir, err := os.MkdirTemp("/tmp", "boostssh-envtest-")
	check(t, err)
	t.Cleanup(func() { check(t, os.RemoveAll(dir)) })
	t.Chdir(dir)
	for key, value := range map[string]string{"HOME": dir, "TMPDIR": dir, "PATH": dir, "KUBECONFIG": filepath.Join(dir, "unused")} {
		check(t, os.Setenv(key, value))
	}
	verifyAssets(t, dir)
	existing := false
	plane := &envtest.Environment{BinaryAssetsDirectory: dir, UseExistingCluster: &existing, DownloadBinaryAssets: false}
	plane.ControlPlane.GetAPIServer().SecureServing.Address = "127.0.0.1"
	t.Cleanup(func() { check(t, plane.Stop()) })
	cfg, err := plane.Start()
	check(t, err)
	endpoint, err := url.Parse(cfg.Host)
	check(t, err)
	if endpoint.Scheme != "https" || !net.ParseIP(endpoint.Hostname()).IsLoopback() || !net.ParseIP(plane.ControlPlane.Etcd.URL.Hostname()).IsLoopback() ||
		len(cfg.CAData) == 0 || len(cfg.CertData) == 0 || len(cfg.KeyData) == 0 {
		t.Fatal("expected a private loopback control plane with fresh client credentials")
	}

	ctx, cancel := context.WithTimeout(context.Background(), 120*time.Second)
	t.Cleanup(cancel)
	cmd := exec.CommandContext(ctx, *engine)
	stdin, err := cmd.StdinPipe()
	check(t, err)
	stdout, err := cmd.StdoutPipe()
	check(t, err)
	check(t, cmd.Start())
	t.Cleanup(func() { stdin.Close(); check(t, cmd.Wait()) })
	// The independent reader gets only the temporary control plane's client
	// credentials. The engine still opens through its normal private pipe.
	config := filepath.Join(dir, "reader.json")
	data, err := json.Marshal(object{
		"apiVersion": "v1", "kind": "Config", "current-context": "test",
		"clusters": []object{{"name": "test", "cluster": object{"server": cfg.Host, "certificate-authority-data": cfg.CAData}}},
		"users":    []object{{"name": "test", "user": object{"client-certificate-data": cfg.CertData, "client-key-data": cfg.KeyData}}},
		"contexts": []object{{"name": "test", "context": object{"cluster": "test", "user": "test"}}},
	})
	check(t, err)
	check(t, os.WriteFile(config, data, 0600))
	call := &engineClient{enc: json.NewEncoder(stdin), dec: json.NewDecoder(stdout), config: config}
	info := call.do(t, "info", object{}).(object)
	ver := fmt.Sprint(info["k8s.io/client-go"])
	if len(ver) < 6 || ver[:6] != "v0.37." {
		t.Fatal("select the 1.37 engine")
	}
	t.Logf("client-go %s, Helm %v", ver, info["helm.sh/helm/v4"])
	call.do(t, "open", object{"server": cfg.Host, "ca": string(cfg.CAData), "certificate": string(cfg.CertData), "key": string(cfg.KeyData)})
	call.do(t, "test", object{})
	return call
}

// Only the verified test binary is on PATH. This private config points to the
// loopback server and is never used for engine requests.
func (r *engineClient) kubectl(t *testing.T, args ...string) []byte {
	t.Helper()
	ctx, cancel := context.WithTimeout(t.Context(), 15*time.Second)
	defer cancel()
	flags := []string{"--kubeconfig", r.config, "--namespace=default", "--request-timeout=10s"}
	raw, err := exec.CommandContext(ctx, "kubectl", append(flags, args...)...).Output()
	if err != nil {
		t.Fatalf("kubectl %s failed on the disposable server: %v", args[0], err)
	}
	return raw
}

// Read independently of the engine so a stale client-side cache cannot make a
// failed mutation look successful.
func (r *engineClient) checkConfigMap(t *testing.T, name, marker string, target object) {
	t.Helper()
	raw := r.kubectl(t, "get", "configmap", name, "--ignore-not-found", "-o", "json")
	if target == nil {
		if len(raw) != 0 {
			t.Fatalf("kubectl found an unexpected ConfigMap %s", name)
		}
		return
	}
	var cm struct {
		Metadata struct{ UID, ResourceVersion string }
		Data     map[string]string
	}
	check(t, json.Unmarshal(raw, &cm))
	if cm.Metadata.UID != target["uid"] || cm.Metadata.ResourceVersion != target["resourceVersion"] || cm.Data["marker"] != marker {
		t.Fatalf("kubectl and the engine disagree about ConfigMap %s", name)
	}
}
