#pragma once
#include "PeripheralGlyphs.h"
#include <string>

namespace PeripheralTaskbar
{
    // Both snapshot consumers may receive a cached reading with stale=false.
    inline bool IsLive(const auto& device)
    {
        return device.state == L"online" && !device.stale && !device.isHistory;
    }

    // Native consumers receive display data only. The original kind remains
    // authoritative for acquisition, identity, diagnostics and automatic mode.
    inline std::wstring DisplayKind(std::wstring_view detected, std::wstring_view chosen)
    {
        return std::wstring(GlyphFor(chosen) != GlyphFor(L"") ? chosen : detected);
    }

    // Keep the existing BAS "battery1" and HID "battery 1" wire keys intact.
    // Never infer left/right from a numbered part.
    constexpr unsigned PartNumber(std::wstring_view role)
    {
        if ((role.size() == 8 && role.substr(0, 7) == L"battery") ||
            (role.size() == 9 && role.substr(0, 8) == L"battery "))
            if (role.back() >= L'1' && role.back() <= L'8') return role.back() - L'0';
        return 0;
    }

    inline std::wstring PartLabel(std::wstring_view role, bool chinese)
    {
        if (role == L"main" || role == L"primary" || role == L"battery" || role == L"device") return {};
        if (role == L"left" && chinese) return L"\u5de6";
        if (role == L"right" && chinese) return L"\u53f3";
        if (role == L"case" && chinese) return L"\u76d2";
        if (PartNumber(role)) return std::wstring(chinese ? L"\u7535\u6c60 " : L"Battery ") + role.back();
        return std::wstring(role);
    }
}
