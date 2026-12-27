using VigilWatt.Core.Hid;
using VigilWatt.Core.Models;
using VigilWatt.Core.Plugins.Asus;
using VigilWatt.Core.Plugins.Atk;
using VigilWatt.Core.Plugins.Delux;
using VigilWatt.Core.Plugins.Logitech;

namespace TaskBarWidgets.PeripheralHost;

// Pure synthetic checks, invoked only by the host's explicit self-test entry point.
internal static class AuditRegressionTests
{
    internal static void Run()
    {
        DeluxDockReadings();
        AsusOptionalCharging();
        AtkIndependentEndpoints();
        HidppFrames();
        RapooPassiveReports();
        static HidDeviceInfo Receiver(string name) => new() { DevicePath = "fixture:shared", VendorId = 0x3151,
            ProductId = 0x402d, Product = name, UsagePage = 0xffff, Usage = 2, FeatureReportLength = 65 };
        Check(HostEngine.NativeAjazzReceiver(Receiver("AJAZZ 2.4G 8K")), "ajazz_native_owner");
        Check(!HostEngine.NativeAjazzReceiver(Receiver("M5 PRO MAX")) &&
              !HostEngine.NativeAjazzReceiver(Receiver("AJAZZ 2.4G 8K Plus")), "ajazz_exact_product");
    }

    private static void Check(bool condition, string code)
    {
        if (!condition) throw new InvalidOperationException("audit_" + code);
    }

    private static void RapooPassiveReports()
    {
        static HidDeviceInfo Info(ushort pid, ushort usage, ushort bytes, ushort page = 0xff00, ushort vid = 0x24ae) =>
            new() { VendorId = vid, ProductId = pid, DevicePath = "audit:rapoo", UsagePage = page,
                Usage = usage, InputReportLength = bytes };
        static int? Level(HidDeviceInfo info, string hex) => RapooReports.Decode(info, Convert.FromHexString(hex))?.Percent;
        var plugin = new VigilWatt.Core.Plugins.Rapoo.RapooPlugin();
        var vt = Info(0x1412, 2, 19);
        var cable = Info(0x4612, 2, 19);
        var status = Convert.FromHexString("071004800C800C015E000301001246010202C8");
        Check(plugin.HostIsCandidate(vt) && !plugin.HostIsCandidate(Info(0x1412, 2, 19, 0xff01)), "rapoo_interface");
        Check(RapooReports.Match(vt) is { Receiver: 0x1412, Wired: false } &&
            RapooReports.Match(cable) is { Receiver: 0x1412, Wired: true }, "rapoo_pair_scope");
        Check(RapooReports.Match(Info(0x1464, 2, 19)) is { Receiver: null }, "rapoo_ambiguous_pair");
        static HidDeviceInfo Mouse(string path) => new() { VendorId = 0x24ae, ProductId = 0x1412,
            DevicePath = path, SerialNumber = "TEST-1234", UsagePage = 0xff00, Usage = 2, InputReportLength = 19 };
        var radio = Mouse("radio");
        Check(RapooReports.HasUniqueSerial(radio, "test-1234", [radio, cable]) &&
            !RapooReports.HasUniqueSerial(radio, "OTHER-1234", [radio]) &&
            !RapooReports.HasUniqueSerial(radio, "TEST-1234", [radio, Mouse("second")]) &&
            !RapooReports.HasUniqueSerial(vt, "TEST-1234", [vt]), "rapoo_serial_evidence");
        Check(RapooReports.Decode(vt, status) is { Percent: 94, Charging: ChargingState.Discharging }, "rapoo_vt");
        status[0] = 8; status[7] = 2;
        Check(RapooReports.Decode(vt, status) is { Percent: 94, Charging: ChargingState.Charging }, "rapoo_vt8");
        Check(RapooReports.Decode(Info(0xfffa, 2, 19), status) == null, "rapoo_no_broad_8");
        status[0] = 7;
        Check(RapooReports.Decode(Info(0xfffa, 2, 19), status)?.Percent == 94, "rapoo_original_report7");
        Check(RapooReports.Decode(Info(0x1412, 2, 20), [0, ..status])?.Percent == 94, "rapoo_windows_prefix");
        status[18] = 0x7f;
        Check(RapooReports.Decode(vt, status) == null, "rapoo_link_down");
        status[1] = 2;
        Check(RapooReports.Decode(cable, status)?.Percent == 94, "rapoo_cable_no_rf");
        status[8] = 0;
        Check(RapooReports.Decode(cable, status) == null, "rapoo_sleep_sentinel");

        Check(Level(Info(0x1874, 0xff00, 32, 14), "BBB0004006014F") == 79, "rapoo_reversed_short_status");
        Check(Level(Info(0x1874, 14, 32), "BBB000400601") == null, "rapoo_unsized_truncation");
        Check(Level(Info(0x4805, 14, 10), "000110050403FF024F") == 79, "rapoo_key7_short_status");
        Check(RapooReports.Decode(Info(0x4832, 0, 6, 1), [0xfa, 0xfb, 7, 0, 1, 100])?.Charging == ChargingState.Full,
            "rapoo_full_does_not_indicate_charging");
        var mt = Info(0x1874, 14, 7);
        Check(RapooReports.Decode(mt, Convert.FromHexString("BBB0004006014F"))
            is { Percent: 79, Charging: ChargingState.Unknown }, "rapoo_telink_mouse");
        Check(Level(mt, "BBB0004006004F") == null && Level(mt, "BBB000400601FF") == null, "rapoo_telink_invalid");
        Check(Level(Info(0x4814, 14, 10), "000110050403FF06014F") == 79, "rapoo_key8");
        Check(Level(Info(0x4805, 14, 10), "000110050403FF024F00") == 79, "rapoo_key7");
        Check(Level(Info(0x482a, 2, 11), "000110050403FF0601024F") == 79, "rapoo_key9");
        Check(Level(Info(0x482a, 2, 11), "000210050403FF0601024F") == null, "rapoo_bad_header");
        Check(Level(Info(0x4832, 0, 6, 1), "FAFB0700014F") == 79, "rapoo_vt68");
        Check(!plugin.HostIsCandidate(Info(0x4832, 0, 6, 1, 0x3837)), "rapoo_no_cross_vendor");
        Check(!plugin.HostIsCandidate(Info(0x4827, 14, 12)), "rapoo_no_base");
        foreach (var info in new[] { vt, mt, Info(0x4814, 14, 10), Info(0x4805, 14, 10), Info(0x482a, 2, 11), Info(0x4832, 0, 6, 1) })
        {
            for (int n = 0; n < info.InputReportLength; n++)
                Check(RapooReports.Decode(info, new byte[n]) == null, "rapoo_truncated");
            Check(RapooReports.Decode(info, new byte[info.InputReportLength]) == null, "rapoo_empty");
        }
    }

    private static void DeluxDockReadings()
    {
        var now = DateTimeOffset.UnixEpoch;
        string prefix = "audit:delux:" + Guid.NewGuid().ToString("N");
        byte[] Frame(byte flag, byte percent) => [3, 0x30, 0x40, flag, percent];
        var reliable = DeluxPlugin.FilterStatus(prefix + ":a", Frame(1, 41), now);
        Check(reliable is { Percent: 41, Charging: ChargingState.Discharging }, "delux_baseline");
        _ = new DeluxPlugin(); // Request-scoped recreation must not reset endpoint filter state.
        var dock = DeluxPlugin.FilterStatus(prefix.ToUpperInvariant() + ":A", Frame(3, 99), now.AddSeconds(1));
        Check(dock is { Percent: null, Charging: ChargingState.Charging }, "delux_dock_decoration");
        var other = DeluxPlugin.FilterStatus(prefix + ":b", Frame(3, 97), now.AddSeconds(1));
        Check(other.HasValue && other.Value.Percent == null
            && other.Value.Charging == ChargingState.Charging, "delux_unknown_and_isolated");
        var settling = DeluxPlugin.FilterStatus(prefix + ":a", Frame(1, 100), now.AddSeconds(2));
        Check(settling is { Percent: null, Charging: ChargingState.Discharging }, "delux_undock_settle");
        var settled = DeluxPlugin.FilterStatus(prefix + ":a", Frame(1, 53), now.AddSeconds(10));
        Check(settled is { Percent: 53 }, "delux_settle_elapsed");
        var full = DeluxPlugin.FilterStatus(prefix + ":b", Frame(2, 100), now.AddSeconds(11));
        Check(full is { Percent: 100, Charging: ChargingState.Full }, "delux_explicit_full");
        Check(DeluxPlugin.FilterStatus(prefix + ":a", Frame(0x7F, 99), now) == null,
            "delux_unknown_flag");
    }

    private static void AsusOptionalCharging()
    {
        int calls = 0;
        var missing = AsusPlugin.ReadHeadsetStatus(() => null, _ => { calls++; return ChargingState.Charging; });
        Check(missing == null && calls == 0, "asus_no_power_no_charging_query");
        var invalid = AsusPlugin.ReadHeadsetStatus(() => 101, _ => { calls++; return ChargingState.Charging; });
        Check(invalid == null && calls == 0, "asus_invalid_power");
        var reading = AsusPlugin.ReadHeadsetStatus(() => 73, percent =>
        {
            Check(percent == 73, "asus_charging_power_argument");
            calls++;
            return ChargingState.Charging;
        });
        Check(reading is { Percent: 73, Charging: ChargingState.Charging } && calls == 1,
            "asus_probe_queries_charging_once");
        var unavailable = AsusPlugin.ReadHeadsetStatus(() => 73, _ => null);
        Check(unavailable is { Percent: 73, Charging: ChargingState.Unknown }, "asus_optional_invalid");
        Check(AsusPlugin.ReadHeadsetStatus(() => 0, _ => ChargingState.Discharging)
            is { Percent: 0, Charging: ChargingState.Discharging }, "asus_zero_percent");
    }

    private static HidDeviceInfo AtkInfo(string path, ushort pid, string product,
        ushort input = 17, ushort output = 17, ushort page = 0xFF02) => new()
    {
        DevicePath = path, VendorId = 0x373B, ProductId = pid, Product = product,
        UsagePage = page, Usage = 1, InputReportLength = input, OutputReportLength = output,
    };

    private static void AtkIndependentEndpoints()
    {
        var plugin = new AtkPlugin();
        var body = AtkInfo("audit:atk:body", 0x1293, "Body A");
        var receiver = AtkInfo("audit:atk:receiver", 0x1278, "Independent receiver B");
        Check(plugin.HostIsCandidate(body) && plugin.HostIsCandidate(receiver), "atk_body_receiver_independent");
        Check(plugin.HostIsCandidate(AtkInfo("audit:atk:dynamic", 0x7777, "Unknown model")),
            "atk_dynamic_candidate_without_scan");
        Check(!plugin.HostIsCandidate(AtkInfo("audit:atk:wrong-page", 0x7777, "", page: 0xFF03)),
            "atk_usage_gate");
        Check(!plugin.HostIsCandidate(AtkInfo("audit:atk:short", 0x7777, "", input: 16)),
            "atk_minimum_caps");
        Check(!plugin.HostIsCandidate(AtkInfo("audit:atk:receiver-interference", 0x1278, "", input: 20, output: 20))
            && !plugin.HostIsCandidate(AtkInfo("audit:atk:body-interference", 0x10C7, "", input: 20, output: 20)),
            "atk_strict_known_caps");
        Check(AtkPlugin.NameFor(body) == "Body A" && AtkPlugin.NameFor(receiver) == "Independent receiver B",
            "atk_no_body_name_transfer");
        Check(AtkPlugin.NameFor(AtkInfo("audit:atk:body2", 0x1293, "Body C")) == "Body C"
            && AtkPlugin.NameFor(body) == "Body A", "atk_same_model_names_separate");
    }

    private static void HidppFrames()
    {
        byte[] request = [5, 0x1B];
        byte[] shortReply = [0x10, 1, 5, 0x1B, 73, 0, 1];
        Check(HidppIO.TryMatchResponse(shortReply, 1, request, out bool error) && !error, "hidpp_short");
        var longReply = new byte[20];
        shortReply.CopyTo(longReply, 0);
        longReply[0] = 0x11;
        Check(HidppIO.TryMatchResponse(longReply, 1, request, out error) && !error, "hidpp_long");
        for (int length = 0; length < 20; length++)
            Check(!HidppIO.TryMatchResponse(longReply.AsSpan(0, length), 1, request, out _),
                "hidpp_truncated_long_" + length);
        for (int length = 0; length < 7; length++)
            Check(!HidppIO.TryMatchResponse(shortReply.AsSpan(0, length), 1, request, out _),
                "hidpp_truncated_short_" + length);
        byte[] oversizedLong = [.. longReply, 0];
        byte[] oversizedShort = [.. shortReply, 0];
        Check(!HidppIO.IsValidFrame(oversizedLong) && !HidppIO.IsValidFrame(oversizedShort)
            && !HidppIO.IsValidFrame([0x12, 1, 5, 0x1B, 73, 0, 1]),
            "hidpp_unsupported_framing");
        Check(!HidppIO.TryMatchResponse(shortReply, 2, request, out _)
            && !HidppIO.TryMatchResponse(shortReply, 0xFE, request, out _), "hidpp_exact_device");
        Check(!HidppIO.TryMatchResponse(shortReply, 1, [6, 0x1B], out _)
            && !HidppIO.TryMatchResponse(shortReply, 1, [5, 0x1C], out _), "hidpp_feature_and_software_id");
        byte[] notification = [0x10, 1, 5, 0x10, 73, 0, 1];
        Check(!HidppIO.TryMatchResponse(notification, 1, request, out _), "hidpp_notification_not_reply");
        byte[] registerReply = [0x10, 1, 0x81, 0, 73, 0, 0];
        Check(HidppIO.TryMatchResponse(registerReply, 1, [0x81, 0], out error) && !error,
            "hidpp_register_reply_before_notification");
        foreach (byte marker in new byte[] { 0x8F, 0xFF })
        {
            byte[] failure = [0x10, 1, marker, 5, 0x1B, 1, 0];
            Check(HidppIO.TryMatchResponse(failure, 1, request, out error) && error,
                "hidpp_correlated_error_" + marker);
            Check(!HidppIO.TryMatchResponse(failure, 2, request, out _)
                && !HidppIO.TryMatchResponse(failure, 1, [6, 0x1B], out _)
                && !HidppIO.TryMatchResponse(failure, 1, [5, 0x1C], out _), "hidpp_unrelated_error_" + marker);
            Check(!HidppIO.TryMatchResponse(failure.AsSpan(0, 6), 1, request, out _),
                "hidpp_truncated_error_" + marker);
            byte[] oversizedError = [.. failure, 0];
            Check(!HidppIO.TryMatchResponse(oversizedError, 1, request, out _),
                "hidpp_oversized_error_" + marker);
            failure[5] = 0;
            Check(!HidppIO.TryMatchResponse(failure, 1, request, out _), "hidpp_invalid_error_" + marker);
        }
    }
}
