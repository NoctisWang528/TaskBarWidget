using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskBarWidgets.Media.Peripherals;

internal sealed record HeadsetControlDevice(string Id, string Name, string Pair, string[] Paths);

internal static class HeadsetControlDevices
{
    // Audited subset of the official 4.1.0 registry, not a claim of hardware verification.
    // Maxwell is excluded: 4.1.0's battery initialization sends a setting packet.
    // Earbuds are excluded: this CLI loses independent left/right/case roles.
    // Void V2W also wakes the headset and reads the mic. X9 is owned by the HID host.
    private enum Scale { Percent, Estimated, FourSteps, EightSteps }
    private sealed record Profile(string Family, Scale Scale);
    private static readonly Dictionary<string, Profile> Supported = Registry();

    // Each pair has exactly one admission rule, fallback name and reading scale.
    // The shipped inventory reads the same rows. IDs alone never establish identity.
    private static Dictionary<string, Profile> Registry()
    {
        var profiles = new Dictionary<string, Profile>(StringComparer.Ordinal);
        void Add(string family, Scale scale, string pairs)
        {
            var profile = new Profile(family, scale);
            foreach (var pair in pairs.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                profiles.Add(pair, profile);
        }

        Add("Logitech G533", Scale.Estimated, "046d:0a66");
        Add("Logitech G535", Scale.Estimated, "046d:0ac4");
        Add("Logitech G930", Scale.Estimated, "046d:0a1f");
        Add("Logitech G633", Scale.Estimated, "046d:0a5c");
        Add("Logitech G635", Scale.Estimated, "046d:0a89");
        Add("Logitech G933", Scale.Estimated, "046d:0a5b");
        Add("Logitech G935", Scale.Estimated, "046d:0a87");
        Add("Logitech G733", Scale.Estimated, "046d:0ab5 046d:0afe 046d:0b1f");
        Add("Logitech G PRO", Scale.Estimated, "046d:0aa7");
        Add("Logitech G PRO X", Scale.Estimated, "046d:0aaa 046d:0aba");
        Add("Logitech G PRO X 2", Scale.Estimated, "046d:0afb 046d:0afc");
        Add("Logitech G PRO X 2 LIGHTSPEED", Scale.Percent, "046d:0af7");
        Add("Logitech G522 LIGHTSPEED", Scale.Percent, "046d:0b18");
        Add("Logitech ASTRO A50", Scale.Percent, "046d:0b1c");

        Add("HyperX Cloud II Wireless", Scale.Percent, "03f0:0696 0951:1718");
        Add("HyperX Cloud Alpha Wireless", Scale.Percent, "03f0:098d");
        Add("HyperX Cloud Flight", Scale.Percent, "0951:16c4 0951:1723");
        Add("Lenovo Wireless VoIP", Scale.Percent, "17ef:a07d");
        Add("Plantronics BT600", Scale.Percent, "047f:02ee");
        Add("Sony INZONE H5", Scale.Percent, "054c:0ebf");

        Add("SteelSeries Arctis 1", Scale.Percent, "1038:12b3 1038:12b6 1038:12d7 1038:12d5");
        Add("SteelSeries Arctis 7", Scale.Percent, "1038:1260 1038:12ad 1038:1252 1038:1280");
        Add("SteelSeries Arctis 7+", Scale.Percent, "1038:220e 1038:2212 1038:2216 1038:2236");
        Add("SteelSeries Arctis 9", Scale.Estimated, "1038:12c2");
        Add("SteelSeries Arctis Nova 3P", Scale.Percent, "1038:2269 1038:226d");
        Add("SteelSeries Arctis Nova 5", Scale.Percent, "1038:2232 1038:2253");
        Add("SteelSeries Arctis Nova 7 series", Scale.Percent, "1038:22a1 1038:227e 1038:2258 1038:229e 1038:22ad 1038:22a9 1038:22a5 1038:22a7 1038:2298");
        Add("SteelSeries Arctis Nova 7 series", Scale.FourSteps, "1038:2202 1038:2206 1038:223a 1038:227a 1038:22a4 1038:220a");
        Add("SteelSeries Arctis Nova Pro Wireless", Scale.EightSteps, "1038:12e0 1038:12e5");
        Add("SteelSeries Arctis Pro Wireless", Scale.FourSteps, "1038:1290");

        Add("Corsair Virtuoso XT", Scale.Percent, "1b1c:0a64 1b1c:0a62");
        Add("Corsair Virtuoso SE", Scale.Percent, "1b1c:0a3e 1b1c:0a3d");
        Add("Corsair VOID family", Scale.Percent, "1b1c:1b1c 1b1c:1b27 1b1c:0a14 1b1c:0a16 1b1c:0a17 1b1c:0a1d 1b1c:0a1a 1b1c:1b2a 1b1c:1b23 1b1c:1b29 1b1c:0a55 1b1c:0a51 1b1c:0a52 1b1c:0a38 1b1c:0a4f 1b1c:0a2b 1b1c:0a75 1b1c:0a56");
        return profiles;
    }

    internal static string? Pair(WindowsPeripheralNode node)
    {
        foreach (var hardwareId in node.HardwareIds.Append(node.InstanceId))
        {
            var match = Regex.Match(hardwareId, @"(?:^|[\\&])VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&|$|\\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success) return (match.Groups[1].Value + ":" + match.Groups[2].Value).ToLowerInvariant();
        }
        return null;
    }

    internal static Dictionary<string, HeadsetControlDevice> Map(IReadOnlyList<WindowsPeripheralNode> nodes)
    {
        var result = new Dictionary<string, HeadsetControlDevice>(StringComparer.Ordinal);
        var keyFor = WindowsPeripheralIdentity.KeySelector(nodes);
        var members = nodes.ToLookup(n => n.Container);
        // Include every present matching node when checking ambiguity, including unknown containers.
        foreach (var pair in nodes.Where(n => n.Present).Select(n => (Node: n, Pair: Pair(n)))
            .Where(n => n.Pair is not null && Supported.ContainsKey(n.Pair)).GroupBy(n => n.Pair!))
        {
            if (pair.Any(n => n.Node.Container == Guid.Empty || n.Node.Bluetooth)) continue;
            var containers = pair.Select(n => n.Node.Container).Distinct().ToArray();
            if (containers.Length != 1) continue;
            var container = containers[0];
            var all = members[container];
            if (all.Any(n => n.BluetoothLE || WindowsPeripheralIdentity.Percentage(n.Battery).HasValue)) continue;
            if (all.Any(n => n.Present && Pair(n) is { } other && other != pair.Key && Supported.ContainsKey(other))) continue;
            var key = keyFor(pair.First().Node);
            if (key is null) continue;
            var id = PeripheralIdentity.FromKey(key);
            result[id] = new(id, all.Select(n => n.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? Supported[pair.Key].Family,
                pair.Key, pair.Select(n => n.Node.Path).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        }
        return result;
    }

    internal static PeripheralBatteryReading? Reading(string text, string pair, out bool disconnected)
    {
        disconnected = false;
        if (!Supported.TryGetValue(pair, out var profile) || text.Length > 65536 || text.Contains("Error:", StringComparison.OrdinalIgnoreCase)) return null;
        // Pin the exact standard-output grammar. JSON would silently query all INFO capabilities.
        if (Regex.Matches(text, @"(?m)^Found 1 supported device\(s\):\r?$").Count != 1 ||
            Regex.Matches(text, @"(?m)^Battery:\r?$").Count != 1 ||
            !text.Contains("[0x" + pair[..4] + ":0x" + pair[5..] + "]", StringComparison.OrdinalIgnoreCase)) return null;
        var status = Regex.Match(text, @"(?m)^\s*Status: (BATTERY_AVAILABLE|BATTERY_CHARGING|BATTERY_UNAVAILABLE)\r?$");
        if (!status.Success || status.NextMatch().Success) return null;
        if (status.Groups[1].Value == "BATTERY_UNAVAILABLE") { disconnected = true; return null; }
        var charging = status.Groups[1].Value == "BATTERY_CHARGING";
        var level = Regex.Match(text, @"(?m)^\s*Level: (-?\d{1,3})%\r?$");
        if (!level.Success || level.NextMatch().Success || !int.TryParse(level.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var percentage)) return null;
        if (percentage == -1 && charging) return new() { Charging = true };
        if (percentage is < 0 or > 100) return null;
        if (profile.Scale == Scale.FourSteps)
        {
            if (percentage % 25 != 0) return null;
            return new() { LevelText = $"{percentage / 25}/4", Charging = charging ? true : null };
        }
        if (profile.Scale == Scale.EightSteps)
        {
            var levelIndex = Enumerable.Range(0, 9).FirstOrDefault(i => i * 100 / 8 == percentage, -1);
            return levelIndex < 0 ? null : new() { LevelText = $"{levelIndex}/8", Charging = charging ? true : null };
        }
        return new() { Percentage = percentage, Charging = charging ? true : null,
            Estimated = profile.Scale == Scale.Estimated };
    }
}
