#include "pch.h"
#include "HardwareSensorMon.h"

const wchar_t* HardwarePowerItem::GetItemValueText() const
{
    if (meter == Meter::Smart)
    {
        const auto reading = battery.Snapshot();
        if (reading.system.ACLineStatus == AC_LINE_OFFLINE && BatteryReadings::Present(reading.system))
        {
            if (!reading.rateMilliwatts) return format.GetNaNString();
            return Format(*reading.rateMilliwatts / 1000.0);
        }
    }
    return Format(sensors.Watts(meter));
}

const wchar_t* HardwarePowerItem::GetItemValueSampleText() const
{
    return Format(meter == Meter::Smart ? -88.8 : 88.8);
}

const wchar_t* HardwarePowerItem::Format(double watts) const
{
    if (!std::isfinite(watts)) return format.GetNaNString();
    thread_local wchar_t text[static_cast<size_t>(Meter::Smart) + 1][PrintValueStrBufferSize]{};
    auto& result = text[static_cast<size_t>(meter)];
    format.FormatPowerWattsString(result, PrintValueStrBufferSize, watts, nullptr, false, -1);
    return result;
}
