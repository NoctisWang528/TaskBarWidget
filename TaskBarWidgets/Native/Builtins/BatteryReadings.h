#pragma once
#include <Windows.h>
#include <poclass.h>
#include <optional>
#include <string>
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

    inline constexpr SYSTEM_POWER_STATUS UnknownStatus{ AC_LINE_UNKNOWN, BATTERY_FLAG_UNKNOWN,
        BATTERY_PERCENTAGE_UNKNOWN, 0, BATTERY_LIFE_UNKNOWN, BATTERY_LIFE_UNKNOWN };

    inline SYSTEM_POWER_STATUS ReadSystem()
    {
        SYSTEM_POWER_STATUS status{};
        return GetSystemPowerStatus(&status) ? status : UnknownStatus;
    }

    inline constexpr bool Present(const SYSTEM_POWER_STATUS& status)
    {
        return status.BatteryFlag != BATTERY_FLAG_UNKNOWN && !(status.BatteryFlag & BATTERY_FLAG_NO_BATTERY);
    }

    inline constexpr bool HasPercent(const SYSTEM_POWER_STATUS& status)
    {
        return Present(status) && status.BatteryLifePercent <= 100;
    }

    inline std::wstring PercentageText(const SYSTEM_POWER_STATUS& status, bool suffix)
    {
        if (!HasPercent(status)) return L"N/A";
        auto text = std::to_wstring(status.BatteryLifePercent);
        if (suffix) text += status.BatteryLifePercent < 100 ? L" %" : L"%";
        return text;
    }

    // Per-device units are independent of the system percentage. Never carry
    // over details from the previous poll, including after a battery change.
    struct Sample
    {
        SYSTEM_POWER_STATUS system;
        std::optional<ULONG> capacityMilliwattHours, voltageMillivolts;
        std::optional<LONG> rateMilliwatts;

        explicit Sample(SYSTEM_POWER_STATUS status = UnknownStatus, const BATTERY_STATUS* reading = nullptr, bool relative = false)
            : system(status)
        {
            if (!reading || !Present(status)) return;
            if (reading->Voltage != BATTERY_UNKNOWN_VOLTAGE) voltageMillivolts = reading->Voltage;
            if (relative) return;
            if (reading->Capacity != BATTERY_UNKNOWN_CAPACITY) capacityMilliwattHours = reading->Capacity;
            if (reading->Rate != static_cast<LONG>(BATTERY_UNKNOWN_RATE)) rateMilliwatts = reading->Rate;
        }
    };
}

namespace BatteryReadings { Sample Latest(); }
