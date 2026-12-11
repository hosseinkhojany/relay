//go:build android && cgo

package relaywg

/*
#cgo LDFLAGS: -landroid
#include <android/multinetwork.h>
*/
import "C"

import "fmt"

// bindSocketToNetwork pins fd to one Android network (NDK API 23+), before
// connect().
//
// netd checks the caller first. Binding to a VPN is allowed only if that VPN
// applies to Relay's UID. If the network has gone, the call fails with ENONET;
// if Relay's UID is no longer covered, it fails with EPERM. Either error refuses
// the flow. Nothing is routed elsewhere. A socket that was bound while the VPN
// was up keeps the VPN's netId in its mark. When the VPN goes, no routing rule
// matches that mark, so its packets become unreachable instead of leaving by
// Wi-Fi or mobile data.
func bindSocketToNetwork(fd uintptr, network int64) error {
	if network == 0 {
		return fmt.Errorf("relaywg: no network to bind to")
	}
	if rc, err := C.android_setsocknetwork(C.net_handle_t(uint64(network)), C.int(fd)); rc != 0 {
		return fmt.Errorf("relaywg: could not bind the socket to the VPN network: %v", err)
	}
	return nil
}

func networkBindingSupported() error { return nil }
