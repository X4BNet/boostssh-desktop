// SPDX-License-Identifier: GPL-3.0-or-later

// Command boostssh-kube-engine connects one broker-owned pipe pair to one
// instance of the same Kubernetes engine as the Android application.
package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/netip"
	"os"
	"sync"
	"time"

	kube "github.com/X4BNet/android-boostssh-kubernetes/engine"
)

const (
	maxOperations = 32
	maxMessage    = 32 << 20
	maxChunk      = 64 << 10
)

type request struct {
	ID      string          `json:"id"`
	Op      string          `json:"op"`
	Args    json.RawMessage `json:"args"`
	Data    []byte          `json:"data"`
	Columns int             `json:"columns"`
	Rows    int             `json:"rows"`
}

type response struct {
	ID     string          `json:"id"`
	Event  string          `json:"event,omitempty"`
	Port   int             `json:"port,omitempty"`
	Data   []byte          `json:"data,omitempty"`
	Result json.RawMessage `json:"result,omitempty"`
	Error  string          `json:"error,omitempty"`
}

type host struct {
	session *kube.Session
	mu      sync.Mutex
	active  map[string]*operation
	out     sync.Mutex
	enc     *json.Encoder
	wait    sync.WaitGroup
}

type operation struct {
	context.Context
	stop  context.CancelFunc
	input chan request
}

func (h *host) send(reply response) error {
	h.out.Lock()
	defer h.out.Unlock()
	return h.enc.Encode(reply)
}

func (h *host) complete(id string, payload []byte, err error) error {
	if err != nil {
		message := err.Error()
		if len(message) > 4096 {
			message = message[:4096]
		}
		if message == "" {
			message = "Kubernetes operation failed"
		}
		return h.send(response{ID: id, Error: message})
	}
	if len(payload) > maxMessage {
		return h.complete(id, nil, errors.New("Response too large. Narrow the selection."))
	}
	if len(payload) == 0 {
		payload = []byte("true")
	}
	if !json.Valid(payload) {
		return h.complete(id, nil, errors.New("Invalid engine response"))
	}
	return h.send(response{ID: id, Result: payload})
}

func (h *host) open(raw json.RawMessage) error {
	if h.session != nil {
		return errors.New("This worker already has a connection")
	}
	var config struct {
		DialAddress string
		Proxy       string
	}
	if json.Unmarshal(raw, &config) != nil || config.Proxy != "" {
		return errors.New("Invalid connection settings")
	}
	if config.DialAddress != "" {
		addr, e := netip.ParseAddrPort(config.DialAddress)
		if e != nil || !addr.Addr().IsLoopback() || addr.Port() == 0 {
			return errors.New("Expected a private loopback forward")
		}
	}
	session, err := kube.Open(raw)
	if err == nil {
		h.session = session
	}
	return err
}

func stateless(r request) ([]byte, error) {
	var a struct {
		Text string
		Mask bool
	}
	if err := json.Unmarshal(r.Args, &a); err != nil {
		return nil, errors.New("Invalid document")
	}
	switch r.Op {
	case "parse":
		return kube.ParseKubeconfig([]byte(a.Text))
	case "validate":
		return kube.ValidateManifest([]byte(a.Text))
	default:
		data, err := kube.FormatManifest([]byte(a.Text), a.Mask)
		if err != nil {
			return nil, err
		}
		return json.Marshal(string(data))
	}
}

// One reader owns admission, so Prepare happens before a following cancel
// can race an operation that has not yet started on its goroutine.
func (h *host) dispatch(r request) error {
	if r.ID == "" || len(r.ID) > 128 {
		return errors.New("Missing or oversized request ID")
	}
	h.mu.Lock()
	active, busy := h.active[r.ID], len(h.active) >= maxOperations
	h.mu.Unlock()
	switch r.Op {
	case "cancel", "write", "resize", "eof":
		if active != nil {
			if r.Op == "cancel" {
				active.stop()
				h.session.Cancel(r.ID)
			} else {
				active.control(r)
			}
		}
		return nil
	}
	// Two simultaneous requests with one ID cannot be disambiguated. End
	// the transport instead of completing the wrong write operation.
	if active != nil {
		return errors.New("Duplicate request ID")
	}
	if len(r.Args) == 0 {
		r.Args = json.RawMessage("{}")
	}
	switch r.Op {
	case "open":
		defer clear(r.Args)
		return h.complete(r.ID, nil, h.open(r.Args))
	case "info":
		data, err := kube.EngineInfo()
		return h.complete(r.ID, []byte(data), err)
	case "parse", "validate", "format":
		defer clear(r.Args)
		data, err := stateless(r)
		return h.complete(r.ID, data, err)
	}
	if h.session == nil {
		return h.complete(r.ID, nil, errors.New("Open a connection first"))
	}
	if r.Op == "token" {
		defer clear(r.Args)
		var a struct{ Token string }
		if json.Unmarshal(r.Args, &a) != nil || a.Token == "" {
			return h.complete(r.ID, nil, errors.New("Missing access token"))
		}
		h.session.SetToken(a.Token)
		return h.complete(r.ID, nil, nil)
	}
	if busy {
		return h.complete(r.ID, nil, errors.New("Too many active cluster operations"))
	}
	if err := h.session.Prepare(r.ID); err != nil {
		return h.complete(r.ID, nil, err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	op := &operation{Context: ctx, stop: cancel}
	if r.Op == "exec" || r.Op == "upload" {
		op.input = make(chan request, 4)
	}
	h.mu.Lock()
	h.active[r.ID] = op
	h.mu.Unlock()
	h.wait.Add(1)
	go func() {
		defer h.wait.Done()
		defer clear(r.Args)
		data, err := h.run(op, r)
		h.session.Discard(r.ID)
		cancel()
		h.mu.Lock()
		delete(h.active, r.ID)
		h.mu.Unlock()
		h.complete(r.ID, data, err)
	}()
	return nil
}

func (h *host) run(op *operation, r request) ([]byte, error) {
	if err := op.Err(); err != nil {
		return nil, err
	}
	session := h.session
	var stream *kube.Stream
	var err error
	switch r.Op {
	case "exec":
		stream, err = session.ExecOperation(r.ID, r.Args)
	case "logs":
		stream, err = session.LogsOperation(r.ID, r.Args)
	case "watch":
		stream, err = session.WatchOperation(r.ID, r.Args)
	case "upload":
		stream, err = session.Upload(r.Args)
	case "download":
		stream, err = session.Download(r.Args)
	case "forward":
		f, e := session.ForwardOperation(r.ID, r.Args)
		if e != nil {
			return nil, e
		}
		defer f.Close()
		return nil, h.forward(op, r.ID, f)
	case "debug":
		return session.Debug(r.ID, r.Args)
	case "helm":
		return helm(session, r)
	default:
		return session.Call(r.ID, r.Op, r.Args)
	}
	if err != nil {
		return nil, err
	}
	defer stream.Close()
	return nil, h.stream(op, r.ID, stream)
}

// The engine's Helm cache is a host-side directory. Never accept a path
// from a UI action, even if that action was already validated by the broker.
func helm(session *kube.Session, r request) ([]byte, error) {
	var args map[string]json.RawMessage
	if json.Unmarshal(r.Args, &args) != nil || args == nil {
		return nil, errors.New("Invalid Helm request")
	}
	for key := range args {
		if bytes.EqualFold([]byte(key), []byte("cacheDirectory")) {
			delete(args, key)
		}
	}
	cache, err := os.MkdirTemp("", "boostssh-chart-*")
	if err != nil {
		return nil, errors.New("Unable to create private chart cache")
	}
	defer os.RemoveAll(cache)
	args["cacheDirectory"], _ = json.Marshal(cache)
	raw, err := json.Marshal(args)
	if err != nil {
		return nil, err
	}
	defer clear(raw)
	if err := reviewedHelm(raw); err != nil {
		return nil, err
	}
	return session.Call(r.ID, r.Op, raw)
}

// The upstream binding retains compatibility with older Android versions
// which omitted review fields. The desktop host always requires them.
func reviewedHelm(data []byte) error {
	var fields struct {
		Action, Name, Namespace, ExpectedChartDigest string
		DryRun                                       bool
		ExpectedRevision, Revision                   int
		ExpectedRelease                              struct{ Name, UID, ResourceVersion string }
	}
	if json.Unmarshal(data, &fields) != nil {
		return errors.New("Invalid Helm options")
	}
	if fields.DryRun || fields.Action == "list" || fields.Action == "get" || fields.Action == "history" {
		return nil
	}
	if fields.Name == "" || fields.Namespace == "" {
		return errors.New("Select a release and namespace")
	}
	if fields.Action == "install" || fields.Action == "upgrade" {
		digest, err := hex.DecodeString(fields.ExpectedChartDigest)
		if err != nil || len(digest) != 32 {
			return errors.New("Preview this chart before applying changes")
		}
		if fields.Action == "install" {
			return nil
		}
	}
	if fields.Action == "rollback" && fields.Revision < 1 {
		return errors.New("Select a positive release revision")
	}
	id := fields.ExpectedRelease
	name := fmt.Sprintf("sh.helm.release.v1.%s.v%d", fields.Name, fields.ExpectedRevision)
	if fields.ExpectedRevision < 1 || id.Name != name || id.UID == "" || id.ResourceVersion == "" {
		return errors.New("Review the current release before changing it")
	}
	return nil
}

func (h *host) close() {
	h.mu.Lock()
	for _, op := range h.active {
		op.stop()
	}
	h.mu.Unlock()
	if h.session != nil {
		h.session.Close()
	}
	// Bound shutdown if a remote operation or a stalled reader is stuck.
	done := make(chan struct{})
	go func() { h.wait.Wait(); close(done) }()
	select {
	case <-done:
	case <-time.After(5 * time.Second):
	}
}

func serve(input io.Reader, output io.Writer) error {
	h := &host{active: make(map[string]*operation), enc: json.NewEncoder(output)}
	h.enc.SetEscapeHTML(false)
	defer h.close()
	scanner := bufio.NewScanner(input)
	scanner.Buffer(make([]byte, 64<<10), maxMessage)
	for scanner.Scan() {
		var r request
		line := scanner.Bytes()
		err := json.Unmarshal(line, &r)
		clear(line)
		if err != nil {
			return errors.New("Invalid request")
		}
		if err = h.dispatch(r); err != nil {
			return err
		}
	}
	return scanner.Err()
}

func main() {
	if len(os.Args) != 1 || serve(os.Stdin, os.Stdout) != nil {
		fmt.Fprintln(os.Stderr, "Kubernetes control channel closed unexpectedly")
		os.Exit(1)
	}
}
