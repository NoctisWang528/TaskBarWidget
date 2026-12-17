#include <afxwin.h>
#include "../Builtins/BuiltinFeatures.h"
#include "../Builtins/BatteryReadings.h"
#include "../TrafficMonitor/resource.h"
#include <cmath>
#include <iostream>
#include <set>
#include <string>

// Link the production provider objects into a console process. No taskbar,
// settings files, network requests, audio changes or hardware monitor starts.
CWinApp testApplication;
double BuiltinHardwarePower(bool, bool, bool) { return NAN; }

void CheckBuiltinBatteryFormatting();

int wmain()
{
    if (!AfxWinInit(GetModuleHandleW(nullptr), nullptr, GetCommandLineW(), SW_HIDE)) return 1;
    AfxSetResourceHandle(GetModuleHandleW(nullptr));
    // Exercise the actual compiled resources. History, ordering and info remain native.
    for (int id : { IDD_TRAFFICMONITOR_DIALOG, IDD_TASK_BAR_DIALOG, IDD_TASK_BAR_DIALOG_NOREDIRECTIONBITMAP,
        IDD_ABOUTBOX, IDD_HISTORY_TRAFFIC_DIALOG, IDD_HISTORY_TRAFFIC_LIST_DIALOG,
        IDD_HISTORY_TRAFFIC_CALENDAR_DIALOG, IDD_ICON_SELECT_DIALOG, IDD_NETWORK_INFO_DIALOG,
        IDD_MESSAGE_DIALOG, IDD_SELECT_ORDER_DIALOG })
    {
        if (!FindResourceW(nullptr, MAKEINTRESOURCEW(id), RT_DIALOG))
        {
            std::cerr << "Missing native dialog " << id << "\n";
            return 10;
        }
    }
    // Settings and built-in configuration are owned by WinUI. Do not restore the
    // former options, taskbar, general or plugin manager templates from upstream.
    for (int id : { 147, 150, 155, 332 })
    {
        if (FindResourceW(nullptr, MAKEINTRESOURCEW(id), RT_DIALOG))
        {
            std::cerr << "Legacy settings dialog " << id << " is still linked\n";
            return 11;
        }
    }

    const auto battery = BatteryTMPluginGetInstance();
    const auto power = PowerTMPluginGetInstance();
    const auto weather = WeatherTMPluginGetInstance();
    if (battery != BatteryTMPluginGetInstance() || power != PowerTMPluginGetInstance() ||
        weather != WeatherTMPluginGetInstance()) return 2;
    std::set<std::wstring> ids, sources;
    for (auto* feature : {battery, power, weather})
    {
        if (!feature || !feature->GetInfo(ITMPlugin::TMI_NAME) || !*feature->GetInfo(ITMPlugin::TMI_NAME))
        {
            std::cerr << "Missing feature name: " << (feature == battery ? "battery" : feature == power ? "power" : "weather") << "\n";
            wchar_t name[256]{};
            std::cerr << "Direct Battery resource length=" << LoadStringW(GetModuleHandleW(nullptr),40103,name,256) << "\n";
            return 3;
        }
        for (int index = 0; auto* item = feature->GetItem(index); ++index)
        {
            if (index > 16 || !item->GetItemId() || !ids.insert(item->GetItemId()).second) return 4;
            if (!item->GetItemName() || !*item->GetItemName()) return 5;
            const auto id = std::wstring_view(item->GetItemId());
            const auto source = BatteryReadings::SourceName(id);
            if (bool(source) != (id == L"b5R30ITQ" || id == L"BatteryCapacityMon" || id == L"BatteryPercentageMon")) return 12;
            if (source && (!*source || !sources.insert(source).second)) return 13;
            (void)item->GetItemValueSampleText();
        }
    }
    if (ids.size() != 10 || !ids.contains(L"b5R30ITQ") || !ids.contains(L"FxOP34Lm")) return 6;
    if (sources.size() != 3) return 14;
    SYSTEM_POWER_STATUS simulated{};
    simulated.BatteryFlag = BATTERY_FLAG_CHARGING | BATTERY_FLAG_LOW;
    if (!BatteryReadings::Present(simulated)) return 15;
    simulated.BatteryFlag = BATTERY_FLAG_NO_BATTERY;
    if (BatteryReadings::Present(simulated)) return 16;
    simulated.BatteryFlag = BATTERY_FLAG_UNKNOWN;
    if (BatteryReadings::Present(simulated)) return 17;
    CheckBuiltinBatteryFormatting();
    // Also prove the generated timestamp resource no longer resolves to the
    // legacy placeholder or drops its last character.
    HRSRC resource = FindResourceW(nullptr, MAKEINTRESOURCEW(IDR_COMPILE_TIME), L"TEXT");
    if (!resource) return 7;
    auto* data = static_cast<const char*>(LockResource(LoadResource(nullptr, resource)));
    if (!data) return 8;
    std::string timestamp(data, SizeofResource(nullptr, resource));
    std::cerr << "Timestamp resource bytes=" << timestamp.size() << " value=[" << timestamp << "]\n";
    if (timestamp.size() != 26 || timestamp[4] != '-' || timestamp[7] != '-' || timestamp[10] != ' ' || timestamp[19] != ' ') return 9;
    std::cout << "Embedded build timestamp: " << timestamp << "\n";
    std::cout << "Production built-in construction, MFC resources and display IDs passed.\n";
    return 0;
}
