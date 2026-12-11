# ADB USB: sharing a third-party VPN with no proxy and no LAN bypass

This page covers how the ADB USB session works, what it is designed to
guarantee, and the hardware run that proves it. The run is not done yet. Every
claim below that needs a phone is marked **to be measured**.

## What this mode is for

A full-tunnel VPN on the phone routes Relay's UID into its `tun`. That includes
Relay's WireGuard replies to a PC on Wi-Fi, a hotspot or USB tethering
(`vpn-compat.md`). Over **ADB** the PC's traffic never touches a LAN route:

```
Windows app ─ TCP 127.0.0.1:<adb local port> ─ adb.exe ─ USB ─ adbd
  ─ phone 127.0.0.1:51821 (TcpBridge) ─ UDP 127.0.0.1:<wg port> ─ wireguard-go
  ─ gVisor netstack ─ socket owned by Relay's UID, bound to the VPN network
  ─ VPN tun ─ VPN app ─ VPN server
```

- **The reply path is loopback.** wireguard-go answers `127.0.0.1:<bridge
  socket>`. Loopback is routed by the `local` table at rule priority 0, before
  any VPN or lockdown rule. So the VPN cannot capture it, with or without LAN
  bypass.
- **Egress is Relay's own sockets.** They are routed by Relay's UID, so they
  enter the VPN if Relay is in the VPN's app set. Relay never touches the VPN's
  `tun`.
- **Nothing in the VPN app changes.** No proxy, no LAN access, no per-app
  exclusion. Relay must stay *included* in the VPN, which is the default.
- **No root.** USB debugging must be on, and the PC must be authorised once.

## Fail closed (`/shared/egress-status.md`)

In an ADB USB session the phone never forwards through its regular connection:

- **VPN up, Relay inside it.** The upstream is `vpn:<handle>`. Every forwarded
  socket is bound to that VPN with `android_setsocknetwork` before `connect()`.
  If the VPN goes away, the bind fails, or the bound socket becomes
  unreachable. The kernel enforces this. It does not depend on Relay noticing
  in time. (`wg/netbind_android.go`, `wg/upstream.go` → `pinned`)
- **No VPN, or Relay excluded with no proxy.** The upstream is `block:`. Every
  new flow is refused (TCP RST, UDP dropped), and open flows are closed.
  (`wg/upstream.go` → `blocked`, `wg/netstack.go` → `setUpstream`)
- **Relay excluded, and a VPN app's local proxy answers.** The proxy carries
  the traffic, as in ADR-0011. That path enters the VPN app, not the regular
  connection.
- **No `NO_PROXY` fallback.** A route that could reach the regular connection
  is never applied while the VPN is required (`SharingService.applyRoute`).
  This holds at start-up too: if the VPN-bound start fails, the endpoint starts
  `block:`, not `""`.
- **Faster reaction.** A default-network callback wakes the route watcher at
  once. Without it the watcher looks every 10 s. The callback makes the screens
  catch up quickly; correctness does not depend on it.
- **LAN sessions too.** If a PC pairs over the ADB bridge during a LAN session,
  that session also fails closed from then on. The endpoint's upstream is
  shared by every peer.
- **The setting.** *Advanced → "Over USB, use only the phone's VPN"* turns this
  off. It is on by default.

**What the PC sees.** The tunnel stays up. `relaywg-client` polls the phone's
in-tunnel status port (`10.13.37.1:47656`). The window shows **"Phone VPN
down"** while the phone is blocked and recovers by itself. The PC's traffic is
held in the tunnel, so it does not leave by the PC's own network either.

## No commands typed

*Connect via USB (ADB)* on Windows (`AppController.PrepareAdbAsync`,
`Relay.Core/AdbLink.cs`) does all of the following:

1. Finds `adb.exe` in Relay's folder, `ANDROID_HOME`/`ANDROID_SDK_ROOT`,
   `%LOCALAPPDATA%\Android\Sdk` or `PATH`. Relay does not ship adb.
2. Runs `adb devices -l` and picks the authorised phone. A cable is preferred
   over wireless debugging. If two phones are ready, Relay stops and says so;
   an unauthorised phone gets its own message.
3. Sends `am start -n io.relay.app/.MainActivity -a io.relay.app.action.START_ADB`
   if the phone does not already listen on 47655 and 51821. Relay checks this
   with `adb shell cat /proc/net/tcp*`. The phone only acts on the intent from
   Idle.
4. Runs `adb forward tcp:0 tcp:47655` and `adb forward tcp:0 tcp:51821`. adb
   picks the local ports, so a busy port on the PC is never an error.
5. Pairs over the forwarded port. The phone still asks **Allow** unless the PC
   is trusted.
6. Every 2 s, checks `adb get-state` and `adb forward --list`. If the phone
   drops off USB, the window shows **"USB disconnected"**. When it is back, the
   same local ports are forwarded again. The tunnel client keeps dialling them,
   so WireGuard resumes with the same keys and no re-pairing.
7. On Disconnect, failure or exit, removes both forwards
   (`adb forward --remove`).

### Wireless debugging (no cable)

The same bridge works over Android 11+ *Wireless debugging*: `adb pair`, then
`adb connect`, then steps 3 to 7. The difference is that adb's own connection
to the phone is TCP over Wi-Fi, not USB, and it leaves the PC outside the
tunnel. Leak protection would reset that connection when the tunnel starts
(`resetForeignConnections`) and WFP would then block it, so the tunnel inside
it would die within a second. For a wireless session the Windows app therefore
adds the phone's address, and only that address, as a `/32` exclusion
(`LeakExclusions.WithPhoneHost`, passed as `-exclude-cidrs <ip>/32`). The rest
of the LAN stays blocked. The local log shows
`ADB wireless: <ip>/32 stays reachable outside the tunnel for adb`.

On the phone nothing changes: adbd is a system process, and the connection it
accepts on Wi-Fi is marked for the Wi-Fi network, so the VPN (lockdown
included) does not capture its replies. Relay still talks to adbd over
loopback only.

If Wi-Fi drops briefly, the monitor runs `adb connect <ip>:<port>` before it
reports the link as lost. If *Wireless debugging* was switched off on the
phone, pair again: its port changes every time it is switched on.

---

## Hardware run (to be measured)

### Setup

- The phone runs a build of this branch, and the PC runs the Windows app from
  this branch.
- A third-party VPN app on the phone uses `VpnService` in **full-tunnel** mode.
  **LAN bypass / local network access is off.** **No SOCKS/HTTP proxy is
  configured** in Relay. Relay is **included** in the VPN (not on its bypass
  list).
- USB debugging is on, the PC is authorised, and adb (platform-tools) is
  installed on the PC.
- Before connecting, note two addresses from the phone's browser
  (`https://1.1.1.1/cdn-cgi/trace`): the `ip=` with the VPN **on** (the VPN
  exit), and the `ip=` with the VPN **off** (the ISP).

### Run 1: lockdown off

1. On Windows: **Connect via USB (ADB)**. Tap **Allow** on the phone.
2. In an elevated or normal PowerShell, in the repo's `scripts` folder:
   ```powershell
   .\adb-usb-verify.ps1 -Phase lockdown-off -VpnExitIp <VPN exit> -IspIp <ISP> -LeakSeconds 120
   ```
3. While the leak loop runs: turn the VPN **off** in the VPN app, wait about
   20 s, then turn it back **on**.
4. **Pass:**
   - `exit-ip MATCHES the phone's VPN exit`.
   - TCP, DNS and UDP lines are OK.
   - The leak loop shows only the VPN exit, plus `FAIL` lines while the VPN
     was off. It never shows the ISP address.
   - Windows showed "Phone VPN down", then recovered.
   - Phone log: `Route switched via=block: why=BLOCKED`, then
     `via=vpn:<n> why=VPN_PINNED`.

### Run 2: lockdown on

Turn on Always-on VPN and **"Block connections without VPN"**, then repeat
Run 1 with `-Phase lockdown-on`. Do not assume it works. The reasoning says
loopback is exempt from lockdown, but that is what this run measures.

### Run 3: cable

During a leak loop, unplug the cable for about 10 s and plug it back in.
**Pass:** Windows shows "USB disconnected", then recovers without re-pairing.

### Send back

- Each run's `relay-adb-*` folder (zipped).
- On the phone: Relay → Advanced → **Share logs**.
- On Windows: Relay → Advanced → **copy the diagnostic report**.

### Results

| Run | VPN app | Android | Exit = VPN exit | TCP | UDP | DNS | QUIC | IPv6 | Leak during VPN off | Result |
|---|---|---|---|---|---|---|---|---|---|---|
| lockdown off | | | | | | | | | | to be measured |
| lockdown on | | | | | | | | | | to be measured |
| cable | | | | | | | | | | to be measured |

## Known limits

- **USB debugging is required.** That is Developer options, and it gives the
  PC adb access to the phone. A person who does not want that has the LAN
  modes, with their limits.
- **Relay must be inside the VPN.** If the VPN app excludes Relay and has no
  local proxy, the session is blocked by design. It never falls back.
- **IPv6.** It works only if the VPN carries IPv6. Otherwise IPv6 connections
  are refused at the phone, and apps fall back to IPv4. The PC never leaks
  IPv6, because WFP blocks it off-tunnel.
- **ICMP.** Echo is not relayed while the upstream is VPN-bound or blocked: the
  relay socket cannot be bound. Pinging the tunnel address 10.13.37.1 works.
- **Throughput.** WireGuard runs over TCP over adb, so it is TCP-in-TCP. Loss
  on the USB link is rare, but adb's own throughput is the ceiling. It is not
  measured yet.
- **One phone.** With two authorised phones on USB, Relay asks you to unplug one.
- **Pairing port.** If 47655 is taken on the phone, the pairing server binds
  another port. The ADB path still forwards 47655. This is not handled.
- **Old builds.** A Windows app paired with an old phone build never sees
  "Phone VPN down", because the status port is missing (treated as unknown).
  The phone still fails closed if it has this change.
