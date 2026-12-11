//go:build !(android && cgo)

package relaywg

import "errors"

// errNoNetworkBinding is returned wherever pinning a socket to an Android
// network is impossible. A `vpn:` upstream must fail here rather than quietly
// behave like `direct`, because that quiet fallback is the leak the spec exists
// to prevent.
var errNoNetworkBinding = errors.New("relaywg: binding sockets to a network needs an Android build with cgo")

// bindSocketToNetwork is a variable on this side so tests can stand in for the
// platform call. The Android build has the real one.
var bindSocketToNetwork = func(uintptr, int64) error { return errNoNetworkBinding }

// networkBindingSupported is a variable for the same reason.
var networkBindingSupported = func() error { return errNoNetworkBinding }
