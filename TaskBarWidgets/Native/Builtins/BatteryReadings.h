#pragma once
#include <string_view>

// Stable taskbar identities. The settings picker groups these readings but
// preserves their independent format, label, color, order and saved key.
namespace BatteryReadings
{
    inline constexpr wchar_t System[] = L"b5R30ITQ";
    inline constexpr wchar_t Percent[] = L"BatteryPercentageMon";
    inline constexpr wchar_t Capacity[] = L"BatteryCapacityMon";

    inline constexpr const wchar_t* SourceName(std::wstring_view id)
    {
        if (id == System) return L"本机电池 · 系统样式";
        if (id == Percent) return L"本机电池 · 百分比";
        if (id == Capacity) return L"本机电池 · 剩余容量";
        return nullptr;
    }

    inline constexpr bool Present(const SYSTEM_POWER_STATUS& status)
    {
        return status.BatteryFlag != BATTERY_FLAG_UNKNOWN && !(status.BatteryFlag & BATTERY_FLAG_NO_BATTERY);
    }
}
