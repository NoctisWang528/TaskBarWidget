using System.Globalization;

namespace TaskBarWidgets.Contracts;

// Display-control vocabulary shared by the media service and the WinUI settings page.
// VCP code/value names follow the VESA MCCS tables used by PowerToys Power Display
// (Copyright (c) Microsoft Corporation, MIT; see THIRD-PARTY-NOTICES.md).
internal static class DisplayControlCatalog
{
    internal const int DefaultRefreshDelaySeconds = 5;
    internal const int MaximumRefreshDelaySeconds = 60;
    internal const int MaximumCustomNameLength = 40;
    internal const int MaximumProfileNameLength = 60;

    internal const byte VcpBrightness = 0x10;
    internal const byte VcpContrast = 0x12;
    internal const byte VcpColorPreset = 0x14;
    internal const byte VcpInputSource = 0x60;
    internal const byte VcpVolume = 0x62;
    internal const byte VcpPowerMode = 0xD6;

    internal static readonly byte[] ContinuousVcpCodes = [VcpBrightness, VcpContrast, VcpVolume];
    internal static readonly byte[] DiscreteVcpCodes = [VcpColorPreset, VcpInputSource, VcpPowerMode];
    internal static readonly byte[] ProbeVcpCodes =
        [VcpBrightness, VcpContrast, VcpVolume, VcpColorPreset, VcpInputSource, VcpPowerMode];

    internal static readonly int[] RotationValues = [0, 1, 2, 3];

    // Built-in monitor exclusion list (same models as PowerToys Power Display).
    internal static readonly string[] BlacklistedEdids = ["LTM2C02", "GSM7714"];

    private static readonly Dictionary<byte, string> CodeNames = new()
    {
        [0x00] = "Code Page", [0x01] = "Degauss", [0x02] = "New Control Value", [0x03] = "Soft Controls",
        [0x04] = "Restore Factory Defaults", [0x05] = "Restore Brightness and Contrast",
        [0x06] = "Restore Factory Geometry", [0x08] = "Restore Color Defaults", [0x0A] = "Restore Factory TV Defaults",
        [0x0B] = "Color Temperature Increment", [0x0C] = "Color Temperature Request", [0x0E] = "Clock",
        [0x0F] = "Color Saturation", [0x10] = "Brightness", [0x11] = "Flesh Tone Enhancement", [0x12] = "Contrast",
        [0x13] = "Backlight Control", [0x14] = "Select Color Preset", [0x16] = "Video Gain: Red",
        [0x17] = "User Color Vision Compensation", [0x18] = "Video Gain: Green", [0x1A] = "Video Gain: Blue",
        [0x1C] = "Focus", [0x1E] = "Auto Setup", [0x1F] = "Auto Color Setup", [0x20] = "Horizontal Position",
        [0x22] = "Horizontal Size", [0x24] = "Horizontal Pincushion", [0x26] = "Horizontal Pincushion Balance",
        [0x28] = "Horizontal Convergence R/B", [0x29] = "Horizontal Convergence M/G", [0x2A] = "Horizontal Linearity",
        [0x2C] = "Horizontal Linearity Balance", [0x2E] = "Gray Scale Expansion", [0x30] = "Vertical Position",
        [0x32] = "Vertical Size", [0x34] = "Vertical Pincushion", [0x36] = "Vertical Pincushion Balance",
        [0x38] = "Vertical Convergence R/B", [0x39] = "Vertical Convergence M/G", [0x3A] = "Vertical Linearity",
        [0x3C] = "Vertical Linearity Balance", [0x3E] = "Clock Phase", [0x40] = "Horizontal Parallelogram",
        [0x41] = "Vertical Parallelogram", [0x42] = "Horizontal Keystone", [0x43] = "Vertical Keystone",
        [0x44] = "Rotation", [0x46] = "Top Corner Flare", [0x48] = "Top Corner Hook", [0x4A] = "Bottom Corner Flare",
        [0x4C] = "Bottom Corner Hook", [0x52] = "Active Control", [0x54] = "Performance Preservation",
        [0x56] = "Horizontal Moire", [0x58] = "Vertical Moire", [0x59] = "6 Axis Saturation: Red",
        [0x5A] = "6 Axis Saturation: Yellow", [0x5B] = "6 Axis Saturation: Green", [0x5C] = "6 Axis Saturation: Cyan",
        [0x5D] = "6 Axis Saturation: Blue", [0x5E] = "6 Axis Saturation: Magenta", [0x60] = "Input Source",
        [0x62] = "Audio Speaker Volume", [0x63] = "Speaker Select", [0x64] = "Audio: Microphone Volume",
        [0x66] = "Ambient Light Sensor", [0x6B] = "Backlight Level: White", [0x6C] = "Video Black Level: Red",
        [0x6D] = "Backlight Level: Red", [0x6E] = "Video Black Level: Green", [0x6F] = "Backlight Level: Green",
        [0x70] = "Video Black Level: Blue", [0x71] = "Backlight Level: Blue", [0x72] = "Gamma", [0x73] = "LUT Size",
        [0x74] = "Single Point LUT Operation", [0x75] = "Block LUT Operation", [0x76] = "Remote Procedure Call",
        [0x78] = "Display Identification Data Operation", [0x7A] = "Adjust Focal Plane", [0x7C] = "Adjust Zoom",
        [0x7E] = "Trapezoid", [0x80] = "Keystone", [0x82] = "Horizontal Mirror (Flip)",
        [0x84] = "Vertical Mirror (Flip)", [0x86] = "Display Scaling", [0x87] = "Sharpness",
        [0x88] = "Velocity Scan Modulation", [0x8A] = "Color Saturation", [0x8B] = "TV Channel Up/Down",
        [0x8C] = "TV Sharpness", [0x8D] = "Audio Mute/Screen Blank", [0x8E] = "TV Contrast",
        [0x8F] = "Audio Treble", [0x90] = "Hue", [0x91] = "Audio Bass", [0x92] = "TV Black Level/Luminance",
        [0x93] = "Audio Balance L/R", [0x94] = "Audio Processor Mode", [0x95] = "Window Position(TL_X)",
        [0x96] = "Window Position(TL_Y)", [0x97] = "Window Position(BR_X)", [0x98] = "Window Position(BR_Y)",
        [0x99] = "Window Background", [0x9A] = "6 Axis Hue Control: Red", [0x9B] = "6 Axis Hue Control: Yellow",
        [0x9C] = "6 Axis Hue Control: Green", [0x9D] = "6 Axis Hue Control: Cyan", [0x9E] = "6 Axis Hue Control: Blue",
        [0x9F] = "6 Axis Hue Control: Magenta", [0xA0] = "Auto Setup On/Off", [0xA2] = "Auto Color Setup On/Off",
        [0xA4] = "Window Mask Control", [0xA5] = "Window Select", [0xA6] = "Window Size",
        [0xA7] = "Window Transparency", [0xA8] = "Window Control", [0xAA] = "Screen Orientation",
        [0xAC] = "Horizontal Frequency", [0xAE] = "Vertical Frequency", [0xB0] = "Settings",
        [0xB2] = "Flat Panel Sub-Pixel Layout", [0xB4] = "Source Timing Mode", [0xB6] = "Display Technology Type",
        [0xB7] = "Monitor Status", [0xB8] = "Packet Count", [0xB9] = "Monitor X Origin", [0xBA] = "Monitor Y Origin",
        [0xBB] = "Header Error Count", [0xBC] = "Body CRC Error Count", [0xBD] = "Client ID", [0xBE] = "Link Control",
        [0xC0] = "Display Usage Time", [0xC2] = "Display Firmware Level", [0xC4] = "Display Descriptor Length",
        [0xC5] = "Transmit Display Descriptor", [0xC6] = "Enable Display of 'Display Descriptor'",
        [0xC8] = "Display Controller Type", [0xC9] = "Display Firmware Level", [0xCA] = "OSD", [0xCC] = "OSD Language",
        [0xCD] = "Status Indicators", [0xCE] = "Auxiliary Display Size", [0xCF] = "Auxiliary Display Data",
        [0xD0] = "Output Select", [0xD2] = "Asset Tag", [0xD4] = "Stereo Video Mode", [0xD6] = "Power Mode",
        [0xD7] = "Auxiliary Power Output", [0xD8] = "Scan Mode", [0xD9] = "Image Mode", [0xDA] = "On Screen Display",
        [0xDB] = "Backlight Level: White", [0xDC] = "Display Application", [0xDD] = "Application Enable Key",
        [0xDE] = "Scratch Pad", [0xDF] = "VCP Version",
    };

    private static readonly Dictionary<byte, Dictionary<int, string>> ValueNames = new()
    {
        [VcpColorPreset] = new()
        {
            [0x01] = "sRGB", [0x02] = "原生", [0x03] = "4000K", [0x04] = "5000K", [0x05] = "6500K",
            [0x06] = "7500K", [0x07] = "8200K", [0x08] = "9300K", [0x09] = "10000K", [0x0A] = "11500K",
            [0x0B] = "用户 1", [0x0C] = "用户 2", [0x0D] = "用户 3",
        },
        [VcpInputSource] = new()
        {
            [0x01] = "VGA-1", [0x02] = "VGA-2", [0x03] = "DVI-1", [0x04] = "DVI-2",
            [0x05] = "复合视频 1", [0x06] = "复合视频 2", [0x07] = "S-Video-1", [0x08] = "S-Video-2",
            [0x09] = "调谐器-1", [0x0A] = "调谐器-2", [0x0B] = "调谐器-3", [0x0C] = "分量视频 1",
            [0x0D] = "分量视频 2", [0x0E] = "分量视频 3", [0x0F] = "DisplayPort-1", [0x10] = "DisplayPort-2",
            [0x11] = "HDMI-1", [0x12] = "HDMI-2", [0x1B] = "USB-C",
        },
        [VcpPowerMode] = new()
        {
            [0x01] = "开启", [0x02] = "待机", [0x03] = "挂起", [0x04] = "关闭 (DPM)", [0x05] = "关闭 (硬关机)",
        },
        [0x8D] = new() { [0x01] = "静音", [0x02] = "取消静音" },
        [0x62] = new() { [0x00] = "静音" },
    };

    internal static string CodeName(byte code) =>
        CodeNames.TryGetValue(code, out var name) ? name : $"VCP 0x{code:X2}";

    internal static string? BuiltInValueName(byte code, int value) =>
        ValueNames.TryGetValue(code, out var values) && values.TryGetValue(value, out var name) ? name : null;

    internal static string ValueName(byte code, int value,
        IEnumerable<(byte VcpCode, int Value, string Name, bool ApplyToAll, string TargetMonitorId)>? customMappings,
        string monitorId)
    {
        if (customMappings is not null)
        {
            string? global = null, scoped = null;
            foreach (var mapping in customMappings)
            {
                if (mapping.VcpCode != code || mapping.Value != value || string.IsNullOrWhiteSpace(mapping.Name)) continue;
                if (!mapping.ApplyToAll && string.Equals(mapping.TargetMonitorId, monitorId, StringComparison.OrdinalIgnoreCase))
                    scoped ??= mapping.Name;
                else if (mapping.ApplyToAll) global ??= mapping.Name;
            }
            if (scoped is not null) return scoped;
            if (global is not null) return global;
        }
        var builtIn = BuiltInValueName(code, value);
        if (builtIn is not null) return builtIn;
        return code == VcpInputSource ? $"Source 0x{value:X2}" : $"0x{value:X2}";
    }

    internal static string OrientationName(int orientation) => orientation switch
    {
        0 => "横向",
        1 => "纵向",
        2 => "横向（翻转）",
        3 => "纵向（翻转）",
        _ => "未知",
    };

    internal static string SettingDisplayName(string setting) => setting switch
    {
        "brightness" => "亮度",
        "contrast" => "对比度",
        "volume" => "音量",
        "inputSource" => "输入源",
        "colorTemperature" => "色温",
        "powerState" => "电源状态",
        "orientation" => "旋转",
        "refreshRate" => "刷新率",
        _ => setting,
    };

    internal static bool IsHexValue(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[2..];
        return trimmed.Length is > 0 and <= 4 &&
            int.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
