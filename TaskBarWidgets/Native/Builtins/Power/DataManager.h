#pragma once
#include "pch.h"

#define g_data PowerCDataManager::Instance()

struct PowerSettingData
{
    bool is_dbg_mode{};
    bool enable_gpu_monitor{};
    bool enable_cpu_monitor{};
    int default_value_unit_space{ 1 };
    int default_max_adaptive_decimal_places{ 2 };
    CString pwr_unit_str, electric_capacity_unit_str, electric_voltage_unit_str;
    CString hour_unit_str, minute_unit_str, nan_str;
};

class PowerCDataManager
{
public:
    static PowerCDataManager& Instance();
    void LoadConfig(const std::wstring& config_dir);
    const CString& StringRes(UINT id);
    PowerSettingData m_setting_data;

private:
    PowerCDataManager() = default;
    std::map<UINT, CString> m_string_table;
};
