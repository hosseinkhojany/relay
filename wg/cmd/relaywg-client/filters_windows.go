package main

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/sys/windows"
	"golang.zx2c4.com/wireguard/windows/tunnel/winipcfg"
)

// interceptingFilters are NDIS lightweight filters, installed by other VPN
// clients, that capture packets on every adapter they bind to. Bound to
// Relay's adapter they swallow the tunnel's traffic: the handshake (which
// does not cross the adapter) succeeds, the app says Connected, and nothing
// inside the tunnel is ever answered.
//
// Found on a real PC: WireSock VPN Client's filter. Unbinding it from Relay's
// adapter, and from nothing else, made the tunnel work at once. Windows Packet
// Filter (WinpkFilter), which WireSock is built on, ships the same kind of
// filter under its own ID.
var interceptingFilters = []string{
	"nt_ndiswgc", // WireSock VPN Client Filter
	"nt_ndisrd",  // Windows Packet Filter (WinpkFilter)
}

// unbindInterceptingFilters removes [interceptingFilters] from this adapter
// only. Every connect creates a new adapter, which Windows binds every filter
// to again, so this runs on each start. Other adapters keep their bindings:
// the other VPN client still works on the PC's own network.
//
// Best effort. A failure is logged and the tunnel still comes up, because the
// filter may not be installed, or may not misbehave.
func unbindInterceptingFilters(luid winipcfg.LUID) {
	row, err := luid.Interface()
	if err != nil {
		fmt.Fprintf(os.Stderr, "packet filters: could not read the adapter's name: %v\n", err)
		return
	}
	alias := row.Alias()
	if alias == "" {
		return
	}
	shell, err := systemPowerShell()
	if err != nil {
		fmt.Fprintf(os.Stderr, "packet filters: %v\n", err)
		return
	}

	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, shell,
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
		"-Command", filterUnbindScript(alias, interceptingFilters))
	cmd.SysProcAttr = &windows.SysProcAttr{HideWindow: true}
	out, err := cmd.CombinedOutput()
	if err != nil {
		fmt.Fprintf(os.Stderr, "packet filters: unbinding failed: %v %s\n", err, strings.TrimSpace(string(out)))
		return
	}
	for _, line := range strings.Split(string(out), "\n") {
		if id := strings.TrimSpace(line); id != "" {
			fmt.Fprintf(os.Stderr, "packet filters: unbound %s from %q\n", id, alias)
		}
	}
}

// systemPowerShell is the absolute path of Windows PowerShell. Never looked up
// on PATH: this process is elevated.
func systemPowerShell() (string, error) {
	system, err := windows.GetSystemDirectory()
	if err != nil {
		return "", fmt.Errorf("could not find the system directory: %w", err)
	}
	path := filepath.Join(system, "WindowsPowerShell", "v1.0", "powershell.exe")
	if _, err := os.Stat(path); err != nil {
		return "", fmt.Errorf("Windows PowerShell not found at %s", path)
	}
	return path, nil
}

// filterUnbindScript disables the listed bindings on one adapter and prints
// the component ID of each one it disabled.
func filterUnbindScript(alias string, ids []string) string {
	quoted := make([]string, 0, len(ids))
	for _, id := range ids {
		quoted = append(quoted, psQuote(id))
	}
	name := psQuote(alias)
	// A filter that is not installed is the usual case and not an error, so
	// the lookup is silent; a disable that fails is, and exits non-zero.
	return "$ids = @(" + strings.Join(quoted, ",") + "); " +
		"$found = @(Get-NetAdapterBinding -Name " + name + " -ErrorAction SilentlyContinue | " +
		"Where-Object { $_.Enabled -and ($ids -contains $_.ComponentID) }); " +
		"foreach ($b in $found) { Disable-NetAdapterBinding -Name " + name + " -ComponentID $b.ComponentID -ErrorAction Stop; $b.ComponentID }; " +
		"exit 0"
}

// psQuote makes a PowerShell single-quoted string literal.
func psQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", "''") + "'"
}
