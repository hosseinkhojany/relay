<#
.SYNOPSIS
  Collects the evidence for an ADB USB session sharing a phone's VPN
  (docs/adb-usb-test.md). Run it on the Windows PC while Relay is connected
  over USB.

.DESCRIPTION
  Writes one folder with plain-text files: the phone's routing as Android sees
  it for Relay's UID, this PC's tunnel adapter, and one result line per traffic
  test (TCP, UDP, DNS, QUIC, IPv4, IPv6). With -LeakSeconds it then probes the
  exit address once a second while you turn the phone's VPN off and on, so a
  single line shows whether anything left by the phone's regular connection.

  Nothing is sent anywhere except the test requests themselves. Zip the folder
  and send it.

.EXAMPLE
  .\adb-usb-verify.ps1 -Phase lockdown-off -VpnExitIp 104.28.192.178 -IspIp 5.120.33.7 -LeakSeconds 120
#>
param(
    [string]$Phase = "run",
    [string]$OutDir = "",
    [string]$VpnExitIp = "",
    [string]$IspIp = "",
    [int]$LeakSeconds = 0,
    [string]$Package = "io.relay.app"
)

$ErrorActionPreference = "Continue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

if ($OutDir -eq "") {
    $OutDir = Join-Path (Get-Location) ("relay-adb-" + $Phase + "-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$summary = Join-Path $OutDir "summary.txt"

function Write-Summary([string]$line) {
    $stamp = Get-Date -Format "HH:mm:ss"
    "$stamp $line" | Tee-Object -FilePath $summary -Append
}

function Find-Adb {
    $candidates = @()
    foreach ($v in @("ANDROID_HOME", "ANDROID_SDK_ROOT")) {
        $root = [Environment]::GetEnvironmentVariable($v)
        if ($root) { $candidates += (Join-Path $root "platform-tools\adb.exe") }
    }
    if ($env:LOCALAPPDATA) { $candidates += (Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools\adb.exe") }
    $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    return $null
}

$adb = Find-Adb
Write-Summary "phase=$Phase out=$OutDir"
Write-Summary ("windows=" + [Environment]::OSVersion.VersionString)

# --- Phone side, through adb -------------------------------------------------
if ($adb) {
    Write-Summary "adb=$adb"
    & $adb devices -l 2>&1 | Out-File (Join-Path $OutDir "phone-devices.txt")
    & $adb forward --list 2>&1 | Out-File (Join-Path $OutDir "phone-forwards.txt")
    $release = (& $adb shell getprop ro.build.version.release 2>$null | Out-String).Trim()
    $model = (& $adb shell getprop ro.product.model 2>$null | Out-String).Trim()
    Write-Summary "phone android=$release model=$model"

    $pkgInfo = & $adb shell dumpsys package $Package 2>$null | Out-String
    $uid = ""
    if ($pkgInfo -match "userId=(\d+)") { $uid = $Matches[1] }
    if ($pkgInfo -match "versionName=(\S+)") { Write-Summary ("relay versionName=" + $Matches[1]) }
    Write-Summary "relay uid=$uid"

    & $adb shell ip rule 2>&1 | Out-File (Join-Path $OutDir "phone-ip-rule.txt")
    & $adb shell ip -4 addr 2>&1 | Out-File (Join-Path $OutDir "phone-ip-addr.txt")
    $lockdown = (& $adb shell settings get secure always_on_vpn_lockdown 2>$null | Out-String).Trim()
    Write-Summary "lockdown(always_on_vpn_lockdown)=$lockdown"
    if ($uid) {
        foreach ($dst in @("1.1.1.1", "8.8.8.8", "127.0.0.1")) {
            $r = (& $adb shell ip route get $dst uid $uid 2>&1 | Out-String).Trim()
            Write-Summary "route-for-relay $dst -> $r"
        }
    }
    & $adb shell dumpsys connectivity 2>&1 | Out-File (Join-Path $OutDir "phone-dumpsys-connectivity.txt")
    $vpnLines = Select-String -Path (Join-Path $OutDir "phone-dumpsys-connectivity.txt") -Pattern "VPN" -SimpleMatch |
        Select-Object -First 15 | ForEach-Object { $_.Line.Trim() }
    $vpnLines | Out-File (Join-Path $OutDir "phone-vpn-lines.txt")
    & $adb shell cat /proc/net/tcp /proc/net/tcp6 2>&1 | Out-File (Join-Path $OutDir "phone-proc-net-tcp.txt")
    & $adb shell dumpsys netstats detail 2>&1 | Out-File (Join-Path $OutDir "phone-netstats-before.txt")
} else {
    Write-Summary "adb=NOT FOUND (phone-side snapshot skipped)"
}

# --- This PC's tunnel ---------------------------------------------------------
Get-NetAdapter -ErrorAction SilentlyContinue | Format-Table -AutoSize Name, InterfaceDescription, Status |
    Out-String -Width 200 | Out-File (Join-Path $OutDir "pc-adapters.txt")
Get-NetRoute -ErrorAction SilentlyContinue | Where-Object { $_.DestinationPrefix -in @("0.0.0.0/0", "::/0") } |
    Format-Table -AutoSize InterfaceAlias, DestinationPrefix, NextHop, RouteMetric, InterfaceMetric |
    Out-String -Width 200 | Out-File (Join-Path $OutDir "pc-default-routes.txt")
Get-DnsClientServerAddress -ErrorAction SilentlyContinue | Where-Object { $_.ServerAddresses.Count -gt 0 } |
    Format-Table -AutoSize InterfaceAlias, AddressFamily, ServerAddresses |
    Out-String -Width 200 | Out-File (Join-Path $OutDir "pc-dns-servers.txt")
$relayAdapter = Get-NetAdapter -Name "Relay" -ErrorAction SilentlyContinue
if ($relayAdapter) { Write-Summary ("pc relay-adapter status=" + $relayAdapter.Status) } else { Write-Summary "pc relay-adapter=MISSING (is Relay connected?)" }

# --- Traffic ------------------------------------------------------------------
function Get-Trace([int]$timeoutSec) {
    try {
        $r = Invoke-WebRequest -UseBasicParsing -TimeoutSec $timeoutSec -Uri "https://1.1.1.1/cdn-cgi/trace"
        $fields = @{}
        foreach ($l in ($r.Content -split "`n")) { $kv = $l -split "=", 2; if ($kv.Count -eq 2) { $fields[$kv[0]] = $kv[1].Trim() } }
        return $fields
    } catch { return $null }
}

$trace = Get-Trace 10
if ($trace) {
    Write-Summary ("tcp-ipv4 https://1.1.1.1/cdn-cgi/trace OK ip=" + $trace["ip"] + " warp=" + $trace["warp"] + " loc=" + $trace["loc"] + " colo=" + $trace["colo"])
    if ($VpnExitIp -and $trace["ip"] -eq $VpnExitIp) { Write-Summary "exit-ip MATCHES the phone's VPN exit ($VpnExitIp)" }
    elseif ($VpnExitIp) { Write-Summary ("exit-ip DIFFERS from the phone's VPN exit: got " + $trace["ip"] + " expected $VpnExitIp") }
    if ($IspIp -and $trace["ip"] -eq $IspIp) { Write-Summary "LEAK: exit-ip equals the phone's ISP address ($IspIp)" }
} else { Write-Summary "tcp-ipv4 https://1.1.1.1/cdn-cgi/trace FAIL" }

try {
    $ip = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 10 -Uri "https://api.ipify.org").Content.Trim()
    Write-Summary "tcp-ipv4+dns https://api.ipify.org OK ip=$ip"
} catch { Write-Summary ("tcp-ipv4+dns https://api.ipify.org FAIL " + $_.Exception.Message) }

try {
    $ip6 = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 10 -Uri "https://api6.ipify.org").Content.Trim()
    Write-Summary "tcp-ipv6 https://api6.ipify.org OK ip=$ip6"
} catch { Write-Summary ("tcp-ipv6 https://api6.ipify.org FAIL (expected if the VPN has no IPv6) " + $_.Exception.Message) }

try {
    $a = Resolve-DnsName -Name "example.com" -Type A -DnsOnly -ErrorAction Stop | Where-Object { $_.Type -eq "A" } | Select-Object -First 1
    Write-Summary ("dns system-resolver example.com OK " + $a.IPAddress)
} catch { Write-Summary ("dns system-resolver example.com FAIL " + $_.Exception.Message) }

# Which resolver actually reached the authoritative servers: Akamai answers
# with the resolver's own address, Google with the resolver (and ECS subnet).
foreach ($probe in @("whoami.ds.akahelp.net", "o-o.myaddr.l.google.com")) {
    try {
        $txt = Resolve-DnsName -Name $probe -Type TXT -DnsOnly -ErrorAction Stop | Where-Object { $_.Type -eq "TXT" } |
            ForEach-Object { ($_.Strings -join " ") }
        Write-Summary ("dns-leak $probe -> " + ($txt -join " | "))
    } catch { Write-Summary ("dns-leak $probe FAIL " + $_.Exception.Message) }
}

# UDP that is not DNS: one NTP exchange through the tunnel.
$ntp = (& w32tm /stripchart /computer:time.cloudflare.com /samples:2 /dataonly 2>&1 | Out-String)
$ntp | Out-File (Join-Path $OutDir "pc-udp-ntp.txt")
if ($ntp -match "\d+:\d+:\d+, [+-]\d") { Write-Summary "udp ntp time.cloudflare.com:123 OK" } else { Write-Summary "udp ntp time.cloudflare.com:123 FAIL (see pc-udp-ntp.txt)" }

# QUIC (HTTP/3 over UDP 443), if this curl can speak it.
$curlFeatures = (& curl.exe -V 2>&1 | Out-String)
if ($curlFeatures -match "HTTP3") {
    $h3 = (& curl.exe --http3-only -s -o NUL -w "%{http_version} %{http_code}" --max-time 15 https://cloudflare-quic.com/ 2>&1 | Out-String).Trim()
    if ($h3 -like "3*") { Write-Summary "quic https://cloudflare-quic.com OK ($h3)" } else { Write-Summary "quic https://cloudflare-quic.com FAIL ($h3)" }
} else {
    Write-Summary "quic SKIPPED: this curl.exe has no HTTP/3. Open https://cloudflare-quic.com in Edge/Chrome; it says whether HTTP/3 was used."
}

# ICMP: the tunnel address answers; the internet is not relayed by default.
$ping = Test-Connection -ComputerName 10.13.37.1 -Count 2 -Quiet -ErrorAction SilentlyContinue
Write-Summary "icmp 10.13.37.1 (phone tunnel address) reachable=$ping"

# --- Fail-closed: probe every second while you turn the VPN off and on --------
if ($LeakSeconds -gt 0) {
    Write-Summary "leak-loop start: $LeakSeconds s. Now turn the phone's VPN OFF, wait ~20 s, turn it back ON."
    $leakFile = Join-Path $OutDir "leak-loop.txt"
    $seen = @{}
    $end = (Get-Date).AddSeconds($LeakSeconds)
    while ((Get-Date) -lt $end) {
        $t = Get-Trace 3
        $stamp = Get-Date -Format "HH:mm:ss"
        if ($t) {
            $line = "$stamp OK ip=" + $t["ip"] + " warp=" + $t["warp"] + " loc=" + $t["loc"]
            $seen[$t["ip"]] = 1 + [int]$seen[$t["ip"]]
        } else {
            $line = "$stamp FAIL (no answer: expected while the VPN is off)"
        }
        $line | Tee-Object -FilePath $leakFile -Append
        Start-Sleep -Milliseconds 700
    }
    foreach ($k in $seen.Keys) { Write-Summary ("leak-loop exit-ip $k seen " + $seen[$k] + " times") }
    if ($IspIp -and $seen.ContainsKey($IspIp)) { Write-Summary "LEAK: the phone's ISP address appeared during the loop" }
    elseif ($seen.Keys.Count -gt 1) { Write-Summary "CHECK: more than one exit address appeared; compare each with the VPN and ISP addresses" }
    else { Write-Summary "leak-loop: one exit address only" }
    if ($adb) { & $adb shell dumpsys netstats detail 2>&1 | Out-File (Join-Path $OutDir "phone-netstats-after.txt") }
}

Write-Summary "done. Also attach: Relay on the phone -> Advanced -> Share logs, and Relay on Windows -> Advanced -> copy diagnostic report."
