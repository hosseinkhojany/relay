# Egress status and fail-closed upstreams

How the phone tells the PC whether forwarded traffic is reaching a protected
path. Also defines the upstream spec strings the Android service passes to the Go
endpoint. Both apps and the Go endpoint follow this file. Change it here first.

## Why it exists

The phone forwards the PC's flows through an **upstream**: the phone's own route,
a SOCKS5 proxy, or nothing. When the phone requires its VPN (always in ADB USB
sessions, see below) and the VPN goes away, the phone stops forwarding. It does
not fall back to its regular connection. WireGuard keeps handshaking, so to the
PC the tunnel still looks up. Without this channel, the PC would see failed
connections and could not explain them.

## Upstream spec strings (Android → Go)

`StartEndpointVia(config, spec)` and `SetEndpointUpstream(spec)` take one string:

| Spec | Meaning | Kind |
|---|---|---|
| `""` | Ordinary socket on the default network for Relay's UID. This was the only behaviour before these specs existed. | `direct` |
| `host:port` | SOCKS5 proxy (CONNECT + UDP ASSOCIATE, no auth). | `socks5` |
| `vpn:<handle>` | Ordinary socket **bound to one Android network**. `<handle>` is the decimal `Network.getNetworkHandle()` of the VPN that Relay's UID is routed through. The socket is bound with `android_setsocknetwork` before `connect()`. If the network is gone, or Relay's UID may no longer use it, the bind fails and the flow is refused. Nothing falls back. | `vpn` |
| `block:` | Every new flow is refused. Active flows are closed when this spec is applied. | `blocked` |

A spec the endpoint does not understand is an error. The endpoint does not fall
back to `direct`.

`vpn:` is supported only on Android builds with cgo. Anywhere else, applying it
returns an error, which callers treat as "could not start". Callers never treat
it as "use direct".

ICMP echo relaying is turned off for every kind except `direct`. The relay
socket is not bound to a network.

## Status port (phone → PC, inside the tunnel)

The phone answers TCP connections to its **tunnel address**, port **47656**:
`10.13.37.1:47656` (and `[fd13:37::1]:47656`). Only peers that completed a
WireGuard handshake can reach the port. It is never opened on a real interface.

On connect, the phone writes one line and closes:

```
egress=<kind> state=<ok|blocked> detail=<token>\n
```

- `kind`: `direct`, `socks5`, `vpn` or `blocked`.
- `state`: `blocked` if and only if `kind` is `blocked`, otherwise `ok`.
- `detail`: one token with no spaces. Examples: `vpn-network`, `vpn-required`, `proxy`.

The PC sends nothing. A phone too old to have the port refuses the connection or
times out. The PC treats that as **unknown**, not as blocked.

## PC behaviour

`relaywg-client -egress-status 10.13.37.1:47656` polls the port every 5 s once
the tunnel is READY (3 s timeout per poll). It writes a line to its control
channel only when the state changes:

```
EGRESS-BLOCKED <detail>
EGRESS-OK <kind>
```

The app shows a blocked state as a warning on the connected screen ("the phone's
VPN is down; traffic is stopped"). It keeps the tunnel up, so the PC's traffic
stays stopped and does not leave by the PC's own network. Traffic resumes when
the phone reports `ok` again.

## When the phone requires its VPN

The phone uses `vpn:` / `block:` instead of `""` in **ADB USB sessions** (and
whenever the ADB bridge runs beside a LAN session) unless the person turned off
*Require the phone's VPN over USB*. The setting is on by default. Rules:

| Situation | Spec |
|---|---|
| A proxy typed in Advanced | that proxy |
| Relay's UID is inside a VPN | `vpn:<that VPN's handle>` |
| Relay is outside every VPN, automatic route on, a VPN app's local proxy answers | that proxy |
| Anything else (no VPN, VPN dropped, Relay excluded with no proxy) | `block:` |
