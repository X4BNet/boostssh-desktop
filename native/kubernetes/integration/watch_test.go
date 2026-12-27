package integration

import (
	"bytes"
	"encoding/json"
	"testing"
)

// Drive changes through kubectl and consume the stream through the packaged
// engine. The first write deliberately happens in the list-to-watch gap.
func testWatch(t *testing.T, client *engineClient) {
	const name = "boostssh-watch"
	args := object{"version": "v1", "resource": "configmaps", "namespace": "default", "fieldSelector": "metadata.name=" + name}
	list := client.do(t, "list", args).(object)
	version := list["metadata"].(object)["resourceVersion"].(string)
	if version == "" || version == "0" || len(list["items"].([]any)) != 0 {
		t.Fatal("expected an empty, versioned ConfigMap list")
	}
	client.kubectl(t, "create", "configmap", name, "--from-literal=marker=first")
	args["resourceVersion"] = version
	id := client.send(t, "watch", args)
	if frame := client.read(t, id); frame.Event != "open" || frame.Error != "" {
		t.Fatal("could not open ConfigMap watch")
	}

	// The host chunks bytes independently of the watch's newline-delimited events.
	var pending []byte
	var uid string
	next := func(kind, marker string) {
		t.Helper()
		for {
			line, rest, found := bytes.Cut(pending, []byte{'\n'})
			if !found {
				frame := client.read(t, id)
				if frame.Event != "data" || len(frame.Data) == 0 || len(pending)+len(frame.Data) > 1<<20 {
					t.Fatalf("invalid watch stream while waiting for %s", kind)
				}
				pending = append(pending, frame.Data...)
				continue
			}
			pending = rest
			var event struct {
				Type   string
				Object struct {
					Metadata struct{ Name, UID string }
					Data     map[string]string
				}
			}
			check(t, json.Unmarshal(line, &event))
			if event.Type == "BOOKMARK" {
				continue
			}
			meta := event.Object.Metadata
			if event.Type != kind || meta.Name != name || meta.UID == "" || (uid != "" && uid != meta.UID) ||
				event.Object.Data["marker"] != marker {
				t.Fatalf("unexpected %s event or identity", kind)
			}
			uid = meta.UID
			return
		}
	}
	next("ADDED", "first")
	client.kubectl(t, "patch", "configmap", name, "--type=merge", "-p", `{"data":{"marker":"second"}}`)
	next("MODIFIED", "second")
	client.kubectl(t, "delete", "configmap", name)
	next("DELETED", "second")
	check(t, client.enc.Encode(object{"id": id, "op": "cancel"}))
	for {
		frame := client.read(t, id)
		if frame.Event == "data" {
			continue // An already queued bookmark can precede cancellation.
		}
		if frame.Event != "" || frame.Error == "" || frame.Result != nil {
			t.Fatal("expected the live watch to acknowledge cancellation")
		}
		break
	}
	delete(args, "resourceVersion")
	if len(client.do(t, "list", args).(object)["items"].([]any)) != 0 {
		t.Fatal("watch cancellation did not leave a usable session and an empty list")
	}
}
