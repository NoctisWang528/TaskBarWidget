namespace TaskBarWidgets.Media.Peripherals;

// Independently implemented from the public proximity-advertisement layout:
// https://github.com/SpriteOvO/AirPodsDesktop/blob/main/Source/Core/AppleCP.h
// https://github.com/SpriteOvO/AirPodsDesktop/blob/main/Source/Core/AppleCP.cpp
// https://github.com/librepods-org/librepods/blob/main/linux/ble/blemanager.cpp
// https://docs.rs/cidermill-apple-ble/latest/cidermill_apple_ble/struct.Advertisement.html
// Max 2 PID: https://github.com/FIocker/aap-head-tracker#compatibility
// Beats single-battery product IDs:
// https://github.com/DaniChimi/taskbar-battery/blob/f2adfaf0c5358c5980ee3503655964a94693c6cc/src/AppleEarbuds.cs
// MIT License: https://github.com/DaniChimi/taskbar-battery/blob/f2adfaf0c5358c5980ee3503655964a94693c6cc/LICENSE
// Decoding a model/battery is not proof that the advertiser is a paired device.
internal sealed record AirPodsAdvertisement(ushort Model, PeripheralBatteryReading[] Batteries)
{
    // Product labels also checked against the MIT-licensed BatteryMonitor
    // 25c2213 AirPodsProvider.cpp. Never infer the battery layout from the icon.
    internal readonly record struct Profile(string Name, string Brand, string Kind, bool SingleBattery);
    internal static Profile? ProfileFor(ushort model) => model switch
    {
        0x2002 => new("AirPods 1", "apple", "earbuds", false),
        0x200F => new("AirPods 2", "apple", "earbuds", false),
        0x2013 => new("AirPods 3", "apple", "earbuds", false),
        0x2019 => new("AirPods 4", "apple", "earbuds", false),
        0x201B => new("AirPods 4 ANC", "apple", "earbuds", false),
        0x2030 => new("AirPods (2030)", "apple", "earbuds", false),
        0x2036 => new("AirPods (2036)", "apple", "earbuds", false),
        0x200E => new("AirPods Pro", "apple", "earbuds", false),
        0x2014 => new("AirPods Pro 2", "apple", "earbuds", false),
        0x2024 => new("AirPods Pro 2 USB-C", "apple", "earbuds", false),
        0x2027 => new("AirPods Pro 3", "apple", "earbuds", false),
        0x200A => new("AirPods Max", "apple", "headset", true),
        0x201F => new("AirPods Max USB-C", "apple", "headset", true),
        0x202D => new("AirPods Max 2", "apple", "headset", true),
        0x2003 => new("Powerbeats3", "beats", "earbuds", true),
        0x2005 => new("BeatsX", "beats", "earbuds", true),
        0x2006 => new("Beats Solo3", "beats", "headset", true),
        0x2009 => new("Beats Studio3", "beats", "headset", true),
        0x200C => new("Beats Solo Pro", "beats", "headset", true),
        0x200D => new("Powerbeats 4", "beats", "earbuds", true),
        0x2010 => new("Beats Flex", "beats", "earbuds", true),
        0x2017 => new("Beats Studio Pro", "beats", "headset", true),
        0x2025 => new("Beats Solo 4", "beats", "headset", true),
        _ => null
    };

    // Input excludes company ID 0x004C. Only the 27-byte paired-mode layout
    // is supported; pairing-mode packets have different offsets. A valid frame
    // with no known levels still succeeds so callers can count ambiguous nearby
    // advertisers; callers must require a percentage before publishing a reading.
    // False always leaves result null.
    internal static bool TryParse(ReadOnlySpan<byte> data, out AirPodsAdvertisement? result)
    {
        result = null;
        if (data.Length != 27 || data[0] != 0x07 || data[1] != 0x19 || data[2] != 0x01)
            return false;

        var model = (ushort)(data[3] | (data[4] << 8));
        if (ProfileFor(model) is not { } profile) return false;

        int low = data[6] & 0x0F, high = data[6] >> 4;
        bool lowCharging = (data[7] & 0x10) != 0, highCharging = (data[7] & 0x20) != 0;
        PeripheralBatteryReading[] batteries;
        if (profile.SingleBattery)
        {
            // A single-unit headset can report in either earbud slot. Prefer
            // the low slot when present, retaining that slot's charging bit.
            batteries = [low <= 10 ? Reading("main", low, lowCharging) : Reading("main", high, highCharging)];
        }
        else
        {
            bool lowIsLeft = (data[5] & 0x20) != 0;
            batteries = [
                Reading("left", lowIsLeft ? low : high, lowIsLeft ? lowCharging : highCharging),
                Reading("right", lowIsLeft ? high : low, lowIsLeft ? highCharging : lowCharging),
                Reading("case", data[7] & 0x0F, (data[7] & 0x40) != 0)
            ];
        }

        result = new(model, batteries);
        return true;
    }

    private static PeripheralBatteryReading Reading(string role, int nibble, bool charging) => new()
    {
        Role = role,
        Percentage = nibble <= 10 ? nibble * 10 : null,
        Charging = nibble <= 10 ? charging : null,
        Estimated = nibble <= 10
    };
}
