// Generated from Contracts/PeripheralKinds.cs by generate-peripheral-glyphs.py.
#pragma once
#include <cstdint>
#include <string_view>

namespace PeripheralTaskbar
{
    constexpr std::uint32_t GlyphFor(std::wstring_view kind)
    {
        if (kind == L"mouse") return 0xE962;
        if (kind == L"keyboard") return 0xE765;
        if (kind == L"headset") return 0xE7F6;
        if (kind == L"earbuds") return 0xF4C0;
        if (kind == L"gamepad") return 0xE7FC;
        if (kind == L"pen") return 0xF67B;
        if (kind == L"speaker") return 0xE7F5;
        if (kind == L"touchpad") return 0xEFA5;
        if (kind == L"remote") return 0xE8AF;
        if (kind == L"watch") return 0xE917;
        if (kind == L"tablet") return 0xE70A;
        if (kind == L"microphone") return 0xE720;
        return 0xE950;
    }
}
