package integration

import (
	"archive/tar"
	"bytes"
	"compress/gzip"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"maps"
	"slices"
	"strings"
	"testing"
)

const name = "boostssh-integration"

func TestWorkspace(t *testing.T) {
	call := start(t)
	resources := call("discover", object{}).(object)["resources"].([]any)
	if !slices.ContainsFunc(resources, func(v any) bool { return v.(object)["resource"] == "configmaps" }) {
		t.Fatal("ConfigMaps missing from discovery")
	}
	t.Logf("Discovered %d resources", len(resources))
	testApply(t, call)
	testHelm(t, call)
}

// Read back from Kubernetes directly instead of trusting the write response.
func verify(t *testing.T, call request, want string) object {
	t.Helper()
	target := object{"group": "", "version": "v1", "resource": "configmaps", "namespace": "default"}
	list := call("list", target).(object)["items"].([]any)
	present := slices.ContainsFunc(list, func(v any) bool { return v.(object)["metadata"].(object)["name"] == name })
	if present != (want != "") {
		t.Fatalf("unexpected ConfigMap presence, expected marker %q", want)
	}
	if !present {
		return nil
	}
	target["name"] = name
	current := call("get", target).(object)
	if current["data"].(object)["marker"] != want {
		t.Fatalf("expected marker %q", want)
	}
	meta := current["metadata"].(object)
	for _, k := range []string{"uid", "resourceVersion"} {
		if value, ok := meta[k].(string); !ok || value == "" {
			t.Fatalf("missing ConfigMap %s", k)
		}
		target[k] = meta[k]
	}
	return target
}

func testApply(t *testing.T, call request) {
	verify(t, call, "")
	manifest, err := json.Marshal(object{"apiVersion": "v1", "kind": "ConfigMap", "metadata": object{"name": name, "namespace": "default"}, "data": object{"marker": "created"}})
	check(t, err)
	args := object{"namespace": "default", "manifest": string(manifest), "dryRun": true}
	preview := call("apply", args).([]any)[0].(object)
	if preview["error"] != nil || preview["comparisonUnavailable"] != nil || preview["before"] != nil ||
		preview["reference"].(object)["name"] != name || preview["object"].(object)["data"].(object)["marker"] != "created" {
		t.Fatal("unexpected apply preview")
	}
	verify(t, call, "")
	args["dryRun"] = false
	args["expected"] = object{preview["target"].(string): object{"exists": false, "uid": "", "resourceVersion": ""}}
	write := call("apply", args).([]any)[0].(object)
	if write["error"] != nil || write["object"] == nil {
		t.Fatal("reviewed create failed")
	}
	deletion := verify(t, call, "created")
	deletion["dryRun"] = true
	deletion["expectedResourceVersion"] = deletion["resourceVersion"]
	if call("delete", deletion).(object)["result"] != "Deletion check passed" {
		t.Fatal("unexpected delete preview")
	}
	verify(t, call, "created")
	deletion["dryRun"] = false
	call("delete", deletion)
	verify(t, call, "")
	t.Log("Reviewed ConfigMap create and version-bound delete passed")
}

func chart(t *testing.T, rev int) []byte {
	var buf bytes.Buffer
	gz := gzip.NewWriter(&buf)
	tarball := tar.NewWriter(gz)
	for path, body := range map[string]string{
		"Chart.yaml": fmt.Sprintf("apiVersion: v2\nname: chart\nversion: 0.1.%d\n", rev),
		"templates/demo.yaml": `apiVersion: v1
kind: ConfigMap
metadata:
  name: {{ .Release.Name }}
  namespace: {{ .Release.Namespace }}
data:
  marker: {{ .Values.marker | quote }}
`,
	} {
		check(t, tarball.WriteHeader(&tar.Header{Name: "chart/" + path, Mode: 0600, Size: int64(len(body))}))
		_, err := tarball.Write([]byte(body))
		check(t, err)
	}
	check(t, tarball.Close())
	check(t, gz.Close())
	return buf.Bytes()
}

func testHelm(t *testing.T, call request) {
	helm := func(action string, options object) any {
		t.Helper()
		args := object{"name": name, "namespace": "default", "action": action, "timeoutSeconds": 12}
		maps.Copy(args, options)
		return call("helm", args)
	}
	bind := func(rev int) object {
		t.Helper()
		release := helm("get", nil).(object)
		id := release["reviewedRelease"].(object)
		if release["version"] != float64(rev) || release["name"] != name || release["namespace"] != "default" ||
			id["name"] != fmt.Sprintf("sh.helm.release.v1.%s.v%d", name, rev) || id["uid"].(string) == "" || id["resourceVersion"].(string) == "" {
			t.Fatalf("invalid release identity for revision %d", rev)
		}
		return object{"expectedRevision": rev, "expectedRelease": id}
	}
	history := func(rev int) {
		t.Helper()
		rows := helm("history", nil).([]any)
		if len(rows) != rev {
			t.Fatalf("expected %d history entries", rev)
		}
		for n := 1; n <= rev; n++ {
			if !slices.ContainsFunc(rows, func(v any) bool { return v.(object)["version"] == float64(n) }) {
				t.Fatalf("missing revision %d", n)
			}
		}
	}
	if len(helm("list", nil).([]any)) != 0 {
		t.Fatal("expected an empty release list")
	}
	before := ""
	for i, action := range []string{"install", "upgrade"} {
		marker := []string{"first", "second"}[i]
		raw := chart(t, i+1)
		args := object{"archive": base64.StdEncoding.EncodeToString(raw), "values": "marker: " + marker + "\n", "dryRun": true}
		var identity object
		if i > 0 {
			identity = bind(i)
		}
		review := helm(action, args).(object)
		if review["chartDigest"] != fmt.Sprintf("%x", sha256.Sum256(raw)) || review["reviewedRevision"] != float64(i) ||
			!strings.Contains(review["manifest"].(string), marker) {
			t.Fatalf("unexpected %s preview", action)
		}
		verify(t, call, before)
		if identity != nil {
			if !maps.Equal(review["reviewedRelease"].(object), identity["expectedRelease"].(object)) || !strings.Contains(review["beforeManifest"].(string), before) {
				t.Fatal("release changed during preview")
			}
			maps.Copy(args, identity)
		} else if len(helm("list", nil).([]any)) != 0 {
			t.Fatal("preview installed the chart")
		}
		args["dryRun"] = false
		args["expectedChartDigest"] = review["chartDigest"]
		helm(action, args)
		verify(t, call, marker)
		history(i + 1)
		before = marker
	}
	rollback := bind(2)
	rollback["revision"] = 1
	helm("rollback", rollback)
	verify(t, call, "first")
	history(3)
	helm("uninstall", bind(3))
	verify(t, call, "")
	if len(helm("list", nil).([]any)) != 0 {
		t.Fatal("release still present")
	}
	t.Log("Local chart previews, reviewed install and upgrade, history, rollback and uninstall passed")
}
