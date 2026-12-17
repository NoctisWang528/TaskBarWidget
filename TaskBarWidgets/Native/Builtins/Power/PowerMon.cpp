#include "pch.h"
#include "PowerMon.h"
#include "DataManager.h"

PowerMon::PowerMon()
{
#if WINRT_USE_FLAG
	sm_m_item.SetDataSource(&_vusf, &_bih, &_hwpdp);

	cpu_m_item.SetDataSource(&_vusf, &_hwpdp);
	gpu_m_item.SetDataSource(&_vusf, &_hwpdp);
#endif

}

PowerMon& PowerMon::Instance()
{
	// Construct only after the MFC application has initialized.
	static PowerMon instance;
	return instance;
}

IPluginItem* PowerMon::GetItem(int index)
{
	switch (index)
	{
		//Battery Status section
	case 0:
		return &b_power_m_item;
	case 1:
		return &b_cap_m_item;
	case 2:
		return &b_volt_m_item;
	case 3:
		return &b_time_m_item;
	case 4:
		return &b_percentage_m_item;
#if WINRT_USE_FLAG
		//Hardware aware section.
	case 5:
		return &sm_m_item;
	case 6:
		return &cpu_m_item;
	case 7:
		return &gpu_m_item;
#endif
	default:
		break;
	}
	return nullptr;
}

const wchar_t* PowerMon::GetTooltipInfo()
{
    const auto sample = _bih.Snapshot();
    const auto& status = sample.system;
    if (status.BatteryFlag == BATTERY_FLAG_UNKNOWN)
        return g_data.StringRes(IDS_BATTERY_INFO_UNKNOWN);
    if (!BatteryReadings::Present(status))
        return g_data.StringRes(IDS_BATTERY_NONEXISTS);

    // No tooltip is requested on normal sampling ticks. Format only for a caller.
    thread_local std::wstring text;
    std::wstringstream out;
    out << g_data.StringRes(IDS_DISCRIPTIVE_BATERY_PERCENTAGE_HEADER).GetString()
        << b_percentage_m_item.Format(sample, true) << L'\n';
    out << g_data.StringRes(IDS_DISCRIPTIVE_BATERY_POWER_HEADER).GetString()
        << b_power_m_item.Format(sample, true) << L'\n';
    out << g_data.StringRes(IDS_DISCRIPTIVE_BATERY_CAPACITY_HEADER).GetString()
        << b_cap_m_item.Format(sample, true) << L'\n';
    out << g_data.StringRes(IDS_DISCRIPTIVE_BATERY_VOLTAGE_HEADER).GetString()
        << b_volt_m_item.Format(sample, true) << L'\n';
    out << g_data.StringRes(IDS_DISCRIPTIVE_BATERY_TIME_HEADER).GetString()
        << b_time_m_item.Format(sample, true) << L'\n';
    text = out.str();
    return text.c_str();
}

void PowerMon::DataRequired()
{
    const auto status = BatteryReadings::ReadSystem();
    const bool details = _bih.Refresh(status);
    if (g_data.m_setting_data.is_dbg_mode && BatteryReadings::Present(status) && !details)
        OutputDebugStringW(L"TaskBarWidgets: battery driver details unavailable.\n");
#if WINRT_USE_FLAG
    if (g_data.m_setting_data.enable_cpu_monitor || g_data.m_setting_data.enable_gpu_monitor)
        _hwpdp.CallUpdateInfo();
#endif
}

ITMPlugin::OptionReturn PowerMon::ShowOptionsDialog(void* hParent)
{
    return ITMPlugin::OR_OPTION_UNCHANGED;
}

const wchar_t* PowerMon::GetInfo(PluginInfoIndex index)
{
    switch(index) {
    case TMI_NAME: return L"电池功耗";
    case TMI_DESCRIPTION: return L"电池功率、容量、电压与剩余时间";
    case TMI_AUTHOR: return L"AzulEterno";
    case TMI_COPYRIGHT: return L"Copyright (C) AzulEterno";
    case TMI_VERSION: return L"1.0 (built-in)";
    case TMI_URL: return L"https://github.com/AzulEterno/PowerMonPlugin-For-TrafficMonitor";
    default:return L"";
    }
}

void PowerMon::OnExtenedInfo(ExtendedInfoIndex index, const wchar_t* data)
{
	switch (index)
	{
	case ITMPlugin::EI_CONFIG_DIR:
		//从配置文件读取配置
		g_data.LoadConfig(std::wstring(data));
        if (GetFileAttributesW((std::wstring(data) + L"power.ini").c_str()) == INVALID_FILE_ATTRIBUTES) g_data.SaveConfig();

		_vusf.LoadFromSettings(g_data.m_setting_data);
#if WINRT_USE_FLAG
		_hwpdp.SyncFromSettingData(g_data.m_setting_data);
#endif
		break;
	default:
		break;
	}
}

ITMPlugin* PowerTMPluginGetInstance()
{
	return &PowerMon::Instance();
}

bool BuiltinCpuPowerEnabled() { return g_data.m_setting_data.enable_cpu_monitor; }
bool BuiltinGpuPowerEnabled() { return g_data.m_setting_data.enable_gpu_monitor; }
