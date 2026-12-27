// Opt-in Linux x64 check. No default engine, user kubeconfig or existing cluster.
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
type request func(string, object) any

func start(t *testing.T) request {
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

	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	t.Cleanup(cancel)
	cmd := exec.CommandContext(ctx, *engine)
	stdin, err := cmd.StdinPipe()
	check(t, err)
	stdout, err := cmd.StdoutPipe()
	check(t, err)
	check(t, cmd.Start())
	t.Cleanup(func() { stdin.Close(); check(t, cmd.Wait()) })
	enc, dec := json.NewEncoder(stdin), json.NewDecoder(stdout)
	var serial int
	call := func(op string, args object) any {
		t.Helper()
		serial++
		id := strconv.Itoa(serial)
		check(t, enc.Encode(object{"id": id, "op": op, "args": args}))
		var frame struct {
			ID, Error string
			Result    any
		}
		check(t, dec.Decode(&frame))
		// Never log the credential-bearing pipe or unfiltered server diagnostics.
		if frame.ID != id || frame.Error != "" || frame.Result == nil {
			t.Fatalf("engine request %s (%s) failed", id, op)
		}
		return frame.Result
	}
	info := call("info", object{}).(object)
	ver := fmt.Sprint(info["k8s.io/client-go"])
	if len(ver) < 6 || ver[:6] != "v0.37." {
		t.Fatal("select the 1.37 engine")
	}
	t.Logf("client-go %s, Helm %v", ver, info["helm.sh/helm/v4"])
	call("open", object{"server": cfg.Host, "ca": string(cfg.CAData), "certificate": string(cfg.CertData), "key": string(cfg.KeyData)})
	call("test", object{})
	return call
}
