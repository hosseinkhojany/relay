package main

import (
	"bytes"
	"net"
	"strings"
	"sync"
	"testing"
	"time"
)

func TestParsesThePhonesStatusLine(t *testing.T) {
	cases := []struct {
		line    string
		ok      bool
		blocked bool
		kind    string
		detail  string
	}{
		{"egress=vpn state=ok detail=vpn-network\n", true, false, "vpn", "vpn-network"},
		{"egress=blocked state=blocked detail=vpn-required", true, true, "blocked", "vpn-required"},
		{"egress=direct state=ok detail=default-route extra=ignored", true, false, "direct", "default-route"},
		{"state=ok", false, false, "", ""},
		{"egress=vpn", false, false, "", ""},
		{"egress=vpn state=maybe", false, false, "", ""},
		{"", false, false, "", ""},
		{"HTTP/1.1 400 Bad Request", false, false, "", ""},
	}
	for _, c := range cases {
		report, ok := parseEgressStatus(c.line)
		if ok != c.ok {
			t.Errorf("%q: ok = %v, want %v", c.line, ok, c.ok)
			continue
		}
		if !ok {
			continue
		}
		if report.blocked != c.blocked || report.kind != c.kind || report.detail != c.detail {
			t.Errorf("%q: got %+v", c.line, report)
		}
	}
}

func TestOnlyChangesReachTheChannel(t *testing.T) {
	var w egressWatch
	ok := egressReport{kind: "vpn", detail: "vpn-network"}
	blocked := egressReport{kind: "blocked", blocked: true, detail: "vpn-required"}

	steps := []struct {
		report egressReport
		want   string
	}{
		{ok, "EGRESS-OK vpn"},
		{ok, ""},
		{blocked, "EGRESS-BLOCKED vpn-required"},
		{blocked, ""},
		{ok, "EGRESS-OK vpn"},
	}
	for i, s := range steps {
		if got := w.next(s.report); got != s.want {
			t.Fatalf("step %d: %q, want %q", i, got, s.want)
		}
	}
}

func TestPollEgressReportsABlockedPhone(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	go func() {
		for {
			c, err := listener.Accept()
			if err != nil {
				return
			}
			_, _ = c.Write([]byte("egress=blocked state=blocked detail=vpn-required\n"))
			c.Close()
		}
	}()

	var out syncBuffer
	stop := make(chan struct{})
	done := make(chan struct{})
	go func() {
		pollEgress(listener.Addr().String(), &out, stop)
		close(done)
	}()
	deadline := time.Now().Add(3 * time.Second)
	for time.Now().Before(deadline) && !strings.Contains(out.String(), "EGRESS-BLOCKED") {
		time.Sleep(20 * time.Millisecond)
	}
	close(stop)
	<-done
	if got := out.String(); got != "EGRESS-BLOCKED vpn-required\n" {
		t.Fatalf("channel got %q", got)
	}
}

func TestAnUnreachableStatusPortIsUnknownNotBlocked(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	address := listener.Addr().String()
	listener.Close() // nothing listening: an older phone

	if _, err := queryEgress(address); err == nil {
		t.Fatal("a closed port produced a status")
	}
}

// syncBuffer is a bytes.Buffer safe for one writer and one reader.
type syncBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *syncBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *syncBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}
