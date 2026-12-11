using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Relay.Core;

/// <summary>One line of <c>adb devices -l</c>.</summary>
public sealed record AdbDevice(string Serial, string State, string? Model, bool OverUsb)
{
    /// <summary>Authorised and online: the only state commands can go to.</summary>
    public bool Ready => State == "device";
}

/// <summary>
/// Reads adb's text output. Pure, so the parsing is tested without a phone.
/// </summary>
public static class AdbOutput
{
    /// <summary>
    /// Parses <c>adb devices -l</c>. Skips the header, the
    /// "* daemon started" lines adb prints when it starts its server, and blank
    /// lines. A device with "usb:" in its details is on a cable; one without it
    /// is on wireless debugging.
    /// </summary>
    public static IReadOnlyList<AdbDevice> ParseDevices(string output)
    {
        var devices = new List<AdbDevice>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('*') || line.StartsWith("List of devices", StringComparison.Ordinal))
                continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            // "no permissions (...)" is two or more words; everything before the
            // first key:value detail is the state.
            var stateWords = new List<string>();
            var i = 1;
            for (; i < parts.Length && !parts[i].Contains(':'); i++) stateWords.Add(parts[i]);
            // A state can itself contain a colon only inside "(...)"; keep it simple:
            // a "no permissions" state with a URL is still not ready.
            var state = string.Join(' ', stateWords);
            if (state.Length == 0) state = parts[1];

            string? model = null;
            var usb = false;
            for (; i < parts.Length; i++)
            {
                if (parts[i].StartsWith("model:", StringComparison.Ordinal)) model = parts[i]["model:".Length..];
                else if (parts[i].StartsWith("usb:", StringComparison.Ordinal)) usb = true;
            }
            devices.Add(new AdbDevice(parts[0], state, model, usb));
        }
        return devices;
    }

    /// <summary>What <see cref="Choose"/> found.</summary>
    public enum Pick { Ok, NoDevice, Unauthorized, Multiple, NotReady }

    /// <summary>
    /// Chooses the phone to use. A cable wins over wireless debugging, because a
    /// cable is what was asked for. Two ready phones on cables is a question
    /// only the person can answer, so it is an error rather than a guess.
    /// </summary>
    public static (Pick Result, AdbDevice? Device) Choose(IReadOnlyList<AdbDevice> devices) =>
        Choose(devices, preferHost: null);

    /// <summary>
    /// Same as <see cref="Choose(IReadOnlyList{AdbDevice})"/>, except a wireless
    /// pairing that just succeeded asks for the phone it paired. That phone's
    /// serial contains its address (<c>192.168.1.20:41555</c>), and a cable that
    /// happens to be plugged in must not steal the session.
    /// </summary>
    public static (Pick Result, AdbDevice? Device) Choose(IReadOnlyList<AdbDevice> devices, string? preferHost)
    {
        if (!string.IsNullOrWhiteSpace(preferHost))
        {
            var matched = devices.Where(d => d.Ready &&
                d.Serial.Contains(preferHost, StringComparison.Ordinal)).ToList();
            if (matched.Count == 1) return (Pick.Ok, matched[0]);
            var wireless = devices.Where(d => d.Ready && !d.OverUsb).ToList();
            if (wireless.Count == 1) return (Pick.Ok, wireless[0]);
        }
        if (devices.Count == 0) return (Pick.NoDevice, null);
        var ready = devices.Where(d => d.Ready).ToList();
        if (ready.Count == 0)
        {
            return devices.Any(d => d.State.StartsWith("unauthorized", StringComparison.Ordinal))
                ? (Pick.Unauthorized, null)
                : (Pick.NotReady, null);
        }
        var usb = ready.Where(d => d.OverUsb).ToList();
        var pool = usb.Count > 0 ? usb : ready;
        return pool.Count == 1 ? (Pick.Ok, pool[0]) : (Pick.Multiple, null);
    }

    /// <summary>An <c>address:port</c> from the phone's wireless-debugging screen.</summary>
    public readonly record struct AdbEndpoint(string Host, int Port);

    /// <summary>
    /// What the pairing dialog on the phone shows, plus the optional port from
    /// the Wireless debugging page (a different port). Null when the text is
    /// not something adb can pair with.
    /// </summary>
    public readonly record struct WirelessRequest(string Host, int PairPort, string Code, int? ConnectPort);

    /// <summary>IPv4, the only shape the phone prints on that screen.</summary>
    public static bool IsIpv4(string host)
    {
        var parts = host.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (part.Length is < 1 or > 3) return false;
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var octet) || octet > 255)
                return false;
        }
        return true;
    }

    /// <summary><c>192.168.1.20:37055</c>. Anything else is not a pairing address.</summary>
    public static AdbEndpoint? ParseEndpoint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        var colon = trimmed.LastIndexOf(':');
        if (colon <= 0 || colon == trimmed.Length - 1) return null;
        var host = trimmed[..colon];
        if (!IsIpv4(host)) return null;
        if (!int.TryParse(trimmed[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
            return null;
        return new AdbEndpoint(host, port);
    }

    /// <summary>
    /// The phone's address for a wireless-debugging device. A serial made by
    /// <c>adb connect</c> is <c>192.168.1.20:41555</c> and says it directly. One
    /// found by mDNS (<c>adb-XXXX._adb-tls-connect._tcp</c>) does not, so the
    /// address that was just paired stands in. Null when neither is known.
    /// </summary>
    public static string? WirelessAddress(string serial, string? pairedHost)
    {
        var fromSerial = ParseEndpoint(serial);
        if (fromSerial is not null) return fromSerial.Value.Host;
        return pairedHost is not null && IsIpv4(pairedHost.Trim()) ? pairedHost.Trim() : null;
    }

    /// <summary>The six digits on the pairing dialog. A shorter code is a different screen.</summary>
    public static bool IsPairingCode(string text) =>
        text.Length == 6 && text.All(char.IsDigit);

    /// <summary>
    /// Reads the three fields. The connection port may be empty (then adb's
    /// mDNS lookup supplies it), a bare port, or <c>host:port</c> for the same
    /// host. A second, different host is a typo, not a guess.
    /// </summary>
    public static WirelessRequest? ParseWirelessRequest(string? address, string? code, string? connect)
    {
        var endpoint = ParseEndpoint(address);
        var digits = (code ?? string.Empty).Trim();
        if (endpoint is null || !IsPairingCode(digits)) return null;
        if (string.IsNullOrWhiteSpace(connect))
            return new WirelessRequest(endpoint.Value.Host, endpoint.Value.Port, digits, null);

        var extra = connect.Trim();
        if (int.TryParse(extra, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
            port is > 0 and <= 65535)
            return new WirelessRequest(endpoint.Value.Host, endpoint.Value.Port, digits, port);

        var other = ParseEndpoint(extra);
        if (other is null || !string.Equals(other.Value.Host, endpoint.Value.Host, StringComparison.Ordinal))
            return null;
        return new WirelessRequest(endpoint.Value.Host, endpoint.Value.Port, digits, other.Value.Port);
    }

    /// <summary><c>adb pair</c> prints this and exits 0 when the phone accepted the code.</summary>
    public static bool PairSucceeded(int exitCode, string output) =>
        exitCode == 0 && output.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>adb connect</c> prints "connected to" or "already connected to".</summary>
    public static bool ConnectSucceeded(int exitCode, string output) =>
        exitCode == 0 && output.Contains("connected to", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The connection port from <c>adb mdns services</c>. The pairing port and
    /// this port are different; using the pairing port here never connects.
    /// Prefers the service whose address is <paramref name="host"/>. One
    /// discovered phone with a different spelling still counts.
    /// </summary>
    public static int? ParseMdnsConnectPort(string output, string host)
    {
        int? only = null;
        var services = 0;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains("_adb-tls-connect", StringComparison.Ordinal)) continue;
            foreach (var token in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var endpoint = ParseEndpoint(token);
                if (endpoint is null) continue;
                services++;
                if (string.Equals(endpoint.Value.Host, host, StringComparison.Ordinal))
                    return endpoint.Value.Port;
                only = endpoint.Value.Port;
            }
        }
        return services == 1 ? only : null;
    }

    /// <summary>
    /// Reads the port adb printed for <c>adb forward tcp:0 ...</c>, which is
    /// the local port it chose.
    /// </summary>
    public static int? ParseAllocatedPort(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
                return port;
        }
        return null;
    }

    /// <summary>
    /// Whether a TCP socket is listening on <paramref name="port"/>, from the
    /// text of <c>/proc/net/tcp</c> and <c>/proc/net/tcp6</c> (read over
    /// <c>adb shell</c>, which may read them; apps may not). Column 2 is
    /// <c>address:PORT</c> in hex, column 4 the state; <c>0A</c> is LISTEN.
    /// </summary>
    public static bool IsListening(string procNetTcp, int port)
    {
        var wanted = ":" + port.ToString("X4", CultureInfo.InvariantCulture);
        foreach (var raw in procNetTcp.Split('\n'))
        {
            var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (parts[1].EndsWith(wanted, StringComparison.OrdinalIgnoreCase) && parts[3] == "0A") return true;
        }
        return false;
    }

    /// <summary>
    /// Where adb.exe usually is, in the order to try. Relay does not ship adb;
    /// it uses the copy the person already installed for USB debugging.
    /// </summary>
    public static IEnumerable<string> Candidates(Func<string, string?> env, string? appDirectory)
    {
        if (appDirectory is not null)
        {
            yield return Path.Combine(appDirectory, "platform-tools", "adb.exe");
            yield return Path.Combine(appDirectory, "adb.exe");
        }
        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var root = env(variable);
            if (!string.IsNullOrWhiteSpace(root)) yield return Path.Combine(root, "platform-tools", "adb.exe");
        }
        var local = env("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(local)) yield return Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe");
        var path = env("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                yield return Path.Combine(dir.Trim().Trim('"'), "adb.exe");
        }
    }
}

/// <summary>Runs adb. An interface so the session can be tested without one.</summary>
public interface IAdbRunner
{
    /// <summary>Runs adb with <paramref name="args"/>; never throws.</summary>
    (int ExitCode, string Output) Run(IReadOnlyList<string> args, TimeSpan timeout);
}

/// <summary>Runs the real adb.exe.</summary>
public sealed class AdbProcessRunner(string adbPath) : IAdbRunner
{
    public string AdbPath { get; } = adbPath;

    /// <summary>The first adb.exe found in the usual places, or null.</summary>
    public static AdbProcessRunner? Locate(string? appDirectory = null)
    {
        foreach (var candidate in AdbOutput.Candidates(Environment.GetEnvironmentVariable, appDirectory))
        {
            try
            {
                if (File.Exists(candidate)) return new AdbProcessRunner(candidate);
            }
            catch (Exception)
            {
                // A malformed PATH entry is not a reason to stop looking.
            }
        }
        return null;
    }

    public (int ExitCode, string Output) Run(IReadOnlyList<string> args, TimeSpan timeout)
    {
        try
        {
            var info = new ProcessStartInfo(AdbPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info);
            if (process is null) return (-1, "adb did not start");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "adb timed out");
            }
            Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(2));
            return (process.ExitCode, stdout.Result + stderr.Result);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

/// <summary>
/// One ADB USB session from the PC's side: the phone, the two forwards, and the
/// cable's comings and goings. Replaces the commands a person used to type:
/// <c>adb forward tcp:47655 tcp:47655</c>, <c>adb forward tcp:51821 tcp:51821</c>,
/// and starting the phone's ADB mode by hand.
///
/// Local ports are chosen by adb (<c>tcp:0</c>), so a port already taken on this
/// PC is never a failure. After an unplug the same local ports are asked for
/// again, because the tunnel client keeps dialling the address it was given.
/// </summary>
public sealed class AdbSession(IAdbRunner runner) : IDisposable
{
    /// <summary>The phone's pairing port (/shared/pairing-beacon.md).</summary>
    public const int PhonePairingPort = 47655;

    /// <summary>The phone's WireGuard-over-TCP bridge (<c>AdbBridge.DEFAULT_TCP_PORT</c>).</summary>
    public const int PhoneWgTcpPort = 51821;

    /// <summary>The intent the phone's MainActivity answers by starting an ADB session.</summary>
    public const string StartAdbAction = "io.relay.app.action.START_ADB";

    /// <summary>The phone app's activity, for <c>am start -n</c>.</summary>
    public const string PhoneActivity = "io.relay.app/.MainActivity";

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private CancellationTokenSource? _monitor;

    public string? Serial { get; private set; }
    public string? Model { get; private set; }

    /// <summary>False when this session was paired with wireless debugging, not a cable.</summary>
    public bool OverUsb { get; private set; } = true;

    /// <summary>
    /// The phone's Wi-Fi address while adb reaches it over wireless debugging;
    /// null on a cable. adb's own TCP connection goes to this address outside
    /// the tunnel, so the tunnel must leave it alone or it cuts its own bridge.
    /// </summary>
    public string? PhoneLanAddress { get; private set; }
    public int LocalPairingPort { get; private set; }
    public int LocalWgPort { get; private set; }

    /// <summary>The tunnel client's <c>-wg-tcp-bridge</c> address.</summary>
    public string WgEndpoint => $"127.0.0.1:{LocalWgPort}";

    /// <summary>True while the phone is not reachable over adb.</summary>
    public bool LinkLost { get; private set; }

    /// <summary>Raised with true when the phone drops off adb and false when it is back and forwarded.</summary>
    public event Action<bool>? LinkLostChanged;

    /// <summary>Error codes <see cref="Prepare"/> returns; the app has words for each.</summary>
    public static class Errors
    {
        public const string NoDevice = "ERR_ADB_NO_DEVICE";
        public const string Unauthorized = "ERR_ADB_UNAUTHORIZED";
        public const string Multiple = "ERR_ADB_MULTIPLE_DEVICES";
        public const string NotReady = "ERR_ADB_DEVICE_NOT_READY";
        public const string ForwardFailed = "ERR_ADB_FORWARD_FAILED";
        public const string PhoneNotListening = "ERR_ADB_PHONE_NOT_SHARING";
        public const string WirelessPairFailed = "ERR_ADB_WIRELESS_PAIR_FAILED";
        public const string WirelessConnectFailed = "ERR_ADB_WIRELESS_CONNECT_FAILED";
    }

    /// <summary>
    /// Finds the phone, starts its ADB session, waits until it listens, and
    /// forwards both ports. Returns null on success, or an error code.
    /// Blocking: call it off the UI thread.
    /// </summary>
    public string? Prepare(TimeSpan phoneStartTimeout) => Prepare(phoneStartTimeout, preferHost: null);

    /// <summary>
    /// Pairs with Android 11+ wireless debugging, then does the same forwards
    /// as a cable. <paramref name="connectPort"/> is the port on the Wireless
    /// debugging page. When it is omitted, <c>adb mdns services</c> is asked.
    /// </summary>
    public string? PairWireless(string host, int pairPort, string code, int? connectPort, TimeSpan phoneStartTimeout)
    {
        var (exit, output) = runner.Run(
            ["pair", $"{host}:{pairPort.ToString(CultureInfo.InvariantCulture)}", code],
            TimeSpan.FromSeconds(30));
        if (!AdbOutput.PairSucceeded(exit, output)) return Errors.WirelessPairFailed;

        var port = connectPort;
        if (port is null)
        {
            var (mdnsExit, mdns) = runner.Run(["mdns", "services"], CommandTimeout);
            if (mdnsExit == 0) port = AdbOutput.ParseMdnsConnectPort(mdns, host);
        }
        if (port is not null)
        {
            var (connectExit, connectOutput) = runner.Run(
                ["connect", $"{host}:{port.Value.ToString(CultureInfo.InvariantCulture)}"],
                TimeSpan.FromSeconds(20));
            if (!AdbOutput.ConnectSucceeded(connectExit, connectOutput))
            {
                var anyway = Prepare(phoneStartTimeout, host);
                return anyway == Errors.NoDevice ? Errors.WirelessConnectFailed : anyway;
            }
        }

        var prepared = Prepare(phoneStartTimeout, host);
        return prepared == Errors.NoDevice ? Errors.WirelessConnectFailed : prepared;
    }

    /// <summary>
    /// <paramref name="preferHost"/> is set after a wireless pair, so that phone
    /// is chosen even when a cable is also plugged in.
    /// </summary>
    public string? Prepare(TimeSpan phoneStartTimeout, string? preferHost)
    {
        var (exit, output) = runner.Run(["devices", "-l"], CommandTimeout);
        if (exit != 0) return Errors.NoDevice;
        var (pick, device) = AdbOutput.Choose(AdbOutput.ParseDevices(output), preferHost);
        switch (pick)
        {
            case AdbOutput.Pick.NoDevice: return Errors.NoDevice;
            case AdbOutput.Pick.Unauthorized: return Errors.Unauthorized;
            case AdbOutput.Pick.Multiple: return Errors.Multiple;
            case AdbOutput.Pick.NotReady: return Errors.NotReady;
        }
        Serial = device!.Serial;
        Model = device.Model;
        OverUsb = device.OverUsb;
        PhoneLanAddress = OverUsb ? null : AdbOutput.WirelessAddress(device.Serial, preferHost);

        // Ask the phone to start its ADB session. Harmless when it already
        // shares: the app acts on it only from Idle.
        if (!PhoneListening())
        {
            runner.Run(["-s", Serial, "shell", "am", "start", "-n", PhoneActivity, "-a", StartAdbAction], CommandTimeout);
            var deadline = DateTime.UtcNow + phoneStartTimeout;
            while (!PhoneListening())
            {
                if (DateTime.UtcNow > deadline) return Errors.PhoneNotListening;
                Thread.Sleep(500);
            }
        }

        var pairing = Forward(0, PhonePairingPort);
        var wg = Forward(0, PhoneWgTcpPort);
        if (pairing is null || wg is null)
        {
            RemoveForwards();
            return Errors.ForwardFailed;
        }
        LocalPairingPort = pairing.Value;
        LocalWgPort = wg.Value;
        LinkLost = false;
        return null;
    }

    /// <summary>Whether the phone listens on both ports, read over adb.</summary>
    public bool PhoneListening()
    {
        if (Serial is null) return false;
        var (exit, output) = runner.Run(["-s", Serial, "shell", "cat", "/proc/net/tcp", "/proc/net/tcp6"], CommandTimeout);
        return exit == 0 &&
            AdbOutput.IsListening(output, PhonePairingPort) &&
            AdbOutput.IsListening(output, PhoneWgTcpPort);
    }

    private int? Forward(int local, int remote)
    {
        if (Serial is null) return null;
        var (exit, output) = runner.Run(
            ["-s", Serial, "forward", $"tcp:{local.ToString(CultureInfo.InvariantCulture)}", $"tcp:{remote.ToString(CultureInfo.InvariantCulture)}"],
            CommandTimeout);
        if (exit != 0) return null;
        // With an explicit local port adb prints nothing; with tcp:0 it prints the port.
        return local != 0 ? local : AdbOutput.ParseAllocatedPort(output);
    }

    /// <summary>
    /// Watches the cable every <paramref name="interval"/>: a phone gone from
    /// adb is reported once, and when it is back the same local ports are
    /// forwarded again so the running tunnel client reconnects by itself.
    /// </summary>
    public void StartMonitor(TimeSpan interval)
    {
        lock (_gate)
        {
            _monitor?.Cancel();
            var cts = new CancellationTokenSource();
            _monitor = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        await Task.Delay(interval, cts.Token).ConfigureAwait(false);
                        Tick();
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, cts.Token);
        }
    }

    /// <summary>One look at the cable. Public so tests can drive it.</summary>
    public void Tick()
    {
        // Nothing to look after once the forwards are gone; re-forwarding with
        // port 0 would open new ones nobody removes.
        if (_disposed || Serial is null || LocalPairingPort == 0 || LocalWgPort == 0) return;
        var online = Online();
        if (!online && !OverUsb && AdbOutput.ParseEndpoint(Serial) is not null)
        {
            // Wireless debugging has no cable to replug. A Wi-Fi blip drops the
            // device; adb connect to the same address brings it back if the
            // phone still has Wireless debugging on.
            runner.Run(["connect", Serial], TimeSpan.FromSeconds(10));
            online = Online();
        }
        if (online && !ForwardsPresent())
        {
            // Back after an unplug, or adb's server restarted: either way the
            // forwards are gone. Ask for the same local ports again.
            online = Forward(LocalPairingPort, PhonePairingPort) is not null &&
                     Forward(LocalWgPort, PhoneWgTcpPort) is not null;
        }
        SetLinkLost(!online);
    }

    private bool Online()
    {
        var (exit, output) = runner.Run(["-s", Serial!, "get-state"], CommandTimeout);
        return exit == 0 && output.Trim().EndsWith("device", StringComparison.Ordinal);
    }

    private bool ForwardsPresent()
    {
        var (exit, output) = runner.Run(["forward", "--list"], CommandTimeout);
        if (exit != 0) return false;
        var lines = output.Split('\n').Select(l => l.Trim()).ToList();
        bool Has(int local, int remote) => lines.Any(l =>
            l.StartsWith(Serial + " ", StringComparison.Ordinal) &&
            l.EndsWith($"tcp:{local} tcp:{remote}", StringComparison.Ordinal));
        return Has(LocalPairingPort, PhonePairingPort) && Has(LocalWgPort, PhoneWgTcpPort);
    }

    private void SetLinkLost(bool lost)
    {
        if (LinkLost == lost) return;
        LinkLost = lost;
        LinkLostChanged?.Invoke(lost);
    }

    /// <summary>Removes the two forwards this session made. Safe to call twice.</summary>
    public void RemoveForwards()
    {
        if (Serial is null) return;
        if (LocalPairingPort > 0)
            runner.Run(["-s", Serial, "forward", "--remove", $"tcp:{LocalPairingPort.ToString(CultureInfo.InvariantCulture)}"], CommandTimeout);
        if (LocalWgPort > 0)
            runner.Run(["-s", Serial, "forward", "--remove", $"tcp:{LocalWgPort.ToString(CultureInfo.InvariantCulture)}"], CommandTimeout);
        LocalPairingPort = 0;
        LocalWgPort = 0;
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_gate)
        {
            _monitor?.Cancel();
            _monitor = null;
        }
        RemoveForwards();
    }

    private volatile bool _disposed;
}
