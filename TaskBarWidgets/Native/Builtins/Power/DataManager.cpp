#include "pch.h"
#include "DataManager.h"
#include "../PluginIniFile.h"

PowerCDataManager& PowerCDataManager::Instance()
{
    static PowerCDataManager instance;
    return instance;
}

void PowerCDataManager::LoadConfig(const std::wstring& config_dir)
{
    const PluginIniOptions::MonitorProfile profile(config_dir, PluginIniOptions::Monitor::Power);
    auto& data = m_setting_data;
    data.is_dbg_mode = profile.Flag("is_dbg_mode");
    data.enable_cpu_monitor = profile.Flag("enable_cpu_monitor");
    data.enable_gpu_monitor = profile.Flag("enable_gpu_monitor");
    data.default_value_unit_space = profile.Number("default_value_unit_space", 1);
    data.default_max_adaptive_decimal_places = profile.Number("default_max_adaptive_decimal_places", 2);
    data.pwr_unit_str = profile.Text("pwr_unit_str").c_str();
    data.electric_capacity_unit_str = profile.Text("electric_capacity_unit_str").c_str();
    data.electric_voltage_unit_str = profile.Text("electric_voltage_unit_str").c_str();
    data.hour_unit_str = profile.Text("hour_unit_str").c_str();
    data.minute_unit_str = profile.Text("minute_unit_str").c_str();
    data.nan_str = profile.Text("nan_str").c_str();
}

const CString& PowerCDataManager::StringRes(UINT id)
{
    auto [it, inserted] = m_string_table.try_emplace(id);
    if (inserted) it->second.LoadString(GetModuleHandleW(nullptr), id);
    return it->second;
}
