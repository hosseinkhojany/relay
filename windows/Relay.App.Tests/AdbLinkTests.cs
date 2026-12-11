using Relay.Core;
using Xunit;

namespace Relay.App.Tests;

/// <summary>
/// The ADB USB session from the PC's side: reading adb's output, choosing the
/// phone, and the forwards. A scripted runner stands in for adb.exe.
/// </summary>
public class AdbLinkTests
{
    private const string TwoDevices = """
        * daemon not running; starting now at tcp:5037
        * daemon started successfully
        List of devices attached
        R58M12345ABC           device usb:1-1 product:a30sxx model:SM_A307FN device:a30s transport_id:1
        adb-R58M999._adb-tls-connect._tcp device product:x model:Pixel_7 device:panther transport_id:2

        """;

    [Fact]
    public void Devices_are_parsed_with_their_link()
    {
        var devices = AdbOutput.ParseDevices(TwoDevices);
        Assert.Equal(2, devices.Count);
        Assert.Equal(new AdbDevice("R58M12345ABC", "device", "SM_A307FN", OverUsb: true), devices[0]);
        Assert.False(devices[1].OverUsb);
        Assert.True(devices[1].Ready);
    }

    [Fact]
    public void A_cable_wins_over_wireless_debugging()
    {
        var (pick, device) = AdbOutput.Choose(AdbOutput.ParseDevices(TwoDevices));
        Assert.Equal(AdbOutput.Pick.Ok, pick);
        Assert.Equal("R58M12345ABC", device!.Serial);
    }

    [Theory]
    [InlineData("List of devices attached\n", AdbOutput.Pick.NoDevice)]
    [InlineData("List of devices attached\nABC unauthorized usb:1-1 transport_id:3\n", AdbOutput.Pick.Unauthorized)]
    [InlineData("List of devices attached\nABC offline usb:1-1\n", AdbOutput.Pick.NotReady)]
    [InlineData("List of devices attached\nA device usb:1-1\nB device usb:1-2\n", AdbOutput.Pick.Multiple)]
    public void Problems_are_named_not_guessed(string output, AdbOutput.Pick expected)
    {
        var (pick, device) = AdbOutput.Choose(AdbOutput.ParseDevices(output));
        Assert.Equal(expected, pick);
        Assert.Null(device);
    }

    [Theory]
    [InlineData("50123\n", 50123)]
    [InlineData("\r\n50123\r\n", 50123)]
    [InlineData("error: cannot bind listener\n", null)]
    [InlineData("", null)]
    public void The_allocated_port_is_read(string output, int? expected)
    {
        Assert.Equal(expected, AdbOutput.ParseAllocatedPort(output));
    }

    [Fact]
    public void Listening_sockets_are_read_from_proc_net_tcp()
    {
        // 47655 = 0xBA27 (pairing, tcp6 any), 51821 = 0xCA6D (bridge, loopback).
        const string proc = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 0100007F:CA6D 00000000:0000 0A 00000000:00000000 00:00000000 00000000 10677        0 1
               1: 0100007F:1F90 0100007F:CA6D 01 00000000:00000000 00:00000000 00000000 10677        0 2
              sl  local_address                         remote_address                        st
               0: 00000000000000000000000000000000:BA27 00000000000000000000000000000000:0000 0A 0 0 0 0 0
            """;
        Assert.True(AdbOutput.IsListening(proc, 47655));
        Assert.True(AdbOutput.IsListening(proc, 51821));
        Assert.False(AdbOutput.IsListening(proc, 8080)); // 0x1F90 is only a local end of an established socket
    }

    [Fact]
    public void Adb_is_looked_for_in_the_usual_places()
    {
        var env = new Dictionary<string, string?>
        {
            ["ANDROID_HOME"] = @"D:\sdk",
            ["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local",
            ["PATH"] = @"C:\tools;""C:\platform tools""",
        };
        var candidates = AdbOutput.Candidates(k => env.GetValueOrDefault(k), @"C:\Relay").ToList();
        Assert.Equal(@"C:\Relay\platform-tools\adb.exe", candidates[0]);
        Assert.Contains(@"D:\sdk\platform-tools\adb.exe", candidates);
        Assert.Contains(@"C:\Users\me\AppData\Local\Android\Sdk\platform-tools\adb.exe", candidates);
        Assert.Contains(@"C:\tools\adb.exe", candidates);
        Assert.Contains(@"C:\platform tools\adb.exe", candidates);
    }

    /// <summary>A phone on a cable, as adb would describe it, with knobs for the cable.</summary>
    private sealed class FakeAdb : IAdbRunner
    {
        public readonly List<string> Calls = [];
        public bool Plugged = true;
        public bool PhoneSharing;
        public bool StartsSharingOnRequest = true;
        public readonly Dictionary<int, int> Forwards = new();
        private int _nextPort = 50100;

        public (int ExitCode, string Output) Run(IReadOnlyList<string> args, TimeSpan timeout)
        {
            var line = string.Join(' ', args);
            Calls.Add(line);
            if (line == "devices -l")
                return (0, "List of devices attached\n" + (Plugged ? "SER1 device usb:1-1 model:SM_A307FN\n" : ""));
            if (!Plugged && line.StartsWith("-s SER1", StringComparison.Ordinal))
                return (1, "error: device 'SER1' not found");
            if (line == "-s SER1 get-state") return (0, "device\n");
            if (line.StartsWith("-s SER1 shell cat /proc/net/tcp", StringComparison.Ordinal))
                return (0, PhoneSharing
                    ? "0: 0100007F:CA6D 00000000:0000 0A x\n0: 00000000000000000000000000000000:BA27 0:0 0A x\n"
                    : "");
            if (line.StartsWith("-s SER1 shell am start", StringComparison.Ordinal))
            {
                PhoneSharing = StartsSharingOnRequest;
                return (0, "Starting: Intent");
            }
            if (line.StartsWith("-s SER1 forward --remove tcp:", StringComparison.Ordinal))
            {
                Forwards.Remove(int.Parse(line["-s SER1 forward --remove tcp:".Length..]));
                return (0, "");
            }
            if (line.StartsWith("-s SER1 forward tcp:", StringComparison.Ordinal))
            {
                var parts = line.Split(' ');
                var local = int.Parse(parts[3]["tcp:".Length..]);
                var remote = int.Parse(parts[4]["tcp:".Length..]);
                var assigned = local == 0 ? _nextPort++ : local;
                Forwards[assigned] = remote;
                return (0, local == 0 ? $"{assigned}\n" : "");
            }
            if (line == "forward --list")
                return (0, string.Concat(Forwards.Select(f => $"SER1 tcp:{f.Key} tcp:{f.Value}\n")));
            return (1, "unexpected: " + line);
        }
    }

    [Fact]
    public void Prepare_starts_the_phone_and_forwards_both_ports()
    {
        var adb = new FakeAdb();
        using var session = new AdbSession(adb);

        Assert.Null(session.Prepare(TimeSpan.FromSeconds(2)));

        Assert.Contains(adb.Calls, c => c == $"-s SER1 shell am start -n {AdbSession.PhoneActivity} -a {AdbSession.StartAdbAction}");
        Assert.Equal(AdbSession.PhonePairingPort, adb.Forwards[session.LocalPairingPort]);
        Assert.Equal(AdbSession.PhoneWgTcpPort, adb.Forwards[session.LocalWgPort]);
        Assert.Equal($"127.0.0.1:{session.LocalWgPort}", session.WgEndpoint);
    }

    [Fact]
    public void A_phone_already_sharing_is_not_restarted()
    {
        var adb = new FakeAdb { PhoneSharing = true };
        using var session = new AdbSession(adb);
        Assert.Null(session.Prepare(TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain(adb.Calls, c => c.Contains("am start", StringComparison.Ordinal));
    }

    [Fact]
    public void A_phone_that_never_listens_is_an_error_and_leaves_nothing_forwarded()
    {
        var adb = new FakeAdb { StartsSharingOnRequest = false };
        using var session = new AdbSession(adb);
        Assert.Equal(AdbSession.Errors.PhoneNotListening, session.Prepare(TimeSpan.FromMilliseconds(600)));
        Assert.Empty(adb.Forwards);
    }

    [Fact]
    public void Unplugging_is_reported_and_replugging_restores_the_same_ports()
    {
        var adb = new FakeAdb { PhoneSharing = true };
        using var session = new AdbSession(adb);
        Assert.Null(session.Prepare(TimeSpan.FromSeconds(2)));
        var (pairing, wg) = (session.LocalPairingPort, session.LocalWgPort);
        var events = new List<bool>();
        session.LinkLostChanged += events.Add;

        session.Tick();
        Assert.Empty(events); // healthy: nothing to say

        adb.Plugged = false;
        adb.Forwards.Clear(); // adb drops a device's forwards when it goes
        session.Tick();
        Assert.Equal([true], events);
        Assert.True(session.LinkLost);

        adb.Plugged = true;
        session.Tick();
        Assert.Equal([true, false], events);
        Assert.Equal(AdbSession.PhonePairingPort, adb.Forwards[pairing]);
        Assert.Equal(AdbSession.PhoneWgTcpPort, adb.Forwards[wg]);
    }

    [Fact]
    public void Dispose_removes_the_forwards_and_ticks_do_nothing_after()
    {
        var adb = new FakeAdb { PhoneSharing = true };
        var session = new AdbSession(adb);
        Assert.Null(session.Prepare(TimeSpan.FromSeconds(2)));
        session.Dispose();
        Assert.Empty(adb.Forwards);

        adb.Calls.Clear();
        session.Tick();
        Assert.Empty(adb.Calls);
    }

    [Fact]
    public void No_phone_and_an_unauthorised_phone_say_so()
    {
        var none = new FakeAdb { Plugged = false };
        Assert.Equal(AdbSession.Errors.NoDevice, new AdbSession(none).Prepare(TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData("192.168.1.20:37055", "123456", "", true)]
    [InlineData("192.168.1.20:37055", "123456", "41555", true)]
    [InlineData("192.168.1.20:37055", "123456", "192.168.1.20:41555", true)]
    [InlineData("192.168.1.20", "123456", "", false)]
    [InlineData("192.168.1.20:37055", "12345", "", false)]
    [InlineData("192.168.1.20:37055", "123456", "10.0.0.2:1", false)]
    public void A_wireless_request_is_the_pairing_dialog(string address, string code, string connect, bool ok)
    {
        var parsed = AdbOutput.ParseWirelessRequest(address, code, connect);
        Assert.Equal(ok, parsed is not null);
    }

    [Fact]
    public void Mdns_connect_port_is_not_the_pairing_port()
    {
        const string mdns = """
            List of discovered mdns services
            adb-abc	_adb-tls-pairing._tcp	192.168.1.20:37055
            adb-abc	_adb-tls-connect._tcp	192.168.1.20:41555
            """;
        Assert.Equal(41555, AdbOutput.ParseMdnsConnectPort(mdns, "192.168.1.20"));
    }

    [Fact]
    public void Wireless_pairing_then_uses_that_phone_even_if_a_cable_is_plugged_in()
    {
        var adb = new ScriptedAdb();
        using var session = new AdbSession(adb);
        Assert.Null(session.PairWireless("192.168.1.20", 37055, "123456", connectPort: null, TimeSpan.FromSeconds(2)));
        Assert.Contains("pair 192.168.1.20:37055 123456", adb.Calls);
        Assert.Contains("connect 192.168.1.20:41555", adb.Calls);
        Assert.Equal("192.168.1.20:41555", session.Serial);
        Assert.False(session.OverUsb);
        Assert.Equal("192.168.1.20", session.PhoneLanAddress);
        Assert.Equal(AdbSession.PhoneWgTcpPort, adb.Forwards[session.LocalWgPort]);
    }

    [Fact]
    public void A_cable_has_no_lan_address_to_keep_open()
    {
        var adb = new FakeAdb { PhoneSharing = true };
        using var session = new AdbSession(adb);
        Assert.Null(session.Prepare(TimeSpan.FromSeconds(2)));
        Assert.True(session.OverUsb);
        Assert.Null(session.PhoneLanAddress);
    }

    [Theory]
    [InlineData("192.168.1.20:41555", null, "192.168.1.20")]
    [InlineData("192.168.1.20:41555", "10.0.0.5", "192.168.1.20")]
    [InlineData("adb-abc-xyz._adb-tls-connect._tcp", "192.168.1.20", "192.168.1.20")]
    [InlineData("adb-abc-xyz._adb-tls-connect._tcp", null, null)]
    [InlineData("emulator-5554", null, null)]
    public void The_wireless_address_comes_from_the_serial_or_the_pairing(string serial, string? paired, string? expected)
    {
        Assert.Equal(expected, AdbOutput.WirelessAddress(serial, paired));
    }

    [Fact]
    public void A_wireless_drop_is_reconnected_before_it_counts_as_lost()
    {
        var adb = new ScriptedAdb();
        using var session = new AdbSession(adb);
        Assert.Null(session.PairWireless("192.168.1.20", 37055, "123456", connectPort: 41555, TimeSpan.FromSeconds(2)));
        var (pairing, wg) = (session.LocalPairingPort, session.LocalWgPort);
        var events = new List<bool>();
        session.LinkLostChanged += events.Add;

        // A Wi-Fi blip: adb drops the device and its forwards.
        adb.Online = false;
        adb.Forwards.Clear();
        adb.Calls.Clear();
        session.Tick();

        Assert.Contains("connect 192.168.1.20:41555", adb.Calls);
        Assert.Empty(events);
        Assert.Equal(AdbSession.PhonePairingPort, adb.Forwards[pairing]);
        Assert.Equal(AdbSession.PhoneWgTcpPort, adb.Forwards[wg]);

        // Wireless debugging switched off on the phone: connect fails, and that is lost.
        adb.Online = false;
        adb.ConnectWorks = false;
        session.Tick();
        Assert.Equal([true], events);
    }

    [Fact]
    public void A_rejected_pairing_code_stops_before_any_forward()
    {
        var adb = new ScriptedAdb { PairOk = false };
        using var session = new AdbSession(adb);
        Assert.Equal(AdbSession.Errors.WirelessPairFailed,
            session.PairWireless("192.168.1.20", 37055, "000000", null, TimeSpan.FromSeconds(1)));
        Assert.DoesNotContain(adb.Calls, c => c.StartsWith("connect ", StringComparison.Ordinal));
        Assert.Empty(adb.Forwards);
    }

    [Fact]
    public void A_missing_debugging_port_asks_for_one()
    {
        var adb = new ScriptedAdb { Mdns = "" };
        using var session = new AdbSession(adb);
        Assert.Equal(AdbSession.Errors.WirelessConnectFailed,
            session.PairWireless("192.168.1.20", 37055, "123456", null, TimeSpan.FromSeconds(1)));
    }

    /// <summary>Wireless debugging as adb would answer it, with a cable also present.</summary>
    private sealed class ScriptedAdb : IAdbRunner
    {
        public readonly List<string> Calls = [];
        public readonly Dictionary<int, int> Forwards = new();
        public bool PairOk = true;
        public bool Online = true;
        public bool ConnectWorks = true;
        public string Mdns = """
            List of discovered mdns services
            adb-abc	_adb-tls-connect._tcp	192.168.1.20:41555
            """;
        private int _nextPort = 50100;
        private bool _sharing;
        private bool _connected;

        public (int ExitCode, string Output) Run(IReadOnlyList<string> args, TimeSpan timeout)
        {
            var line = string.Join(' ', args);
            Calls.Add(line);
            if (line.StartsWith("pair ", StringComparison.Ordinal))
                return PairOk ? (0, "Successfully paired to 192.168.1.20:37055\n") : (1, "Failed: wrong password\n");
            if (line == "mdns services") return (0, Mdns);
            if (line.StartsWith("connect ", StringComparison.Ordinal))
            {
                if (!ConnectWorks) return (1, "failed to connect to 192.168.1.20:41555\n");
                _connected = true;
                Online = true;
                return (0, "connected to 192.168.1.20:41555\n");
            }
            if (line == "-s 192.168.1.20:41555 get-state")
                return Online ? (0, "device\n") : (1, "error: device '192.168.1.20:41555' not found\n");
            if (line == "forward --list")
                return (0, string.Concat(Forwards.Select(f => $"192.168.1.20:41555 tcp:{f.Key} tcp:{f.Value}\n")));
            if (line == "devices -l")
                return _connected
                    ? (0, """
                        List of devices attached
                        R58M12345ABC           device usb:1-1 model:SM_A307FN
                        192.168.1.20:41555     device model:Pixel_7

                        """)
                    : (0, "List of devices attached\n");
            if (line.StartsWith("-s 192.168.1.20:41555 shell cat /proc/net/tcp", StringComparison.Ordinal))
                return (0, _sharing
                    ? "0: 0100007F:CA6D 00000000:0000 0A x\n0: 00000000000000000000000000000000:BA27 0:0 0A x\n"
                    : "");
            if (line.StartsWith("-s 192.168.1.20:41555 shell am start", StringComparison.Ordinal))
            {
                _sharing = true;
                return (0, "Starting: Intent");
            }
            if (line.StartsWith("-s 192.168.1.20:41555 forward tcp:", StringComparison.Ordinal))
            {
                var parts = line.Split(' ');
                var local = int.Parse(parts[3]["tcp:".Length..]);
                var remote = int.Parse(parts[4]["tcp:".Length..]);
                var assigned = local == 0 ? _nextPort++ : local;
                Forwards[assigned] = remote;
                return (0, local == 0 ? $"{assigned}\n" : "");
            }
            return (1, "unexpected: " + line);
        }
    }
}
