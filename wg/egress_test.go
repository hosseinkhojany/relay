package relaywg

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"net/netip"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"golang.zx2c4.com/wireguard/tun/netstack"
)

// The fail-closed upstreams and the status port (/shared/egress-status.md).

func TestTheBlockSpecIsTheBlockedUpstream(t *testing.T) {
	out, err := newUpstream(UpstreamBlockSpec)
	if err != nil {
		t.Fatalf("newUpstream(%q): %v", UpstreamBlockSpec, err)
	}
	if _, ok := out.(blocked); !ok {
		t.Fatalf("newUpstream(%q) = %T, want blocked", UpstreamBlockSpec, out)
	}
}

func TestAVpnSpecWithoutAHandleIsRefused(t *testing.T) {
	for _, spec := range []string{"vpn:", "vpn:0", "vpn:abc", "vpn:12x"} {
		if _, err := newUpstream(spec); err == nil {
			t.Errorf("newUpstream(%q) accepted a spec with no usable handle", spec)
		}
	}
}

func TestABlockedTunRefusesEveryDial(t *testing.T) {
	d, err := newNetTun(mtu)
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()
	d.setUpstream(blocked{})

	for _, network := range []string{"tcp", "udp"} {
		conn, err := d.dial(network, "192.0.2.1:443")
		if conn != nil {
			conn.Close()
		}
		if !errors.Is(err, errEgressBlocked) {
			t.Errorf("dial %s on a blocked tun: err = %v, want errEgressBlocked", network, err)
		}
	}
}

func TestBlockingClosesTheFlowsThatAreAlreadyOpen(t *testing.T) {
	d, err := newNetTun(mtu)
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()

	var closed atomic.Int32
	for i := 0; i < 3; i++ {
		entry := d.flows.start("tcp", "10.13.37.2", fmt.Sprintf("192.0.2.%d:443", i+1))
		entry.setCloser(func() { closed.Add(1) })
	}
	// A flow with no closer yet (still being set up) must not trip it.
	d.flows.start("udp", "10.13.37.2", "192.0.2.9:53")

	d.setUpstream(direct{})
	if got := closed.Load(); got != 0 {
		t.Fatalf("switching to direct closed %d flows; only blocking may", got)
	}
	d.setUpstream(blocked{})
	if got := closed.Load(); got != 3 {
		t.Fatalf("blocking closed %d flows, want 3", got)
	}
}

func TestTheStatusLineNamesEachUpstream(t *testing.T) {
	d, err := newNetTun(mtu)
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()

	cases := []struct {
		out  upstream
		want string
	}{
		{direct{}, "egress=direct state=ok detail=default-route\n"},
		{socks5{address: "127.0.0.1:1080"}, "egress=socks5 state=ok detail=proxy\n"},
		{pinned{network: 42}, "egress=vpn state=ok detail=vpn-network\n"},
		{blocked{}, "egress=blocked state=blocked detail=vpn-required\n"},
	}
	for _, c := range cases {
		d.setUpstream(c.out)
		if got := d.egressStatusLine(); got != c.want {
			t.Errorf("%T: status line %q, want %q", c.out, got, c.want)
		}
	}
}

func TestTheIcmpRelayIsOnlyForTheDirectRoute(t *testing.T) {
	d, err := newNetTun(mtu)
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()
	e := &Endpoint{tun: d}

	for _, out := range []upstream{blocked{}, pinned{network: 7}, socks5{address: "127.0.0.1:1080"}} {
		d.setUpstream(out)
		if e.EnableICMPRelay(true) {
			t.Errorf("ICMP relay came on with a %T upstream", out)
		}
		if d.icmp.active() {
			t.Errorf("ICMP relay is active with a %T upstream", out)
		}
	}
}

// End to end, over a real WireGuard tunnel: a blocked endpoint answers the
// status port, refuses every flow, and starts forwarding the moment the
// upstream is put back.
func TestABlockedEndpointSaysSoAndForwardsNothingUntilUnblocked(t *testing.T) {
	destination := httpServer(t, "only-when-unblocked")

	serverPrivate, serverPublic := keyPair(t)
	clientPrivate, clientPublic := keyPair(t)
	port := freeUDPPort(t)

	endpoint, err := StartVia(fmt.Sprintf(
		"private_key=%s\nlisten_port=%d\npublic_key=%s\nallowed_ip=10.13.37.2/32\n",
		serverPrivate, port, clientPublic), UpstreamBlockSpec)
	if err != nil {
		t.Fatalf("endpoint did not start blocked: %v", err)
	}
	defer endpoint.Stop()

	client, clientNet := wireguardClient(t, clientPrivate, serverPublic, port)
	defer client.Close()

	status := readStatusThrough(t, clientNet, 20*time.Second)
	if status != "egress=blocked state=blocked detail=vpn-required" {
		t.Fatalf("status while blocked = %q", status)
	}
	if got := endpoint.EgressStatus(); got != status {
		t.Fatalf("EgressStatus() = %q, status port said %q", got, status)
	}

	// The tunnel is up (the status port answered), and still nothing leaves.
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	conn, err := clientNet.DialContext(ctx, "tcp", destination)
	cancel()
	if err == nil {
		conn.Close()
		t.Fatal("a TCP flow was forwarded while the upstream was blocked")
	}

	if err := endpoint.SetUpstream(""); err != nil {
		t.Fatalf("SetUpstream(\"\"): %v", err)
	}
	if status := readStatusThrough(t, clientNet, 5*time.Second); status != "egress=direct state=ok detail=default-route" {
		t.Fatalf("status after unblocking = %q", status)
	}
	ctx, cancel = context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	conn, err = clientNet.DialContext(ctx, "tcp", destination)
	if err != nil {
		t.Fatalf("no TCP flow after unblocking: %v", err)
	}
	conn.Close()
}

// readStatusThrough asks the phone's status port from inside the tunnel,
// retrying while the handshake completes.
func readStatusThrough(t *testing.T, clientNet *netstack.Net, within time.Duration) string {
	t.Helper()
	target := netip.AddrPortFrom(netip.MustParseAddr(tunnelAddress), egressStatusPort)
	deadline := time.Now().Add(within)
	var lastErr error
	for time.Now().Before(deadline) {
		ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
		conn, err := clientNet.DialContextTCPAddrPort(ctx, target)
		cancel()
		if err != nil {
			lastErr = err
			time.Sleep(250 * time.Millisecond)
			continue
		}
		_ = conn.SetReadDeadline(time.Now().Add(3 * time.Second))
		line, err := bufio.NewReader(conn).ReadString('\n')
		conn.Close()
		if err != nil {
			lastErr = err
			time.Sleep(250 * time.Millisecond)
			continue
		}
		return strings.TrimSpace(line)
	}
	t.Fatalf("status port never answered: %v", lastErr)
	return ""
}
