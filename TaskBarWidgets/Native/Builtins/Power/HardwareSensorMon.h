#include "BatteryPowerMonItem.h"
#include "SharedHardwarePower.h"
#pragma once


#if WINRT_USE_FLAG
class HardwareSensorMonBase :public IPluginItem {


protected:
	ValueUnitStringFormatter* _lpFormatHandler = nullptr;
	InterOpLibreHWMon::HardwareSensorDataProvider* _lpHWSensorDP = nullptr;
public:

	bool ReadyToPrint() const {
		return  _lpHWSensorDP;
	}

	bool SetDataSource(
		ValueUnitStringFormatter* lpFormatHandler,
		InterOpLibreHWMon::HardwareSensorDataProvider* lpHWSensorDP

	) {

		if (lpFormatHandler && lpHWSensorDP) {
			_lpFormatHandler = lpFormatHandler;
			_lpHWSensorDP = lpHWSensorDP;

		}
		return ReadyToPrint();
	}



	virtual const wchar_t* GetItemValueSampleText() const override {
		return GetItemValueText();
	};
};

class CPUPowerMonItem :public HardwareSensorMonBase {


public:

	virtual const wchar_t* GetItemName() const override {
		return g_data.StringRes(IDS_PLUGIN_CPU_POWER_METER_ITEM_NAME);
	};
	virtual const wchar_t* GetItemId() const override {
		return L"CPUPowerMon";
	};
	virtual const wchar_t* GetItemLableText() const override {
		return  g_data.StringRes(IDS_POWER_DISPLAY_LABEL);
	};
	virtual const wchar_t* GetItemValueText() const override;


	const wchar_t* DetailFormatItemValueText(
		const wchar_t* zero_value_alternative = nullptr,
		bool force_sign = false,
		int maximal_adaptive_decimal_places = -1,
		int fixed_decimal_places = -1,
		int value_unit_space = -1
	) const;
};


class GPUPowerMonItem :public HardwareSensorMonBase {


public:

	virtual const wchar_t* GetItemName() const override {
		return g_data.StringRes(IDS_PLUGIN_GPU_POWER_METER_ITEM_NAME);
	};
	virtual const wchar_t* GetItemId() const override {
		return L"GPUPowerMon";
	};
	virtual const wchar_t* GetItemLableText() const override {
		return  g_data.StringRes(IDS_POWER_DISPLAY_LABEL);
	};
	virtual const wchar_t* GetItemValueText() const override;
	const wchar_t* DetailFormatItemValueText(
		const wchar_t* zero_value_alternative = nullptr,
		bool force_sign = false,
		int maximal_adaptive_decimal_places = -1,
		int fixed_decimal_places = -1,
		int value_unit_space = -1
	) const;
};


class SmartPowerMeterMonItem : public HardwareSensorMonBase {
    BatteryInfoHandler* _lpBatteryInfoHandler = nullptr;
public:
    bool SetDataSource(ValueUnitStringFormatter* format, BatteryInfoHandler* battery,
        InterOpLibreHWMon::HardwareSensorDataProvider* sensors)
    {
        _lpBatteryInfoHandler = battery;
        return battery && HardwareSensorMonBase::SetDataSource(format, sensors);
    }

	virtual const wchar_t* GetItemName() const override {
		return g_data.StringRes(IDS_PLUGIN_SMART_POWER_METER_ITEM_NAME);
	};
	virtual const wchar_t* GetItemId() const override {
		return L"SmartPowerMeterMon";
	};
	virtual const wchar_t* GetItemLableText() const override {
		return  g_data.StringRes(IDS_POWER_DISPLAY_LABEL);
	};
	virtual const wchar_t* GetItemValueText() const override;
	const wchar_t* DetailFormatItemValueText(
		const wchar_t* zero_value_alternative = nullptr,
		bool force_sign = false,
		int maximal_adaptive_decimal_places = -1,
		int fixed_decimal_places = -1,
		int value_unit_space = -1
	) const;

};

#endif