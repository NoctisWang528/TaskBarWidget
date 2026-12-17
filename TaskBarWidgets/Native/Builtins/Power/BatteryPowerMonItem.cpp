#include "pch.h"
#include "BatteryPowerMonItem.h"

const wchar_t* BatteryPowerMonItem::GetItemValueText() const
{
    return Format(source.Snapshot());
}

const wchar_t* BatteryPowerMonItem::GetItemValueSampleText() const
{
    // Reserve space even if the first monitor tick hasn't run yet.
    constexpr SYSTEM_POWER_STATUS status{ AC_LINE_OFFLINE, BATTERY_FLAG_HIGH, 100, 0, 36000, 36000 };
    constexpr BATTERY_STATUS detail{ BATTERY_DISCHARGING, 88300, 12800, -12800 };
    return Format(BatteryReadings::Sample(status, &detail));
}

const wchar_t* BatteryPowerMonItem::Format(const BatteryReadings::Sample& reading, bool detailed) const
{
    // One borrowed string per item and thread, as required by IPluginItem.
    thread_local wchar_t text[static_cast<size_t>(Metric::Percent) + 1][PrintValueStrBufferSize]{};
    auto& result = text[static_cast<size_t>(metric)];
    const auto& status = reading.system;
    const auto decimals = detailed ? 3 : -1;
    switch (metric)
    {
    case Metric::Power:
        if (!reading.rateMilliwatts) return format.GetNaNString();
        format.FormatPowerWattsStringFromMili(result, PrintValueStrBufferSize, *reading.rateMilliwatts,
            nullptr, true, -1, decimals);
        break;
    case Metric::Capacity:
        if (!reading.capacityMilliwattHours) return format.GetNaNString();
        format.FormatEnergyWattsHourStringFromMili(result, PrintValueStrBufferSize, *reading.capacityMilliwattHours,
            nullptr, false, -1, decimals);
        break;
    case Metric::Voltage:
        if (!reading.voltageMillivolts) return format.GetNaNString();
        format.FormatElectricVoltageStringFromMili(result, PrintValueStrBufferSize, *reading.voltageMillivolts,
            nullptr, false, -1, decimals);
        break;
    case Metric::Time:
    {
        if (!BatteryReadings::Present(status)) return format.GetNaNString();
        const auto seconds = status.ACLineStatus == AC_LINE_ONLINE ? status.BatteryFullLifeTime :
            status.ACLineStatus == AC_LINE_OFFLINE ? status.BatteryLifeTime : BATTERY_LIFE_UNKNOWN;
        if (seconds == BATTERY_LIFE_UNKNOWN) return format.GetNaNString();
        format.FormatTimerStringFromSeconds(result, PrintValueStrBufferSize, seconds);
        break;
    }
    case Metric::Percent:
        if (!BatteryReadings::Present(status)) return format.GetNaNString();
        if (!BatteryReadings::HasPercent(status)) return g_data.StringRes(IDS_UNKNOWN);
        format.FormatPercentageString(result, PrintValueStrBufferSize, status.BatteryLifePercent, nullptr, false, 0, 0);
        break;
    }
    return result;
}
