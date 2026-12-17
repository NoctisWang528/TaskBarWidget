#pragma once
#include "TaskbarRingDesign.h"
#include <algorithm>
#include <memory>
#include <utility>

namespace TaskbarStatusRing
{
    // Store the compact wire document alongside its immutable, validated projection.
    // Settings snapshots are copied frequently and must not copy embedded artwork.
    class Settings
    {
        struct Value
        {
            std::wstring json;
            Dashboard layout;
        };
        std::shared_ptr<const Value> value;
    public:
        bool Assign(std::wstring text)
        {
            if (text.empty()) { value.reset(); return true; }
            if (text.find_first_of(L"\r\n") != std::wstring::npos || text.find(L'\0') != std::wstring::npos) return false;
            auto next = std::make_shared<Value>();
            if (!ParseDashboard(text, next->layout)) return false;
            next->json = std::move(text);
            value = std::move(next);
            return true;
        }

        const Dashboard& Layout() const
        {
            if (value) return value->layout;
            static const Dashboard original;
            return original;
        }
        const std::wstring& Json() const
        {
            if (value) return value->json;
            static const std::wstring empty;
            return empty;
        }
        // The legacy INI reader searches for [section] anywhere in a line.
        // Keep brackets in names/symbols from shadowing a later section.
        std::wstring IniValue() const
        {
            std::wstring result;
            bool quoted = false, escape = false;
            for (wchar_t c : Json())
            {
                if (c == L'"' && !escape) quoted = !quoted;
                if (quoted && c == L'[') result += L"\\u005b";
                else result += c;
                escape = !escape && c == L'\\';
            }
            return result;
        }
    };
}
