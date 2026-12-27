package integration

import (
	"encoding/json"
	"maps"
	"reflect"
	"testing"
)

// Exercise the same review and metadata paths as the desktop without depending
// on a scheduler, a garbage collector or any workload controller.
func testResources(t *testing.T, call *engineClient) {
	const parent = "boostssh-owner"
	const child = "boostssh-dependent"

	preview := func(name, marker string, owner object) object {
		t.Helper()
		meta := object{"name": name, "namespace": "default"}
		if owner != nil {
			meta["ownerReferences"] = []object{owner}
		}
		document := object{"apiVersion": "v1", "kind": "ConfigMap", "metadata": meta}
		if marker != "" {
			document["data"] = object{"marker": marker}
		}
		manifest, err := json.Marshal(document)
		check(t, err)
		args := object{"manifest": string(manifest), "namespace": "default", "dryRun": true}
		row := call.do(t, "apply", args).([]any)[0].(object)
		if row["error"] != nil || row["comparisonUnavailable"] != nil || row["object"] == nil {
			t.Fatalf("could not preview %s", name)
		}
		expect := object{"exists": false}
		if before, ok := row["before"].(object); ok {
			old := before["metadata"].(object)
			expect = object{"exists": true, "uid": old["uid"], "resourceVersion": old["resourceVersion"]}
		}
		args["dryRun"] = false
		args["expected"] = object{row["target"].(string): expect}
		return args
	}
	read := func(name, marker string) object {
		t.Helper()
		target := object{"version": "v1", "resource": "configmaps", "namespace": "default", "name": name}
		current := call.do(t, "get", target).(object)
		data, _ := current["data"].(object)
		if (marker == "" && len(data) != 0) || (marker != "" && data["marker"] != marker) {
			t.Fatalf("%s does not contain the expected marker", name)
		}
		meta := current["metadata"].(object)
		target["uid"] = meta["uid"].(string)
		target["resourceVersion"] = meta["resourceVersion"].(string)
		call.checkConfigMap(t, name, marker, target)
		return target
	}
	apply := func(name, marker string, owner object) object {
		t.Helper()
		row := call.do(t, "apply", preview(name, marker, owner)).([]any)[0].(object)
		if row["error"] != nil || row["object"] == nil {
			t.Fatalf("could not apply reviewed %s", name)
		}
		return read(name, marker)
	}
	reviewDelete := func(target object) object {
		t.Helper()
		args := maps.Clone(target)
		args["dryRun"] = true
		args["expectedResourceVersion"] = target["resourceVersion"]
		if call.do(t, "delete", args).(object)["result"] != "Deletion check passed" {
			t.Fatal("expected a successful deletion preview")
		}
		args["dryRun"] = false
		return args
	}

	// Let server-side apply take ownership of the marker on the first edit,
	// so the initial Create manager cannot cause a field-ownership conflict.
	original := apply(parent, "", nil)
	ref := object{"apiVersion": "v1", "kind": "ConfigMap", "name": parent, "uid": original["uid"]}
	dependent := apply(child, "child-data", ref)
	down := call.do(t, "relations", original).(object)
	up := call.do(t, "relations", dependent).(object)
	// The graph must carry identity in both directions, without object contents.
	want := object{"group": "", "version": "v1", "kind": "ConfigMap", "resource": "configmaps",
		"namespace": "default", "name": child, "uid": dependent["uid"]}
	if !reflect.DeepEqual(down["items"], []any{want}) || !reflect.DeepEqual(up["owners"], []any{ref}) {
		t.Fatal("ownership edges did not match the two live ConfigMaps")
	}

	// Another review commits while the first edit and deletion are awaiting approval.
	oldEdit := preview(parent, "intended", nil)
	oldDelete := reviewDelete(original)
	changed := apply(parent, "concurrent", nil)
	if changed["uid"] != original["uid"] || changed["resourceVersion"] == original["resourceVersion"] {
		t.Fatal("expected a new version of the same ConfigMap")
	}
	stale := call.do(t, "apply", oldEdit).([]any)[0].(object)
	if stale["stale"] != true || stale["error"] == nil || stale["object"] != nil {
		t.Fatal("an obsolete apply review must be rejected")
	}
	call.reject(t, "delete", oldDelete)
	if !maps.Equal(read(parent, "concurrent"), changed) {
		t.Fatal("a stale review wrote to Kubernetes")
	}
	fresh := apply(parent, "intended", nil)

	// Remove children explicitly. envtest does not run garbage collection.
	call.do(t, "delete", reviewDelete(dependent))
	call.do(t, "delete", reviewDelete(fresh))
	call.reject(t, "get", dependent)
	call.reject(t, "get", fresh)
	replacement := apply(parent, "replacement", nil)
	if replacement["uid"] == original["uid"] {
		t.Fatal("replacement must have a new UID")
	}
	call.reject(t, "relations", original)
	call.do(t, "delete", reviewDelete(replacement))
	call.reject(t, "get", replacement)
	call.checkConfigMap(t, parent, "", nil)
	call.checkConfigMap(t, child, "", nil)
}
