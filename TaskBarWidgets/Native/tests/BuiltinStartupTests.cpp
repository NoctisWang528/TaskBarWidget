#include <afxwin.h>
#include "../Builtins/BuiltinFeatures.h"
#include "../Builtins/BatteryReadings.h"
#include "../TrafficMonitor/resource.h"
#include <cmath>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <set>
#include <string>

// Link the production provider objects into a console process. No taskbar,
// settings files, network requests, audio changes or hardware monitor starts.
CWinApp testApplication;

void CheckBuiltinBatteryFormatting();

static bool CheckSavedBatterySettings(const std::filesystem::path& root, ITMPlugin* battery, ITMPlugin* power)
{
    if (!std::filesystem::create_directories(root)) return false;
    const auto load = [](ITMPlugin* source, const std::filesystem::path& file, const std::string& bytes) {
        if (!std::filesystem::create_directory(file.parent_path())) return false;
        std::ofstream output(file, std::ios::binary);
        output << bytes;
        output.close();
        if (!output) return false;
        source->OnExtenedInfo(ITMPlugin::EI_CONFIG_DIR, (file.parent_path().wstring() + L"\\").c_str());
        std::ifstream input(file, std::ios::binary);
        return std::string(std::istreambuf_iterator<char>(input), {}) == bytes;
    };
    using std::wstring_view;
    const bool batteryOk = load(battery, root / L"style" / L"battery.ini",
        "[config]\r\nbattery_type=2\r\nshow_percent=true ; keep\r\nshow_charging_animation=false\r\n") &&
        wstring_view(battery->GetItem(0)->GetItemValueSampleText()) == L"100%";
    const bool powerOk = load(power, root / L"units" / L"power.ini",
        "[config]\r\nsettings_altered_counter=1\r\nenable_cpu_monitor=true\r\nenable_gpu_monitor=false\r\n"
        "electric_capacity_unit_str=瓦时\r\nnan_str=暂无\r\n; untouched\r\n") &&
        BuiltinCpuPowerEnabled() && !BuiltinGpuPowerEnabled() &&
        wstring_view(power->GetItem(1)->GetItemValueSampleText()).ends_with(L"瓦时") &&
        wstring_view(power->GetItem(1)->GetItemValueText()) == L"暂无";
    const bool missingOk = load(power, root / L"partial" / L"power.ini",
        "\xef\xbb\xbf[config]\nenable_cpu_monitor=0\nenable_gpu_monitor=1\npwr_unit_str=功率\nother=unchanged\n") &&
        !BuiltinCpuPowerEnabled() && BuiltinGpuPowerEnabled() &&
        wstring_view(power->GetItem(0)->GetItemValueSampleText()).ends_with(L"功率");
    const std::wstring legacy = L"\xfeff[config]\r\nsettings_altered_counter=1\r\npwr_unit_str=旧单位\r\nother=\xd800\r\n";
    const bool wideOk = load(power, root / L"legacy" / L"power.ini",
        std::string(reinterpret_cast<const char*>(legacy.data()), legacy.size() * sizeof(wchar_t))) &&
        wstring_view(power->GetItem(0)->GetItemValueSampleText()).ends_with(L"旧单位");
    std::cout << "Builtin config roundtrip: booleans=" << batteryOk << ", utf8=" << powerOk
        << ", partial=" << missingOk << ", utf16=" << wideOk << ".\n";
    return batteryOk && powerOk && missingOk && wideOk;
}

int wmain(int argc, wchar_t** argv)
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
    if (argc != 2 || !CheckSavedBatterySettings(argv[1], battery, power)) return 18;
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
