#pragma once
#include "BatteryInfoHandler.h"
#include "SharedHardwarePower.h"
#include "ValueUnitStringFormatter.h"

class HardwarePowerItem final : public IPluginItem
{
public:
    using Meter = SharedHardwarePower::Meter;
    HardwarePowerItem(Meter meter, const wchar_t* id, UINT name, const ValueUnitStringFormatter& format,
        const SharedHardwarePower& sensors, const BatteryInfoHandler& battery)
        : meter(meter), id(id), name(name), format(format), sensors(sensors), battery(battery) {}

    const wchar_t* GetItemName() const override { return g_data.StringRes(name); }
    const wchar_t* GetItemId() const override { return id; }
    const wchar_t* GetItemLableText() const override { return g_data.StringRes(IDS_POWER_DISPLAY_LABEL); }
    const wchar_t* GetItemValueText() const override;
    const wchar_t* GetItemValueSampleText() const override;

private:
    const wchar_t* Format(double watts) const;
    Meter meter;
    const wchar_t* id;
    UINT name;
    const ValueUnitStringFormatter& format;
    const SharedHardwarePower& sensors;
    const BatteryInfoHandler& battery;
};
