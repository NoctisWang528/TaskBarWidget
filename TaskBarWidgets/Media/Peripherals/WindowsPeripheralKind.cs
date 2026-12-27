using System.Text.RegularExpressions;

namespace TaskBarWidgets.Media.Peripherals;

// Presentation only. Neither the name nor the category may grant a hardware
// query, create an identity or merge two devices.
internal static partial class WindowsPeripheralKind
{
    internal static string ForGroup(WindowsPeripheralNode[] nodes) => nodes
        .Where(n => n.Kind != "unknown")
        .OrderByDescending(n => n.Bluetooth && !n.Pnp)
        .ThenBy(n => Priority(n.Kind))
        .Select(n => n.Kind).FirstOrDefault() ?? "unknown";

    private static int Priority(string kind) => kind switch
    {
        "pen" => 0, "touchpad" => 1, "remote" => 2, "mouse" => 3, "keyboard" => 4,
        "earbuds" => 5, "headset" => 6, "gamepad" => 7, "speaker" => 8,
        "microphone" => 9, "watch" => 10, "tablet" => 11, _ => 12
    };

    internal static (string Kind, bool BatteryProfile) Classify(string? name, string? category,
        string? deviceClass, uint major = 0, uint minor = 0)
    {
        if (major == 2) return ("phone", false);
        var kind = Describe(category, category: true);
        if (kind == "phone") return ("phone", false);
        var setupClass = (deviceClass ?? "").Trim('{', '}').ToLowerInvariant() switch
        {
            "4d36e96f-e325-11ce-bfc1-08002be10318" => "mouse",
            "4d36e96b-e325-11ce-bfc1-08002be10318" => "keyboard",
            "4d36e96c-e325-11ce-bfc1-08002be10318" => "audio",
            _ => ""
        };
        if (kind == "unknown")
            kind = setupClass is "mouse" or "keyboard" ? setupClass : BluetoothKind(major, minor);

        // A speaker formerly presented as a headset, or a trackpad presented as a
        // mouse, keeps its BAS eligibility. A matching display name alone never
        // initiates a GATT query. A battery property or BAS node is sufficient too.
        var batteryProfile = kind is "mouse" or "keyboard" or "headset" or "earbuds" or "gamepad" or "pen" ||
            major == 4 || major == 5 && (minor & 0x30) != 0 ||
            setupClass.Length != 0 ||
            category?.Contains("Audio", StringComparison.OrdinalIgnoreCase) == true;
        if (kind is not ("unknown" or "headset" or "keyboard" or "mouse")) return (kind, batteryProfile);
        var hint = Describe(name, category: false);
        var display = kind switch
        {
            "unknown" => hint,
            "headset" when hint is "earbuds" or "speaker" or "microphone" or "gamepad" => hint,
            "mouse" or "keyboard" when hint is "pen" or "touchpad" or "remote" => hint,
            _ => kind
        };
        return (display, batteryProfile);
    }

    // Bluetooth Minor Class values are interpreted within their major class.
    // Keyboards and pointing devices carry a separate two-bit capability mask.
    private static string BluetoothKind(uint major, uint minor) => major switch
    {
        4 when minor is 1 or 2 or 6 => "headset",
        4 when minor == 4 => "microphone",
        4 when minor == 5 => "speaker",
        5 when (minor & 15) is 1 or 2 => "gamepad",
        5 when (minor & 15) == 3 => "remote",
        5 when (minor & 15) == 5 => "tablet",
        5 when (minor & 15) == 7 => "pen",
        5 when (minor & 0x30) == 0x10 => "keyboard",
        5 when (minor & 0x30) == 0x20 => "mouse",
        7 when minor == 1 => "watch",
        _ => "unknown"
    };

    // Admit model-number suffixes such as Buds2 and Mic2. "Open" and
    // "Watchdog" do not imply a pen or watch. Chinese labels need no spaces.
    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    private static string Describe(string? value, bool category)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown";
        var text = value.ToLowerInvariant();
        // Categories may list several roles, in any order. A phone always wins.
        if (category)
        {
            if (text.Contains("手机") || text.Contains("手機")) return "phone";
            if (text.Contains("phone"))
                foreach (var item in Words().EnumerateMatches(text))
                    if (text.AsSpan(item.Index, item.Length) is "phone" or "smartphone" or "telephone" or "cellphone" or "mobilephone")
                        return "phone";
        }
        string? result = null;
        ReadOnlySpan<char> previous = [];
        foreach (var match in Words().EnumerateMatches(text))
        {
            var token = text.AsSpan(match.Index, match.Length);
            while (!token.IsEmpty && char.IsAsciiDigit(token[^1])) token = token[..^1];
            switch (token)
            {
                case "airpods" when text.Contains("airpods max"): return "headset";
                case "earbud" or "earbuds" or "airpods" or "freebuds" or "earpods" or "buds": return "earbuds";
                case "headphones" or "headphone" or "headsets" or "headset" or "earphones" or "earphone": result = "headset"; break;
                case "touchpad" or "touchpads" or "trackpad" or "trackpads": return "touchpad";
                case "pad" when previous is "touch" or "track": return "touchpad";
                case "remotecontrol": return "remote";
                case "remote" or "remotes" when (category ? previous is "input" or "hid" : !text.Contains("desktop")):
                    return "remote";
                case "mouse" or "mice" or "trackball" or "trackballs": result ??= "mouse"; break;
                case "keyboard" or "keyboards": result ??= "keyboard"; break;
                case "microphone" or "microphones" or "mic" or "mics": result ??= "microphone"; break;
                case "speaker" or "speakers" or "loudspeaker" or "loudspeakers" or "soundbar" or "speakerphone":
                    result ??= "speaker"; break;
                case "watch" or "watches" or "smartwatch" or "smartwatches": result ??= "watch"; break;
                case "slate" or "tablet" or "tablets" or "ipad": result = "tablet"; break;
                case "pen" or "pens" or "pencil" or "stylus" or "styluses": result = "pen"; break;
                case "gamepad" or "gamepads" or "joystick" or "joysticks" or "xbox" or "dualsense" or "dualshock":
                    result = "gamepad"; break;
                case "controller" when previous is "wireless" or "game" or "gaming": result ??= "gamepad"; break;
            }
            previous = token;
        }
        if (text.Contains("耳夹") || text.Contains("耳夾") || text.Contains("入耳")) return "earbuds";
        if (text.Contains("耳机") || text.Contains("耳機") || text.Contains("耳麦") || text.Contains("耳麥")) return "headset";
        if (text.Contains("触控板") || text.Contains("觸控板") || text.Contains("触摸板") || text.Contains("觸摸板")) return "touchpad";
        if (text.Contains("手写笔") || text.Contains("手寫筆") || text.Contains("触控笔") || text.Contains("觸控筆")) return "pen";
        if (text.Contains("手柄")) return "gamepad";
        if (text.Contains("键盘") || text.Contains("鍵盤")) return "keyboard";
        if (text.Contains("鼠标") || text.Contains("滑鼠")) return "mouse";
        if (text.Contains("音箱") || text.Contains("音响") || text.Contains("音響") || text.Contains("扬声器") || text.Contains("揚聲器")) return "speaker";
        if (text.Contains("麦克风") || text.Contains("麥克風") || text.Contains("话筒") || text.Contains("話筒")) return "microphone";
        if (text.Contains("遥控器") || text.Contains("遙控器")) return "remote";
        if (text.Contains("手表") || text.Contains("手錶") || text.Contains("腕表") || text.Contains("腕錶")) return "watch";
        if (text.Contains("平板") || text.Contains("数位板") || text.Contains("數位板")) return "tablet";
        return result ?? "unknown";
    }
}
