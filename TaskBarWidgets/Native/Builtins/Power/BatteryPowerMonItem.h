#pragma once
#include "BatteryInfoHandler.h"
#include "DataManager.h"
#include "ValueUnitStringFormatter.h"

class BatteryPowerMonItem final : public IPluginItem
{
public:
    enum class Metric { Power, Capacity, Voltage, Time, Percent };

    BatteryPowerMonItem(Metric metric, const wchar_t* id, UINT name, UINT label,
        const ValueUnitStringFormatter& format, const BatteryInfoHandler& source)
        : metric(metric), id(id), name(name), label(label), format(format), source(source) {}

    const wchar_t* GetItemName() const override { return g_data.StringRes(name); }
    const wchar_t* GetItemId() const override { return id; }
    const wchar_t* GetItemLableText() const override { return g_data.StringRes(label); }
    const wchar_t* GetItemValueText() const override;
    const wchar_t* GetItemValueSampleText() const override;
    const wchar_t* Format(const BatteryReadings::Sample& reading, bool detailed = false) const;

private:
    Metric metric;
    const wchar_t* id;
    UINT name, label;
    const ValueUnitStringFormatter& format;
    const BatteryInfoHandler& source;
};
