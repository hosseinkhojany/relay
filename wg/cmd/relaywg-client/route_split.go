package main

import "net/netip"

// Halves that together cover everything, like a default route, but are
// longer than one.
var (
	ipv4LowerHalf = netip.MustParsePrefix("0.0.0.0/1")
	ipv4UpperHalf = netip.MustParsePrefix("128.0.0.0/1")
	ipv6LowerHalf = netip.MustParsePrefix("::/1")
	ipv6UpperHalf = netip.MustParsePrefix("8000::/1")
)

// splitDefaultRoutes replaces a default route (0.0.0.0/0 or ::/0) with its two
// /1 halves and leaves every other prefix as it is.
//
// A tunnel default route only wins while its metric is the lowest. Windows
// adds the interface metric to the route metric, and a physical adapter's
// interface metric can be set lower than the tunnel's (by hand, by another VPN
// client, or by a driver). When it is, Windows quietly sends everything out by
// Wi-Fi. With the leak filter on, nothing then works at all; with it off, the
// traffic leaves outside the tunnel. A /1 is longer than /0, so longest-prefix
// match picks the tunnel whatever the metrics are, and nobody else's routes are
// touched.
//
// The phone's endpoint is never captured by the halves. It is on the PC's own
// link (Wi-Fi, hotspot, Wi-Fi Direct) or loopback (ADB), and an on-link route
// is longer than /1.
func splitDefaultRoutes(routes []netip.Prefix) []netip.Prefix {
	out := make([]netip.Prefix, 0, len(routes)+1)
	seen := make(map[netip.Prefix]bool, len(routes)+1)
	add := func(p netip.Prefix) {
		if !seen[p] {
			seen[p] = true
			out = append(out, p)
		}
	}
	for _, r := range routes {
		r = r.Masked()
		switch {
		case r.Bits() == 0 && r.Addr().Is4():
			add(ipv4LowerHalf)
			add(ipv4UpperHalf)
		case r.Bits() == 0 && r.Addr().Is6():
			add(ipv6LowerHalf)
			add(ipv6UpperHalf)
		default:
			add(r)
		}
	}
	return out
}
