using VigilWatt.Core.Hid;
using VigilWatt.Core.Models;
using VigilWatt.Core.Plugins.Rapoo;

namespace TaskBarWidgets.PeripheralHost;

// Selected profiles and field offsets adapted from evren-oct/vigil-watt
// 6be06a18510b8741f160e384764a107b79103273 (MIT, see licenses/MIT.txt).
// These describe HID channels. A shared product ID is never a physical ID.
internal static class RapooReports
{
    internal enum Frame { Vt, Mt, Key7, Key8, Key9, Gcome }

    internal sealed record Profile(Frame Format, string Model, ushort? Receiver = null, bool Wired = false)
    {
        internal string Protocol => Format switch
        {
            Frame.Vt => "status-report7", Frame.Mt => "telink-8273",
            Frame.Key9 => "ch585m", Frame.Gcome => "gcome-ap", _ => "telink-keyboard"
        };
    }

    private static readonly Dictionary<ushort, Profile> Profiles = CreateProfiles();
    private static readonly Profile LegacyMouse = new(Frame.Vt, "");

    private static Dictionary<ushort, Profile> CreateProfiles()
    {
        var profiles = new Dictionary<ushort, Profile>();
        void Pair(ushort receiver, ushort wired, string name, Frame radio, Frame usb)
        {
            profiles.Add(receiver, new(radio, name, receiver));
            profiles.Add(wired, new(usb, name, receiver, true));
        }

        void Single(ushort product, string name, Frame format) => profiles.Add(product, new(format, name));

        Single(0x4832, "VT68", Frame.Gcome);
        Pair(0x7204, 0x6204, "V700diy-75 LRV", Frame.Key7, Frame.Key7);
        Pair(0x1914, 0x4814, "A83 Air", Frame.Key8, Frame.Key8);
        Pair(0x1907, 0x4807, "V700diy-75", Frame.Key8, Frame.Key7);
        Pair(0x1906, 0x4806, "V700diy-87", Frame.Key8, Frame.Key7);
        Pair(0x1905, 0x4805, "V700diy-98", Frame.Key8, Frame.Key7);
        Pair(0x1924, 0x4824, "V700diy-98 LRV", Frame.Key8, Frame.Key7);
        Single(0x482a, "ESK900-75RT", Frame.Key9);
        Single(0x481b, "ESK900-83RT", Frame.Key9);
        Single(0x481a, "ESK900-98RT", Frame.Key9);
        Pair(0x1874, 0x4506, "MT550L", Frame.Mt, Frame.Mt);
        Pair(0x1872, 0x4504, "MT560", Frame.Mt, Frame.Mt);
        Pair(0x1876, 0x4507, "MT750 PLUS", Frame.Mt, Frame.Mt);
        Pair(0x1870, 0x4500, "MT760L", Frame.Mt, Frame.Mt);
        Pair(0x1871, 0x4503, "MT760M", Frame.Mt, Frame.Mt);
        Pair(0x1c00, 0x4c00, "MT770L", Frame.Mt, Frame.Mt);
        Single(0x464d, "ESM612ACE", Frame.Vt);
        Single(0x4681, "ESM612MAX", Frame.Vt);
        Single(0x4631, "ESM612PRO", Frame.Vt);
        Single(0x4637, "ESM622MAX", Frame.Vt);
        Single(0x4632, "ESM622PRO", Frame.Vt);
        Single(0x4633, "ESM652PRO", Frame.Vt);
        Single(0x4640, "ESM672MAX", Frame.Vt);
        Single(0x4635, "ESM672PRO", Frame.Vt);
        Pair(0x1410, 0x4610, "VT0", Frame.Vt, Frame.Vt);
        Pair(0x14a1, 0x46a1, "VT0 Air MAX", Frame.Vt, Frame.Vt);
        Pair(0x1420, 0x4620, "VT0 MAX", Frame.Vt, Frame.Vt);
        Pair(0x144a, 0x464a, "VT0 MAX MASTER", Frame.Vt, Frame.Vt);
        Pair(0x1415, 0x4615, "VT1", Frame.Vt, Frame.Vt);
        Pair(0x1444, 0x4644, "VT1 MAX", Frame.Vt, Frame.Vt);
        Pair(0x1a11, 0x4a11, "VT1 SE", Frame.Vt, Frame.Vt);
        Pair(0x1b0a, 0x4b0a, "VT1S MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x146a, 0x466a, "VT1S V2", Frame.Vt, Frame.Vt);
        Pair(0x1422, 0x4622, "VT2", Frame.Vt, Frame.Vt);
        Pair(0x1b12, 0x4b12, "VT2 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1423, 0x4623, "VT2 MAX", Frame.Vt, Frame.Vt);
        Pair(0x1475, 0x4675, "VT2 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b09, 0x4b09, "VT2 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1b21, 0x4b21, "VT2 RT MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b20, 0x4b20, "VT2 RT V2", Frame.Vt, Frame.Vt);
        Pair(0x1468, 0x4668, "VT2 V2", Frame.Vt, Frame.Vt);
        Pair(0x14a4, 0x46a4, "VT2K MAX", Frame.Vt, Frame.Vt);
        Pair(0x1b13, 0x4b13, "VT2S Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1476, 0x4676, "VT2S MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b04, 0x4b04, "VT2S MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x145d, 0x465d, "VT2S V2", Frame.Vt, Frame.Vt);
        Pair(0x1412, 0x4612, "VT3", Frame.Vt, Frame.Vt);
        Pair(0x1b0c, 0x4b0c, "VT3 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1417, 0x4617, "VT3 MAX", Frame.Vt, Frame.Vt);
        Pair(0x146d, 0x466d, "VT3 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b06, 0x4b06, "VT3 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a5, 0x46a5, "VT3 PRO V2", Frame.Vt, Frame.Vt);
        Pair(0x1462, 0x4662, "VT3 V2", Frame.Vt, Frame.Vt);
        Pair(0x1411, 0x4611, "VT3S", Frame.Vt, Frame.Vt);
        Pair(0x1b0d, 0x4b0d, "VT3S Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a2, 0x46a2, "VT3S Air Max", Frame.Vt, Frame.Vt);
        Pair(0x1421, 0x4621, "VT3S MAX", Frame.Vt, Frame.Vt);
        Pair(0x144b, 0x464b, "VT3S MAX MASTER", Frame.Vt, Frame.Vt);
        Pair(0x146e, 0x466e, "VT3S MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b07, 0x4b07, "VT3S MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a6, 0x46a6, "VT3S PRO V2", Frame.Vt, Frame.Vt);
        Single(0x1464, "Gaming Mouse", Frame.Vt);
        Single(0x4664, "Gaming Mouse", Frame.Vt);
        Pair(0x1b14, 0x4b14, "VT4 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1477, 0x4677, "VT4 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b03, 0x4b03, "VT4 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x145b, 0x465b, "VT4 V2", Frame.Vt, Frame.Vt);
        Pair(0x1451, 0x4651, "VT6", Frame.Vt, Frame.Vt);
        Pair(0x1452, 0x4652, "VT6 MAX", Frame.Vt, Frame.Vt);
        Pair(0x1413, 0x4613, "VT7", Frame.Vt, Frame.Vt);
        Pair(0x1b0e, 0x4b0e, "VT7 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1416, 0x4616, "VT7 MAX", Frame.Vt, Frame.Vt);
        Pair(0x1470, 0x4670, "VT7 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b05, 0x4b05, "VT7 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a7, 0x46a7, "VT7 PRO V2", Frame.Vt, Frame.Vt);
        Pair(0x1a00, 0x4a00, "VT7 SE", Frame.Vt, Frame.Vt);
        Pair(0x1460, 0x4660, "VT7 V2", Frame.Vt, Frame.Vt);
        Pair(0x1b0f, 0x4b0f, "VT7S Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1471, 0x4671, "VT7S MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b02, 0x4b02, "VT7S MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a8, 0x46a8, "VT7S PRO V2", Frame.Vt, Frame.Vt);
        Pair(0x1459, 0x4659, "VT7S V2", Frame.Vt, Frame.Vt);
        Pair(0x1b15, 0x4b15, "VT8 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1478, 0x4678, "VT8 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b0b, 0x4b0b, "VT8 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x146c, 0x466c, "VT8 V2", Frame.Vt, Frame.Vt);
        Pair(0x1414, 0x4614, "VT9", Frame.Vt, Frame.Vt);
        Pair(0x1b10, 0x4b10, "VT9 Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1418, 0x4618, "VT9 MAX", Frame.Vt, Frame.Vt);
        Pair(0x1473, 0x4673, "VT9 MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b08, 0x4b08, "VT9 MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14a9, 0x46a9, "VT9 PRO V2", Frame.Vt, Frame.Vt);
        Pair(0x1466, 0x4666, "VT9 V2", Frame.Vt, Frame.Vt);
        Pair(0x1b11, 0x4b11, "VT9S Air MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x1474, 0x4674, "VT9S MAX MASTER V2", Frame.Vt, Frame.Vt);
        Pair(0x1b01, 0x4b01, "VT9S MAX V2", Frame.Vt, Frame.Vt);
        Pair(0x14aa, 0x46aa, "VT9S PRO V2", Frame.Vt, Frame.Vt);
        Pair(0x1453, 0x4653, "VT9S V2", Frame.Vt, Frame.Vt);
        return profiles;
    }

    internal static Profile? Match(HidDeviceInfo info)
    {
        if (info.VendorId != RapooPlugin.RapooVid) return null;
        var size = info.InputReportLength;
        if (!Profiles.TryGetValue(info.ProductId, out var profile))
        {
            // The previously shipped decoder recognizes unknown VT products
            // only through their original 19-byte vendor collection and ID 7.
            return (info.UsagePage == 0xff00 || info.Usage == 0xff00) && size == 19 ? LegacyMouse : null;
        }

        // Both field orders have been observed in Windows preparsed data.
        bool VendorChannel(ushort usage) => (info.UsagePage == 0xff00 && info.Usage == usage) ||
            (info.Usage == 0xff00 && info.UsagePage == usage);
        bool matches = profile.Format switch
        {
            Frame.Vt => VendorChannel(2) && size is 19 or 20,
            Frame.Mt => VendorChannel(14) && size is >= 7 and <= 32,
            Frame.Key7 or Frame.Key8 => VendorChannel(14) && size is >= 10 and <= 32,
            Frame.Key9 => VendorChannel(2) && size is >= 10 and <= 32 and not 19,
            Frame.Gcome => info.UsagePage == 1 && info.Usage == 0 && size is >= 6 and <= 64,
            _ => false
        };
        return matches ? profile : null;
    }

    // Accept a cross-PID identity only if the HID serial agrees with the
    // Windows unique USB serial. A second matching receiver or cable makes
    // that evidence ambiguous, even when it exposes the same model name.
    internal static bool HasUniqueSerial(HidDeviceInfo info, string usbSerial, IReadOnlyList<HidDeviceInfo> present)
    {
        if (usbSerial.Length == 0 || Match(info)?.Receiver is null ||
            !usbSerial.Equals(Metadata.TrustworthySerial(info.SerialNumber), StringComparison.OrdinalIgnoreCase)) return false;
        return !present.Any(other => other.VendorId == info.VendorId && other.ProductId == info.ProductId &&
            !other.DevicePath.Equals(info.DevicePath, StringComparison.OrdinalIgnoreCase) &&
            usbSerial.Equals(other.SerialNumber.Trim(), StringComparison.OrdinalIgnoreCase) && Match(other) is not null);
    }

    internal static (int Percent, ChargingState Charging)? Decode(HidDeviceInfo info, byte[] data)
    {
        var profile = Match(info);
        // Windows reports the largest input length for a collection. A
        // shorter complete 0xBB status frame must not be treated as truncated.
        if (profile is null || data.Length == 0 || data.Length > info.InputReportLength) return null;
        ReadOnlySpan<byte> bytes = data;
        if (bytes[0] == 0) bytes = bytes[1..]; // Windows unnumbered input
        int level;
        var charging = ChargingState.Unknown;
        switch (profile.Format)
        {
            case Frame.Vt:
                if (bytes.Length != RapooCodec.StatusReportLength &&
                    !(bytes.Length == 20 && bytes[^1] == 0)) return null;
                if (bytes[0] != 7 && (bytes[0] != 8 || profile == LegacyMouse)) return null;
                // Reuse the reviewed status decoder for both report IDs.
                var packet = data;
                if (data[0] != RapooCodec.StatusReportId)
                {
                    packet = bytes.ToArray();
                    packet[0] = RapooCodec.StatusReportId;
                }
                var status = RapooCodec.Parse(packet);
                if (status.Kind != RapooFrameKind.Status || status.LinkDown ||
                    status.LinkMode == RapooLinkMode.Unknown) return null;
                return (status.Percent, status.ChargeFlag is 1 or 2 ? status.Charging : ChargingState.Unknown);
            case Frame.Mt:
                if (bytes.Length < 7 || bytes[0] != 0xbb || bytes[1] != 0xb0 || bytes[5] != 1) return null;
                level = bytes[6];
                break;
            case Frame.Gcome:
                if (bytes.Length < 6 || bytes[0] != 0xfa || bytes[1] != 0xfb || bytes[2] != 7 || bytes[4] > 1)
                    return null;
                level = bytes[5];
                charging = level == 100 ? ChargingState.Full :
                    bytes[4] == 1 ? ChargingState.Charging : ChargingState.Discharging;
                break;
            default:
                int offset = profile.Format switch { Frame.Key7 => 7, Frame.Key8 => 8, _ => 9 };
                if (bytes.Length <= offset || bytes[0] != 1 || bytes[1] != 0x10 || bytes[2] != 5) return null;
                level = bytes[offset];
                break;
        }
        // Zero is a transient sentinel for these reports.
        return level is >= 1 and <= 100 ? (level, charging) : null;
    }
}
