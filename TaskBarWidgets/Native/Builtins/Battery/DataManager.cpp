#include "pch.h"
#include "DataManager.h"
#include "../PluginIniFile.h"
#include "Common.h"
#include <vector>
#include <sstream>
#include <Gdiplus.h>
#pragma comment(lib,"GdiPlus.lib")


BatteryCDataManager::BatteryCDataManager()
{
    //初始化DPI
    HDC hDC = ::GetDC(HWND_DESKTOP);
    m_dpi = GetDeviceCaps(hDC, LOGPIXELSY);
    ::ReleaseDC(HWND_DESKTOP, hDC);

    //初始化GDI+
    Gdiplus::GdiplusStartupInput gdiplusStartupInput;
    GdiplusStartup(&m_gdiplusToken, &gdiplusStartupInput, NULL);
}

BatteryCDataManager::~BatteryCDataManager()
{
    for (const auto& entry : m_icons) DestroyIcon(entry.second);
    Gdiplus::GdiplusShutdown(m_gdiplusToken);
}

BatteryCDataManager& BatteryCDataManager::Instance()
{
    // Construct only after the MFC application has initialized.
    static BatteryCDataManager instance;
    return instance;
}

void BatteryCDataManager::LoadConfig(const std::wstring& config_dir)
{
    const PluginIniOptions::MonitorProfile profile(config_dir, PluginIniOptions::Monitor::Battery);
    const int style = profile.Number("battery_type", 2);
    m_setting_data.battery_type = style >= 0 && style <= 2 ? static_cast<BatteryType>(style) : BatteryType::NUMBER_BESIDE_ICON;
    m_setting_data.show_battery_in_tooltip = profile.Flag("show_battery_in_tooltip", true);
    m_setting_data.show_percent = profile.Flag("show_percent");
    m_setting_data.show_charging_animation = profile.Flag("show_charging_animation");
}

const CString& BatteryCDataManager::StringRes(UINT id)
{
    auto iter = m_string_table.find(id);
    if (iter != m_string_table.end())
    {
        return iter->second;
    }
    else
    {
        m_string_table[id].LoadString(GetModuleHandleW(nullptr), id);
        return m_string_table[id];
    }
}

void BatteryCDataManager::DPIFromWindow(CWnd* pWnd)
{
    CWindowDC dc(pWnd);
    HDC hDC = dc.GetSafeHdc();
    m_dpi = GetDeviceCaps(hDC, LOGPIXELSY);
}

int BatteryCDataManager::DPI(int pixel)
{
    return m_dpi * pixel / 96;
}

float BatteryCDataManager::DPIF(float pixel)
{
    return m_dpi * pixel / 96;
}

int BatteryCDataManager::RDPI(int pixel)
{
    return pixel * 96 / m_dpi;
}

HICON BatteryCDataManager::GetIcon(UINT id)
{
    auto iter = m_icons.find(id);
    if (iter != m_icons.end())
    {
        return iter->second;
    }
    else
    {
        HICON hIcon = (HICON)LoadImage(AfxGetInstanceHandle(), MAKEINTRESOURCE(id), IMAGE_ICON, DPI(16), DPI(16), 0);
        m_icons[id] = hIcon;
        return hIcon;
    }
}


std::wstring BatteryCDataManager::GetBatteryString(const SYSTEM_POWER_STATUS& status) const
{
    return BatteryReadings::PercentageText(status, m_setting_data.show_percent);
}

COLORREF BatteryCDataManager::GetBatteryColor(BYTE percentage) const
{
    if (percentage < 20)
        return BATTERY_COLOR_CRITICAL;
    else if (percentage < 60)
        return BATTERY_COLOR_LOW;
    else
        return BATTERY_COLOR_HIGH;
}
