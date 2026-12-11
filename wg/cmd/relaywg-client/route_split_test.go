package main

import (
	"net/netip"
	"reflect"
	"testing"
)

func prefixes(t *testing.T, list ...string) []netip.Prefix {
	t.Helper()
	out := make([]netip.Prefix, 0, len(list))
	for _, s := range list {
		out = append(out, netip.MustParsePrefix(s))
	}
	return out
}

// A Wi-Fi adapter whose interface metric is below the tunnel's won every
// 0.0.0.0/0 tie on a real PC, so the tunnel carried nothing. The halves win by
// prefix length instead.
func TestADefaultRouteIsInstalledAsTwoHalves(t *testing.T) {
	cases := []struct {
		name string
		in   []string
		want []string
	}{
		{"ipv4 default", []string{"0.0.0.0/0"}, []string{"0.0.0.0/1", "128.0.0.0/1"}},
		{"ipv6 default", []string{"::/0"}, []string{"::/1", "8000::/1"}},
		{"split tunnel stays as it is", []string{"10.0.0.0/8", "192.0.2.0/24"}, []string{"10.0.0.0/8", "192.0.2.0/24"}},
		{"default plus a prefix", []string{"0.0.0.0/0", "10.0.0.0/8"}, []string{"0.0.0.0/1", "128.0.0.0/1", "10.0.0.0/8"}},
		{"halves already given are not doubled", []string{"0.0.0.0/1", "0.0.0.0/0"}, []string{"0.0.0.0/1", "128.0.0.0/1"}},
		{"an unmasked default is still a default", []string{"1.2.3.4/0"}, []string{"0.0.0.0/1", "128.0.0.0/1"}},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			got := splitDefaultRoutes(prefixes(t, c.in...))
			if want := prefixes(t, c.want...); !reflect.DeepEqual(got, want) {
				t.Fatalf("splitDefaultRoutes(%v) = %v, want %v", c.in, got, want)
			}
		})
	}
}

// The halves together are exactly the default route: nothing is lost, and
// the phone's on-link endpoint is still reached outside the tunnel because an
// on-link route is longer than /1.
func TestTheHalvesCoverEverythingAndLoseToAnOnLinkRoute(t *testing.T) {
	halves := splitDefaultRoutes(prefixes(t, "0.0.0.0/0"))
	for _, ip := range []string{"0.0.0.0", "1.1.1.1", "127.255.255.255", "128.0.0.0", "203.0.113.9", "255.255.255.255"} {
		addr := netip.MustParseAddr(ip)
		if !halves[0].Contains(addr) && !halves[1].Contains(addr) {
			t.Fatalf("%s is not covered by %v", ip, halves)
		}
	}
	onLink := netip.MustParsePrefix("192.168.70.0/24")
	for _, h := range halves {
		if h.Contains(netip.MustParseAddr("192.168.70.186")) && h.Bits() >= onLink.Bits() {
			t.Fatalf("%v would beat the on-link route to the phone", h)
		}
	}
}
