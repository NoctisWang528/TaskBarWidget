#include <Windows.h>
#include "../Builtins/BatteryReadings.h"
#include <cassert>
#include <iostream>

int main()
{
    using namespace BatteryReadings;
    SYSTEM_POWER_STATUS power = UnknownStatus;
    BATTERY_STATUS detail{ BATTERY_DISCHARGING, 42310, 12100, -12200 };
    assert(!Present(power) && PercentageText(power, true) == L"N/A");
    assert(!Sample(power, &detail).capacityMilliwattHours);

    power.BatteryFlag = BATTERY_FLAG_LOW | BATTERY_FLAG_CHARGING;
    assert(Present(power) && PercentageText(power, true) == L"N/A");
    power.BatteryLifePercent = 0;
    assert(HasPercent(power) && PercentageText(power, false) == L"0");
    assert(PercentageText(power, true) == L"0 %");
    power.BatteryLifePercent = 100;
    assert(PercentageText(power, true) == L"100%");
    power.BatteryLifePercent = 101;
    assert(PercentageText(power, true) == L"N/A");

    power.BatteryLifePercent = 79;
    const Sample absolute(power, &detail);
    assert(absolute.capacityMilliwattHours == 42310u && absolute.rateMilliwatts == -12200 && absolute.voltageMillivolts == 12100u);
    const Sample relative(power, &detail, true);
    assert(!relative.capacityMilliwattHours && !relative.rateMilliwatts && relative.voltageMillivolts == 12100u);
    const Sample failed(power);
    assert(!failed.capacityMilliwattHours && !failed.voltageMillivolts && !failed.rateMilliwatts);
    assert(HasPercent(failed.system) && PercentageText(failed.system, true) == L"79 %");

    detail.Capacity = BATTERY_UNKNOWN_CAPACITY;
    detail.Voltage = BATTERY_UNKNOWN_VOLTAGE;
    detail.Rate = static_cast<LONG>(BATTERY_UNKNOWN_RATE);
    const Sample missing(power, &detail);
    assert(!missing.capacityMilliwattHours && !missing.voltageMillivolts && !missing.rateMilliwatts);
    detail = {};
    const Sample empty(power, &detail);
    assert(empty.capacityMilliwattHours == 0u && empty.rateMilliwatts == 0 && empty.voltageMillivolts == 0u);
    power.BatteryFlag = BATTERY_FLAG_NO_BATTERY;
    assert(!HasPercent(power) && !Sample(power, &detail).rateMilliwatts);
    power.BatteryFlag = BATTERY_FLAG_HIGH;
    assert(HasPercent(power) && Sample(power, &detail).rateMilliwatts == 0);
    std::cout << "Battery readings passed: charge, absent, unknown, relative rates, failed query and reattach.\n";
}
