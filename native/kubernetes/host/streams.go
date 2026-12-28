// SPDX-License-Identifier: GPL-3.0-or-later

package main

import (
	"context"
	"errors"
	"io"
	"time"

	kube "github.com/X4BNet/android-boostssh-kubernetes/engine"
)

// A small queue decouples the input pipe from normal network latency.
// Never drop bytes or treat an interrupted upload as a successful EOF.
func (op *operation) control(r request) {
	if op.input == nil || len(r.Data) > maxChunk {
		op.stop()
		return
	}
	r.Args = nil
	select {
	case op.input <- r:
	case <-op.Done():
	case <-time.After(15 * time.Second):
		op.stop()
	}
}

func (op *operation) sendInput(st *kube.Stream, done <-chan struct{}) {
	for {
		select {
		case <-done:
			return
		case <-op.Done():
			return
		case input := <-op.input:
			if op.Err() != nil {
				return
			}
			switch input.Op {
			case "write":
				n, err := st.Write(input.Data)
				if err != nil || n != len(input.Data) {
					op.stop()
					return
				}
			case "resize":
				st.Resize(input.Columns, input.Rows)
			case "eof":
				st.SendEOF()
				return
			}
		}
	}
}

func (h *host) stream(op *operation, id string, st *kube.Stream) error {
	if op.Err() != nil {
		return op.Err()
	}
	unbind := context.AfterFunc(op, st.Close)
	defer unbind()
	if err := h.send(response{ID: id, Event: "open"}); err != nil {
		return err
	}
	if op.input != nil {
		done := make(chan struct{})
		defer close(done)
		go op.sendInput(st, done)
	}
	for {
		data, err := st.Read(32 << 10)
		if op.Err() != nil {
			return op.Err()
		}
		if errors.Is(err, io.EOF) {
			return nil
		}
		if err != nil {
			return err
		}
		if err = h.send(response{ID: id, Event: "data", Data: data}); err != nil {
			return err
		}
	}
}

func (h *host) forward(op *operation, id string, f *kube.Forward) error {
	if op.Err() != nil {
		return op.Err()
	}
	if err := h.send(response{ID: id, Event: "open", Port: f.Port()}); err != nil {
		return err
	}
	// The portable Android binding exposes State rather than a Done channel.
	poll := time.NewTicker(time.Second)
	defer poll.Stop()
	for {
		select {
		case <-op.Done():
			return op.Err()
		case <-poll.C:
			switch f.State() {
			case "Failed":
				return errors.New(f.Error())
			case "Stopped":
				return nil
			}
		}
	}
}
