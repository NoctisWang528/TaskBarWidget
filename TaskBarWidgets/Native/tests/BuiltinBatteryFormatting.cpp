#include "../Builtins/Power/BatteryPowerMonItem.h"
#include <cassert>
#include <string_view>

// Use the production formatters and device-free snapshots. Do not poll the system.
void CheckBuiltinBatteryFormatting()
{
    using Metric = BatteryPowerMonItem::Metric;
    using BatteryReadings::Sample;
    using std::wstring_view;
    ValueUnitStringFormatter format;
    BatteryInfoHandler source;
    BatteryPowerMonItem power(Metric::Power, L"power", 0, 0, format, source);
    BatteryPowerMonItem capacity(Metric::Capacity, L"capacity", 0, 0, format, source);
    BatteryPowerMonItem voltage(Metric::Voltage, L"voltage", 0, 0, format, source);
    BatteryPowerMonItem percent(Metric::Percent, L"percent", 0, 0, format, source);
    BatteryPowerMonItem time(Metric::Time, L"time", 0, 0, format, source);
    SYSTEM_POWER_STATUS status{ AC_LINE_OFFLINE, BATTERY_FLAG_LOW, 0, 0, 3600, BATTERY_LIFE_UNKNOWN };
    BATTERY_STATUS detail{ BATTERY_DISCHARGING, 42500, 12200, -18200 };
    format.SetNaNStr(L"--");
    assert(wstring_view(power.GetItemValueText()) == L"--");
    assert(!source.Refresh(BatteryReadings::UnknownStatus));
    assert(wstring_view(percent.GetItemValueText()) == L"--");
    assert(wstring_view(percent.GetItemValueSampleText()) == L"100 %");
    const Sample absolute(status, &detail);
    assert(wstring_view(power.Format(absolute)) == L"-18.2 W");
    assert(wstring_view(voltage.Format(absolute)) == L"12.2 V");
    assert(wstring_view(capacity.Format(absolute)) == L"42.5 Wh");
    assert(wstring_view(percent.Format(absolute)) == L"0 %");
    assert(wstring_view(time.Format(absolute)) == L"1H00M");

    const Sample relative(status, &detail, true);
    assert(wstring_view(power.Format(relative)) == L"--" && wstring_view(capacity.Format(relative)) == L"--");
    assert(wstring_view(voltage.Format(relative)) == L"12.2 V");
    assert(wstring_view(percent.Format(Sample(status))) == L"0 %");
    status.BatteryLifePercent = BATTERY_PERCENTAGE_UNKNOWN;
    assert(wstring_view(percent.Format(Sample(status))).find(L"255") == wstring_view::npos);
    format.SetElectricCapacityUnitStr(L"瓦时");
    format.SetDefaultUnitStrSpaceCount(0);
    assert(wstring_view(capacity.Format(absolute)) == L"42.5瓦时");
    assert(wstring_view(capacity.Format(absolute, true)) == L"42.500瓦时");
    status.BatteryFlag = BATTERY_FLAG_NO_BATTERY;
    assert(!source.Refresh(status) && wstring_view(capacity.GetItemValueText()) == L"--");
}
