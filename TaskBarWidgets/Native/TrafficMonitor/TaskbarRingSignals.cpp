// Self-contained, no-PCH reader for the optional status-ring data sources.
// The caller (an existing monitor worker) invokes ReadSignals once per tick.
// No threads are created here and no system settings are modified.

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <combaseapi.h>
#include <mmdeviceapi.h>
#include <imm.h>
#pragma comment(lib, "imm32.lib")
#pragma comment(lib, "user32.lib")
#include <endpointvolume.h>
#include <functiondiscoverykeys_devpkey.h>
#include <propsys.h>
#include <propvarutil.h>
#include <roapi.h>
#include <powersetting.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Networking.Connectivity.h>
#include <winrt/Windows.Networking.NetworkOperators.h>

#include "TaskbarRingSignals.h"

#include <cstdint>
#include <cwchar>
#include <string>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "powrprof.lib")
#pragma comment(lib, "windowsapp.lib")

namespace
{
    constexpr std::uint32_t kInterfaceEthernet = 6;   // IF_TYPE_ETHERNET_CSMACD
    constexpr std::uint32_t kInterfaceIeee80211 = 71; // IF_TYPE_IEEE80211
    constexpr std::uint32_t kInterfaceWwan = 243;     // IF_TYPE_WWANPP
    constexpr std::uint32_t kInterfaceWwan2 = 244;    // IF_TYPE_WWANPP2

    // Legacy "High performance" plan GUID (GUID_MIN_POWER_SAVINGS). Kept inline
    // so this no-PCH translation unit has no external GUID-symbol dependency.
    const GUID kHighPerformanceScheme{ 0x8c5e7fda, 0xe8bf, 0x4a96,
        { 0x9a, 0x85, 0xa6, 0xe2, 0x3a, 0x8c, 0x63, 0x5c } };

    // RoInitialize covers both Core Audio COM and the network profile API.
    // Both S_FALSE and S_OK must be balanced, even on a pre-initialized worker.
    struct Apartment
    {
        const HRESULT hr = ::RoInitialize(RO_INIT_MULTITHREADED);
        ~Apartment() { if (SUCCEEDED(hr)) ::RoUninitialize(); }
        bool Ready() const { return SUCCEEDED(hr) || hr == RPC_E_CHANGED_MODE; }
    };

    wchar_t AsciiLower(wchar_t c) noexcept
    {
        if (c >= L'A' && c <= L'Z') return static_cast<wchar_t>(c + (L'a' - L'A'));
        return c;
    }

    bool StartsWith(const wchar_t* text, const wchar_t* prefix) noexcept
    {
        if (!text || !prefix) return false;
        while (*prefix)
        {
            if (AsciiLower(*text) != AsciiLower(*prefix)) return false;
            ++text;
            ++prefix;
        }
        return true;
    }

    bool ContainsIgnoreCase(const wchar_t* text, const wchar_t* needle) noexcept
    {
        if (!text || !needle) return false;
        const std::size_t count = std::wcslen(needle);
        for (const wchar_t* p = text; *p; ++p)
        {
            if (std::wcslen(p) < count) break;
            bool equal = true;
            for (std::size_t i = 0; i < count; ++i)
            {
                if (AsciiLower(p[i]) != AsciiLower(needle[i])) { equal = false; break; }
            }
            if (equal) return true;
        }
        return false;
    }

    // Bluetooth audio endpoints enumerate under BTHENUM / BTHHFENUM /
    // BTHLEDEVICE / BTH. The device description is a localized fallback.
    bool IsBluetoothAudio(const wchar_t* instanceId, const wchar_t* deviceDesc) noexcept
    {
        if (instanceId && StartsWith(instanceId, L"BTH")) return true;
        if (deviceDesc && ContainsIgnoreCase(deviceDesc, L"Bluetooth")) return true;
        return false;
    }

    void ReadAudio(TaskbarStatusRing::Signals& result)
    {
        winrt::com_ptr<IMMDeviceEnumerator> enumerator;
        HRESULT hr = ::CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
            __uuidof(IMMDeviceEnumerator), enumerator.put_void());
        if (FAILED(hr) || !enumerator) return;

        winrt::com_ptr<IMMDevice> device;
        if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, device.put())) || !device) return;

        winrt::com_ptr<IAudioEndpointVolume> endpoint;
        if (SUCCEEDED(device->Activate(__uuidof(IAudioEndpointVolume), CLSCTX_ALL, nullptr,
            endpoint.put_void())) && endpoint)
        {
            float scalar = 0.0f;
            if (SUCCEEDED(endpoint->GetMasterVolumeLevelScalar(&scalar)))
            {
                int percent = static_cast<int>(scalar * 100.0f + 0.5f);
                if (percent < 0) percent = 0;
                else if (percent > 100) percent = 100;
                result.volume = percent;
            }
            BOOL muted = FALSE;
            if (SUCCEEDED(endpoint->GetMute(&muted))) result.muted = (muted != FALSE);
        }

        winrt::com_ptr<IPropertyStore> store;
        if (SUCCEEDED(device->OpenPropertyStore(STGM_READ, store.put())) && store)
        {
            PROPVARIANT value;

            ::PropVariantInit(&value);
            if (SUCCEEDED(store->GetValue(PKEY_Device_FriendlyName, &value)) &&
                value.vt == VT_LPWSTR && value.pwszVal)
                result.audioName = value.pwszVal;
            ::PropVariantClear(&value);

            std::wstring instanceId;
            ::PropVariantInit(&value);
            if (SUCCEEDED(store->GetValue(PKEY_Device_InstanceId, &value)) &&
                value.vt == VT_LPWSTR && value.pwszVal)
                instanceId = value.pwszVal;
            ::PropVariantClear(&value);

            std::wstring deviceDesc;
            ::PropVariantInit(&value);
            if (SUCCEEDED(store->GetValue(PKEY_Device_DeviceDesc, &value)) &&
                value.vt == VT_LPWSTR && value.pwszVal)
                deviceDesc = value.pwszVal;
            ::PropVariantClear(&value);

            result.bluetoothAudio = IsBluetoothAudio(instanceId.c_str(), deviceDesc.c_str());
        }
    }

    void ReadNetwork(TaskbarStatusRing::Signals& result) noexcept
    {
        using namespace winrt::Windows::Networking::Connectivity;
        try
        {
            const auto profile = NetworkInformation::GetInternetConnectionProfile();
            if (!profile)
            {
                result.network = TaskbarStatusRing::Frame::Offline;
                return;
            }
            const auto level = profile.GetNetworkConnectivityLevel();
            if (level == NetworkConnectivityLevel::None)
            {
                result.network = TaskbarStatusRing::Frame::Offline;
                return;
            }

            const auto adapter = profile.NetworkAdapter();
            const std::uint32_t type = adapter ? adapter.IanaInterfaceType() : 0u;
            switch (type)
            {
            case kInterfaceEthernet:
                result.network = TaskbarStatusRing::Frame::Wired;
                break;
            case kInterfaceIeee80211:
            {
                result.network = TaskbarStatusRing::Frame::Wireless;
                if (const auto bars = profile.GetSignalBars())
                    result.wifi = static_cast<int>(bars.Value()) * 20;
                break;
            }
            case kInterfaceWwan:
            case kInterfaceWwan2:
                // Cellular is a mobile link and has no Wi-Fi signal bars.
                result.network = TaskbarStatusRing::Frame::Hotspot;
                break;
            default:
                result.network = TaskbarStatusRing::Frame::Unknown;
                break;
            }
            if (level == NetworkConnectivityLevel::LocalAccess || level == NetworkConnectivityLevel::ConstrainedInternetAccess)
                result.network = TaskbarStatusRing::Frame::AdHoc;

            // Not all editions expose tethering. A denied capability leaves the
            // underlying link intact. This never changes hotspot state.
            using namespace winrt::Windows::Networking::NetworkOperators;
            if (NetworkOperatorTetheringManager::GetTetheringCapabilityFromConnectionProfile(profile) == TetheringCapability::Enabled &&
                NetworkOperatorTetheringManager::CreateFromConnectionProfile(profile).TetheringOperationalState() == TetheringOperationalState::On)
                result.network = TaskbarStatusRing::Frame::Sharing;
        }
        catch (...)
        {
            result.network = TaskbarStatusRing::Frame::Unknown;
        }
    }

    bool IsBestPerformanceOverlay(const wchar_t* value) noexcept
    {
        if (!value) return false;
        static constexpr wchar_t kBestPerformance[] = L"ded574b545a04f42873746345c09c238";
        int matched = 0;
        for (const wchar_t* p = value; *p; ++p)
        {
            wchar_t c = *p;
            if (c >= L'A' && c <= L'F') c = static_cast<wchar_t>(c - L'A' + L'a');
            const bool hex = (c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f');
            if (!hex) continue;
            if (matched >= 32 || c != kBestPerformance[matched]) return false;
            ++matched;
        }
        return matched == 32;
    }

    bool OverlayIsBestPerformance(const wchar_t* valueName) noexcept
    {
        wchar_t overlay[64]{};
        DWORD size = sizeof(overlay);
        const LSTATUS status = ::RegGetValueW(HKEY_LOCAL_MACHINE,
            L"SYSTEM\\CurrentControlSet\\Control\\Power\\User\\PowerSchemes",
            valueName, RRF_RT_REG_SZ, nullptr, overlay, &size);
        return status == ERROR_SUCCESS && IsBestPerformanceOverlay(overlay);
    }

    void ReadInput(TaskbarStatusRing::Signals& result)
    {
        const HWND foreground = GetForegroundWindow();
        if (!foreground) return;
        const auto tid = GetWindowThreadProcessId(foreground, nullptr);
        if (!tid) return;
        const auto lang = LOWORD(reinterpret_cast<ULONG_PTR>(GetKeyboardLayout(tid)));
        wchar_t code[LOCALE_NAME_MAX_LENGTH]{};
        if (GetLocaleInfoW(MAKELCID(lang, SORT_DEFAULT), LOCALE_SISO639LANGNAME, code, _countof(code)))
            result.input = code;
        if (PRIMARYLANGID(lang) != LANG_CHINESE) return;
        // A Chinese IME can switch to Latin input without changing its layout.
        // Query only the public mode bits, never composition or application text.
        GUITHREADINFO info{sizeof(info)};
        if (!GetGUIThreadInfo(tid, &info) || !info.hwndFocus) return;
        const HWND ime = ImmGetDefaultIMEWnd(info.hwndFocus);
        if (!ime) return;
        DWORD_PTR mode{};
        constexpr WPARAM getConversionMode = 0x0001; // IMC_GETCONVERSIONMODE is absent from current SDK headers.
        if (SendMessageTimeoutW(ime, WM_IME_CONTROL, getConversionMode, 0,
            SMTO_ABORTIFHUNG | SMTO_BLOCK | SMTO_ERRORONEXIT, 15, &mode))
            result.latinInput = (mode & IME_CMODE_NATIVE) == 0;
    }

    void ReadPower(TaskbarStatusRing::Signals& result) noexcept
    {
        // 1) Legacy "High performance" plan (Windows 7..10 and manual Win11 changes).
        GUID* active = nullptr;
        if (::PowerGetActiveScheme(nullptr, &active) == ERROR_SUCCESS && active)
        {
            const bool high = (*active == kHighPerformanceScheme);
            ::LocalFree(active);
            if (high) { result.highPower = true; return; }
        }

        // 2) Windows 10 1709+ "power mode" overlay, keyed by the current power source.
        SYSTEM_POWER_STATUS power{};
        const bool knownSource = ::GetSystemPowerStatus(&power) && power.ACLineStatus != 255;
        if (knownSource)
        {
            const bool onAc = power.ACLineStatus == 1;
            result.highPower = OverlayIsBestPerformance(onAc ? L"ActiveOverlayAcPowerScheme"
                                                             : L"ActiveOverlayDcPowerScheme");
            return;
        }
        result.highPower = OverlayIsBestPerformance(L"ActiveOverlayAcPowerScheme")
            || OverlayIsBestPerformance(L"ActiveOverlayDcPowerScheme");
    }
}

namespace TaskbarStatusRing
{
    Signals ReadSignals(bool network, bool audio, bool power, bool input) noexcept
    {
        Signals result;
        if (!network && !audio && !power && !input) return result;

        try
        {
            if (input) ReadInput(result);
            if (power) ReadPower(result);
            if (network || audio)
            {
                Apartment runtime;
                if (runtime.Ready())
                {
                    if (network) ReadNetwork(result);
                    if (audio) ReadAudio(result);
                }
            }
        }
        catch (...) { /* Keep defaults; the call is noexcept. */ }

        return result;
    }
}
