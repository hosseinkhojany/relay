package main

import (
	"bufio"
	"fmt"
	"io"
	"net"
	"os"
	"strings"
	"time"
)

// The phone's in-tunnel status port (/shared/egress-status.md). It says whether
// the phone is forwarding this PC's traffic through a protected path, or has
// stopped forwarding because the path it is required to use is gone. WireGuard
// keeps handshaking either way, so this is the only way the PC can tell.

const (
	egressBlockedLine = "EGRESS-BLOCKED"
	egressOKLine      = "EGRESS-OK"

	egressPollInterval = 5 * time.Second
	egressPollTimeout  = 3 * time.Second
)

// egressReport is one parsed answer from the status port.
type egressReport struct {
	kind    string
	blocked bool
	detail  string
}

// parseEgressStatus reads "egress=<kind> state=<ok|blocked> detail=<token>".
// Unknown keys are ignored so the phone can add fields later. A line without
// egress= or state= is not an answer.
func parseEgressStatus(line string) (egressReport, bool) {
	var report egressReport
	var haveKind, haveState bool
	for _, field := range strings.Fields(strings.TrimSpace(line)) {
		key, value, ok := strings.Cut(field, "=")
		if !ok {
			continue
		}
		switch key {
		case "egress":
			report.kind, haveKind = value, value != ""
		case "state":
			switch value {
			case "blocked":
				report.blocked, haveState = true, true
			case "ok":
				haveState = true
			}
		case "detail":
			report.detail = value
		}
	}
	return report, haveKind && haveState
}

// egressLineFor is what goes on the control channel for a report.
func egressLineFor(report egressReport) string {
	if report.blocked {
		detail := report.detail
		if detail == "" {
			detail = "vpn-required"
		}
		return egressBlockedLine + " " + detail
	}
	return egressOKLine + " " + report.kind
}

// egressWatch remembers the last state so only changes are written.
type egressWatch struct {
	known   bool
	blocked bool
}

// next returns the line to write for a report, or "" when nothing changed.
func (w *egressWatch) next(report egressReport) string {
	if w.known && w.blocked == report.blocked {
		return ""
	}
	w.known, w.blocked = true, report.blocked
	return egressLineFor(report)
}

// queryEgress asks the status port once. An error means "unknown": an older
// phone without the port, or a tunnel that is not passing traffic. It never
// means "blocked".
func queryEgress(address string) (egressReport, error) {
	conn, err := net.DialTimeout("tcp", address, egressPollTimeout)
	if err != nil {
		return egressReport{}, err
	}
	defer conn.Close()
	_ = conn.SetReadDeadline(time.Now().Add(egressPollTimeout))
	line, err := bufio.NewReader(io.LimitReader(conn, 256)).ReadString('\n')
	if err != nil && line == "" {
		return egressReport{}, err
	}
	report, ok := parseEgressStatus(line)
	if !ok {
		return egressReport{}, fmt.Errorf("not a status line: %q", strings.TrimSpace(line))
	}
	return report, nil
}

// pollEgress asks every few seconds until stop closes, and writes a line to the
// channel each time the answer changes.
func pollEgress(address string, channel io.Writer, stop <-chan struct{}) {
	var watch egressWatch
	ticker := time.NewTicker(egressPollInterval)
	defer ticker.Stop()
	for {
		if report, err := queryEgress(address); err == nil {
			if line := watch.next(report); line != "" {
				fmt.Fprintf(os.Stderr, "phone egress: %s\n", line)
				_, _ = io.WriteString(channel, line+"\n")
			}
		}
		select {
		case <-stop:
			return
		case <-ticker.C:
		}
	}
}
