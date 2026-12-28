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

func TestWorkspace(t *testing.T) {
	call := start(t)
	resources := call.do(t, "discover", object{}).(object)["resources"].([]any)
	if !slices.ContainsFunc(resources, func(v any) bool { return v.(object)["resource"] == "configmaps" }) {
		t.Fatal("ConfigMaps missing from discovery")
	}
	t.Logf("Discovered %d resources", len(resources))
	t.Run("ConfigMap", func(t *testing.T) { testApply(t, call) })
	t.Run("OwnershipAndStaleReviews", func(t *testing.T) { testResources(t, call) })
	t.Run("Helm", func(t *testing.T) { testHelm(t, call) })
	t.Run("Watch", func(t *testing.T) { testWatch(t, call) })
}

// Read back from Kubernetes directly instead of trusting the write response.
func verify(t *testing.T, call *engineClient, name, want string) object {
	t.Helper()
	target := object{"group": "", "version": "v1", "resource": "configmaps", "namespace": "default"}
	list := call.do(t, "list", target).(object)["items"].([]any)
	present := slices.ContainsFunc(list, func(v any) bool { return v.(object)["metadata"].(object)["name"] == name })
	if present != (want != "") {
		t.Fatalf("unexpected ConfigMap presence, expected marker %q", want)
	}
	if !present {
		call.checkConfigMap(t, name, want, nil)
		return nil
	}
	target["name"] = name
	current := call.do(t, "get", target).(object)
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
	call.checkConfigMap(t, name, want, target)
	return target
}

func testApply(t *testing.T, call *engineClient) {
	const name = "boostssh-manifest"
	verify(t, call, name, "")
	manifest, err := json.Marshal(object{"apiVersion": "v1", "kind": "ConfigMap", "metadata": object{"name": name, "namespace": "default"}, "data": object{"marker": "created"}})
	check(t, err)
	args := object{"namespace": "default", "manifest": string(manifest), "dryRun": true}
	preview := call.do(t, "apply", args).([]any)[0].(object)
	if preview["error"] != nil || preview["comparisonUnavailable"] != nil || preview["before"] != nil ||
		preview["reference"].(object)["name"] != name || preview["object"].(object)["data"].(object)["marker"] != "created" {
		t.Fatal("unexpected apply preview")
	}
	verify(t, call, name, "")
	args["dryRun"] = false
	args["expected"] = object{preview["target"].(string): object{"exists": false, "uid": "", "resourceVersion": ""}}
	write := call.do(t, "apply", args).([]any)[0].(object)
	if write["error"] != nil || write["object"] == nil {
		t.Fatal("reviewed create failed")
	}
	deletion := verify(t, call, name, "created")
	deletion["dryRun"] = true
	deletion["expectedResourceVersion"] = deletion["resourceVersion"]
	if call.do(t, "delete", deletion).(object)["result"] != "Deletion check passed" {
		t.Fatal("unexpected delete preview")
	}
	verify(t, call, name, "created")
	deletion["dryRun"] = false
	call.do(t, "delete", deletion)
	verify(t, call, name, "")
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

func testHelm(t *testing.T, call *engineClient) {
	const name = "boostssh-integration"
	optionsFor := func(action string, options object) object {
		args := object{"name": name, "namespace": "default", "action": action, "timeoutSeconds": 12}
		maps.Copy(args, options)
		return args
	}
	helm := func(action string, options object) any {
		t.Helper()
		return call.do(t, "helm", optionsFor(action, options))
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
	// An error alone is insufficient. A failed Helm operation can leave a
	// partial resource update, a new revision or a modified release record.
	rejectChange := func(action string, options object, rev int, marker string) {
		t.Helper()
		resource := verify(t, call, name, marker)
		var release object
		if rev > 0 {
			release = bind(rev)["expectedRelease"].(object)
		}
		call.reject(t, "helm", optionsFor(action, options))
		if !maps.Equal(resource, verify(t, call, name, marker)) {
			t.Fatalf("rejected %s modified the ConfigMap", action)
		}
		if rev == 0 {
			if len(helm("list", nil).([]any)) != 0 {
				t.Fatal("rejected install left a release")
			}
			return
		}
		history(rev)
		if !maps.Equal(release, bind(rev)["expectedRelease"].(object)) {
			t.Fatalf("rejected %s modified the release", action)
		}
	}
	if len(helm("list", nil).([]any)) != 0 {
		t.Fatal("expected an empty release list")
	}
	before := ""
	var first object
	for i, action := range []string{"install", "upgrade"} {
		marker := []string{"first", "second"}[i]
		raw := chart(t, i+1)
		args := object{"archive": base64.StdEncoding.EncodeToString(raw), "values": "marker: " + marker + "\n", "dryRun": true}
		var identity object
		if i > 0 {
			identity = bind(i)
			first = identity
		}
		review := helm(action, args).(object)
		if review["chartDigest"] != fmt.Sprintf("%x", sha256.Sum256(raw)) || review["reviewedRevision"] != float64(i) ||
			!strings.Contains(review["manifest"].(string), marker) {
			t.Fatalf("unexpected %s preview", action)
		}
		verify(t, call, name, before)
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
		// Swap in a different, valid chart after review. Keep the real digest
		// so this reaches the engine's byte check, not just input validation.
		changed := maps.Clone(args)
		changed["archive"] = base64.StdEncoding.EncodeToString(chart(t, i+10))
		rejectChange(action, changed, i, before)
		helm(action, args)
		verify(t, call, name, marker)
		history(i + 1)
		before = marker
	}
	// The original review must no longer authorize uninstall after upgrade.
	rejectChange("uninstall", first, 2, "second")
	rollback := bind(2)
	rollback["revision"] = 1
	// Even at the right revision, both identity fields must match the review.
	for _, field := range []string{"uid", "resourceVersion"} {
		stale := maps.Clone(rollback)
		id := maps.Clone(rollback["expectedRelease"].(object))
		id[field] = first["expectedRelease"].(object)[field]
		stale["expectedRelease"] = id
		rejectChange("rollback", stale, 2, "second")
	}
	helm("rollback", rollback)
	verify(t, call, name, "first")
	history(3)
	helm("uninstall", bind(3))
	verify(t, call, name, "")
	if len(helm("list", nil).([]any)) != 0 {
		t.Fatal("release still present")
	}
	t.Log("Changed charts, stale revisions and stale release identities were rejected without modifying the cluster")
	t.Log("Local chart previews, reviewed install and upgrade, history, rollback and uninstall passed")
}
