//go:build !(android && cgo)

package relaywg

import (
	"errors"
	"net"
	"testing"
	"time"
)

// These stand in for android_setsocknetwork, which only exists on a phone. What
// they prove is the order and the failure mode: the bind happens before
// connect, and a bind that fails stops the flow instead of letting it go out
// some other way.

func stubNetworkBinding(t *testing.T, bind func(uintptr, int64) error) {
	t.Helper()
	oldBind, oldSupported := bindSocketToNetwork, networkBindingSupported
	bindSocketToNetwork = bind
	networkBindingSupported = func() error { return nil }
	t.Cleanup(func() {
		bindSocketToNetwork = oldBind
		networkBindingSupported = oldSupported
	})
}

func TestAVpnSpecIsRefusedWhereSocketsCannotBeBound(t *testing.T) {
	if _, err := newUpstream("vpn:12345"); !errors.Is(err, errNoNetworkBinding) {
		t.Fatalf("newUpstream(vpn:...) off Android: err = %v, want errNoNetworkBinding", err)
	}
}

func TestAVpnSpecPinsToThatHandle(t *testing.T) {
	stubNetworkBinding(t, func(uintptr, int64) error { return nil })
	out, err := newUpstream("vpn:432902426637")
	if err != nil {
		t.Fatalf("newUpstream: %v", err)
	}
	p, ok := out.(pinned)
	if !ok || p.network != 432902426637 {
		t.Fatalf("newUpstream(vpn:432902426637) = %#v", out)
	}
}

func TestAPinnedDialBindsBeforeConnecting(t *testing.T) {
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
			c.Close()
		}
	}()

	var boundTo int64
	stubNetworkBinding(t, func(fd uintptr, network int64) error {
		boundTo = network
		return nil
	})
	conn, err := (pinned{network: 99}).Dial("tcp", listener.Addr().String())
	if err != nil {
		t.Fatalf("pinned dial: %v", err)
	}
	conn.Close()
	if boundTo != 99 {
		t.Fatalf("socket bound to %d, want 99", boundTo)
	}
}

func TestAFailedBindRefusesTheFlowAndNeverConnects(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	accepted := make(chan struct{}, 1)
	go func() {
		c, err := listener.Accept()
		if err == nil {
			accepted <- struct{}{}
			c.Close()
		}
	}()

	gone := errors.New("ENONET: the VPN network is gone")
	stubNetworkBinding(t, func(uintptr, int64) error { return gone })

	for _, network := range []string{"tcp", "udp"} {
		conn, err := (pinned{network: 99}).Dial(network, listener.Addr().String())
		if conn != nil {
			conn.Close()
		}
		if !errors.Is(err, gone) {
			t.Errorf("%s: err = %v, want the bind error", network, err)
		}
	}
	select {
	case <-accepted:
		t.Fatal("a connection reached the destination although the bind failed")
	case <-time.After(300 * time.Millisecond):
	}
}
