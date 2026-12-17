#pragma once



#include "pch.h"

#include "BatteryPowerMonItem.h"
#include "BatteryInfoHandler.h"
#include "ValueUnitStringFormatter.h"
#include <string>
#include <PluginInterface.h>

#if WINRT_USE_FLAG
#include "SharedHardwarePower.h"
#include "HardwareSensorMon.h"
#endif



class PowerMon : public ITMPlugin
{
private:
    PowerMon() = default;

public:
	static PowerMon& Instance();
    BatteryReadings::Sample BatterySnapshot() const { return _bih.Snapshot(); }

	virtual IPluginItem* GetItem(int index) override;
	virtual const wchar_t* GetTooltipInfo() override;
	virtual void DataRequired() override;
	virtual OptionReturn ShowOptionsDialog(void* hParent) override;
	virtual const wchar_t* GetInfo(PluginInfoIndex index) override;
	virtual void OnExtenedInfo(ExtendedInfoIndex index, const wchar_t* data) override;


private:
	ValueUnitStringFormatter _vusf;
	BatteryInfoHandler _bih;

    using Metric = BatteryPowerMonItem::Metric;
    BatteryPowerMonItem b_power_m_item{ Metric::Power, L"BatteryPowerMon", IDS_PLUGIN_BATTERY_POWER_ITEM_NAME,
        IDS_POWER_DISPLAY_LABEL, _vusf, _bih };
    BatteryPowerMonItem b_percentage_m_item{ Metric::Percent, BatteryReadings::Percent, IDS_PLUGIN_BATTERY_PERCENTAGE_ITEM_NAME,
        IDS_BATTERY_DISPLAY_LABEL, _vusf, _bih };
    BatteryPowerMonItem b_cap_m_item{ Metric::Capacity, BatteryReadings::Capacity, IDS_PLUGIN_BATTERY_CAPACITY_ITEM_NAME,
        IDS_BATTERY_CAPACITY_DISPLAY_LABEL, _vusf, _bih };
    BatteryPowerMonItem b_volt_m_item{ Metric::Voltage, L"BatteryVoltageMon", IDS_PLUGIN_BATTERY_VOLTAGE_ITEM_NAME,
        IDS_BATTERY_VOLTAGE_DISPLAY_LABEL, _vusf, _bih };
    BatteryPowerMonItem b_time_m_item{ Metric::Time, L"BatteryTimeMon", IDS_PLUGIN_BATTERY_TIME_ITEM_NAME,
        IDS_BATTERY_TIME_LABEL, _vusf, _bih };
#if WINRT_USE_FLAG
    SharedHardwarePower sensors;
    using Meter = SharedHardwarePower::Meter;
    HardwarePowerItem sm_m_item{ Meter::Smart, L"SmartPowerMeterMon", IDS_PLUGIN_SMART_POWER_METER_ITEM_NAME, _vusf, sensors, _bih };
    HardwarePowerItem cpu_m_item{ Meter::Cpu, L"CPUPowerMon", IDS_PLUGIN_CPU_POWER_METER_ITEM_NAME, _vusf, sensors, _bih };
    HardwarePowerItem gpu_m_item{ Meter::Gpu, L"GPUPowerMon", IDS_PLUGIN_GPU_POWER_METER_ITEM_NAME, _vusf, sensors, _bih };
#endif

};

#ifdef __cplusplus
extern "C" {
#endif
	 ITMPlugin* PowerTMPluginGetInstance();

#ifdef __cplusplus
}
#endif
