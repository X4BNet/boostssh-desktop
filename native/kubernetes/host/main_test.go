// SPDX-License-Identifier: GPL-3.0-or-later

package main

import (
	"bytes"
	"encoding/json"
	"encoding/pem"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

type pipe struct {
	t        *testing.T
	send     *json.Encoder
	received chan response
}

func connect(t *testing.T) *pipe {
	t.Helper()
	in, client := io.Pipe()
	reader, out := io.Pipe()
	ended := make(chan error, 1)
	replies := make(chan response)
	go func() {
		ended <- serve(in, out)
		out.Close()
		in.Close()
	}()
	go func() {
		defer close(replies)
		decoder := json.NewDecoder(reader)
		for {
			var r response
			if decoder.Decode(&r) != nil {
				return
			}
			select {
			case replies <- r:
			case <-t.Context().Done():
				return
			}
		}
	}()
	t.Cleanup(func() {
		client.Close()
		reader.Close()
		select {
		case err := <-ended:
			if err != nil {
				t.Error(err)
			}
		case <-time.After(8 * time.Second):
			t.Error("Worker did not stop")
		}
	})
	return &pipe{t, json.NewEncoder(client), replies}
}

func (p *pipe) write(id, op string, args any) {
	p.t.Helper()
	if args == nil {
		args = map[string]any{}
	}
	if err := p.send.Encode(map[string]any{"id": id, "op": op, "args": args}); err != nil {
		p.t.Fatal(err)
	}
}

func (p *pipe) next(id string) response {
	p.t.Helper()
	select {
	case r, ok := <-p.received:
		if !ok || r.ID != id {
			p.t.Fatalf("Expected %s, got %+v", id, r)
		}
		return r
	case <-time.After(8 * time.Second):
		p.t.Fatalf("No response for %s", id)
		return response{}
	}
}

func (p *pipe) call(id, op string, args any) string {
	p.t.Helper()
	p.write(id, op, args)
	r := p.next(id)
	if r.Error != "" || !json.Valid(r.Result) {
		p.t.Fatalf("%s failed: %+v", op, r)
	}
	return string(r.Result)
}

func TestStatelessAndValidation(t *testing.T) {
	p := connect(t)
	if !strings.Contains(p.call("1", "info", nil), "k8s.io/client-go") {
		t.Fatal("Missing client identity")
	}
	doc := map[string]any{"text": "apiVersion: v1\nkind: Secret\nmetadata:\n  name: sample\nstringData:\n  color: green\n", "mask": true}
	if strings.Contains(p.call("2", "format", doc), "green") {
		t.Fatal("Secret value was not redacted")
	}
	if !strings.Contains(p.call("3", "validate", doc), "Secret") {
		t.Fatal("Validation result missing")
	}
	sample := map[string]any{"text": "apiVersion: v1\nkind: Config\nclusters:\n- name: c\n  cluster:\n    server: https://example.invalid\ncontexts:\n- name: demo\n  context:\n    cluster: c\n"}
	if !strings.Contains(p.call("4", "parse", sample), "example.invalid") {
		t.Fatal("Kubeconfig result missing")
	}
	p.write("5", "list", nil)
	if p.next("5").Error == "" {
		t.Fatal("Accepted a request before opening a session")
	}
	for i, config := range []map[string]string{
		{"server": "http://invalid"},
		{"server": "https://example.invalid", "ca": "invalid"},
		{"server": "https://example.invalid", "dialAddress": "192.0.2.1:444"},
		{"server": "https://example.invalid", "proxy": "http://proxy.invalid"},
	} {
		id := fmt.Sprint(i)
		p.write(id, "open", config)
		if p.next(id).Error == "" {
			t.Fatal("Accepted invalid settings")
		}
	}
}

const pod = `{"apiVersion":"v1","kind":"Pod","metadata":{"name":"demo","uid":"fixture-uid","namespace":"atlas","resourceVersion":"7","annotations":{"private":"omit-me"}},"spec":{"containers":[{"name":"web","image":"example.invalid/demo"}]}}`

func TestOwnershipUsesOnlyMetadataAndKeepsPartialResults(t *testing.T) {
	api := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		switch r.URL.Path {
		case "/api":
			fmt.Fprint(w, `{"kind":"APIVersions","apiVersion":"v1","versions":["v1"]}`)
		case "/apis":
			fmt.Fprint(w, `{"kind":"APIGroupList","apiVersion":"v1","groups":[]}`)
		case "/api/v1":
			fmt.Fprint(w, `{"kind":"APIResourceList","apiVersion":"v1","groupVersion":"v1","resources":[{"name":"secrets","kind":"Secret","namespaced":true,"verbs":["list"]}]}`)
		case "/api/v1/namespaces/atlas/secrets/test":
			if !strings.Contains(r.Header.Get("Accept"), "PartialObjectMetadata") {
				t.Error("Ownership requested a whole Secret")
			}
			fmt.Fprint(w, `{"apiVersion":"meta.k8s.io/v1","kind":"PartialObjectMetadata","metadata":{"uid":"child","name":"test","namespace":"atlas","annotations":{"fixture":"omit-me"},"ownerReferences":[{"apiVersion":"v1","kind":"Pod","name":"parent","uid":"parent-id"}]}}`)
		case "/api/v1/namespaces/atlas/secrets":
			w.WriteHeader(http.StatusForbidden)
			fmt.Fprint(w, `{"kind":"Status","apiVersion":"v1","status":"Failure","message":"denied","code":403}`)
		default:
			t.Errorf("Unexpected API route %s", r.URL.Path)
			http.NotFound(w, r)
		}
	}))
	t.Cleanup(api.Close)
	p := connect(t)
	ca := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: api.Certificate().Raw})
	p.call("a", "open", map[string]string{"server": api.URL, "ca": string(ca)})
	target := map[string]string{"resource": "secrets", "namespace": "atlas", "name": "test", "uid": "child"}
	reply := p.call("b", "relations", target)
	if !strings.Contains(reply, "parent-id") || !strings.Contains(reply, "denied") || strings.Contains(reply, "omit-me") {
		t.Fatalf("Expected owners and a warning, without other metadata: %s", reply)
	}
	target["uid"] = "replaced"
	p.write("c", "relations", target)
	if p.next("c").Error == "" {
		t.Fatal("Relations accepted a replaced object")
	}
}

func TestRoutedSessionLifecycle(t *testing.T) {
	api := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Host != "api.example.invalid:6443" {
			t.Errorf("Unexpected authority %s", r.Host)
		}
		w.Header().Set("Content-Type", "application/json")
		switch r.URL.Path {
		case "/api/v1/namespaces/atlas/pods":
			if r.URL.Query().Get("watch") == "true" {
				if r.Header.Get("Authorization") != "Bearer rotated" {
					t.Error("Token not rotated")
				}
				fmt.Fprintln(w, `{"type":"ADDED","object":`+pod+`}`)
				w.(http.Flusher).Flush()
				<-r.Context().Done()
				return
			}
			if r.Header.Get("Authorization") != "Bearer original" {
				t.Error("Missing fixture token")
			}
			fmt.Fprint(w, `{"apiVersion":"v1","kind":"PodList","metadata":{"resourceVersion":"7"},"items":[`+pod+`]}`)
		case "/api/v1/namespaces/atlas/pods/demo":
			fmt.Fprint(w, pod)
		case "/api/v1/namespaces/atlas/pods/demo/log":
			w.Header().Set("Content-Type", "text/plain")
			fmt.Fprint(w, "healthy\n")
		default:
			t.Errorf("Unexpected API route %s", r.URL.Path)
			http.NotFound(w, r)
		}
	}))
	t.Cleanup(api.Close)
	p := connect(t)
	ca := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: api.Certificate().Raw})
	config := map[string]string{"server": "https://api.example.invalid:6443", "serverName": "127.0.0.1", "token": "original", "ca": string(ca), "dialAddress": api.Listener.Addr().String()}
	p.call("a", "open", config)
	p.write("b", "open", config)
	if p.next("b").Error == "" {
		t.Fatal("Reconfiguration accepted")
	}
	query := map[string]any{"namespace": "atlas", "resource": "pods", "summary": true}
	list := p.call("c", "list", query)
	if !strings.Contains(list, "fixture-uid") || strings.Contains(list, "omit-me") {
		t.Fatal("Unexpected summary", list)
	}
	p.call("d", "token", map[string]string{"token": "rotated"})
	p.write("e", "watch", query)
	if r := p.next("e"); r.Event != "open" {
		t.Fatalf("Expected watch: %+v", r)
	}
	if r := p.next("e"); r.Event != "data" || !bytes.Contains(r.Data, []byte("ADDED")) {
		t.Fatalf("No watch data: %+v", r)
	}
	target := map[string]string{"namespace": "atlas", "pod": "demo", "uid": "fixture-uid", "container": "web"}
	p.write("f", "logs", target)
	if r := p.next("f"); r.Event != "open" {
		t.Fatalf("Expected logs: %+v", r)
	}
	if r := p.next("f"); string(r.Data) != "healthy\n" {
		t.Fatalf("No log data: %+v", r)
	}
	if r := p.next("f"); r.Error != "" || len(r.Result) == 0 {
		t.Fatalf("No log completion: %+v", r)
	}
	target["uid"] = "replaced"
	p.write("g", "logs", target)
	if !strings.Contains(p.next("g").Error, "identity changed") {
		t.Fatal("Replaced pod accepted")
	}
	p.write("e", "cancel", nil)
	if r := p.next("e"); r.Error == "" {
		t.Fatal("Cancelled watch reported success")
	}
}

func TestRejectMalformedOrAmbiguousFrames(t *testing.T) {
	for _, input := range []string{`{"op":"info"}`, `{"`, `{"id":"x","op":"write","data":"!"}`} {
		if serve(strings.NewReader(input), io.Discard) == nil {
			t.Error("Malformed input accepted")
		}
	}
}

func TestHelmWriteGuards(t *testing.T) {
	for _, test := range []struct {
		request string
		valid   bool
	}{
		{`{"action":"list"}`, true},
		{`{"action":"upgrade","dryRun":true}`, true},
		{`{"action":"install","name":"demo","namespace":"atlas"}`, false},
		{`{"action":"install","name":"demo","namespace":"atlas","expectedChartDigest":"` + strings.Repeat("a", 64) + `"}`, true},
		{`{"action":"upgrade","name":"demo","namespace":"atlas","expectedChartDigest":"` + strings.Repeat("a", 64) + `"}`, false},
		{`{"action":"uninstall","name":"demo","namespace":"atlas","expectedRevision":1,"expectedRelease":{"name":"sh.helm.release.v1.demo.v1","uid":"a","resourceVersion":"1"}}`, true},
		{`{"action":"rollback","name":"demo","namespace":"atlas","revision":1,"expectedRevision":2,"expectedRelease":{"name":"sh.helm.release.v1.demo.v1","uid":"a","resourceVersion":"1"}}`, false},
	} {
		if (reviewedHelm([]byte(test.request)) == nil) != test.valid {
			t.Error(test.request)
		}
	}
}
