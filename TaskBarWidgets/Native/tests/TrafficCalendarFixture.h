#pragma once

#include "CardLayout.h"

#include <array>
#include <chrono>
#include <cwchar>

namespace Cards::Tests
{
    // Fixed Sunday keeps gallery pixels deterministic and every day selectable.
    inline TrafficState TrafficCalendar()
    {
        TrafficState state;
        state.available = true;
        state.weeks = Layout::TrafficWeeks;
        state.maxWeeksBack = 52 - state.weeks;
        // Recorded zero and a value in each positive band, away from thresholds.
        constexpr std::array totalsKiB{0, 512, 1536, 2560, 4096};
        state.peakKiB = totalsKiB.back();
        constexpr auto sunday = std::chrono::sys_days{std::chrono::year{2026}/10/25};
        const auto first = sunday - std::chrono::days{state.weeks * 7 - 1};
        state.days.reserve(state.weeks * 7);
        for (int i = 0; i < state.weeks * 7; ++i)
        {
            const std::chrono::year_month_day date{first + std::chrono::days{i}};
            wchar_t key[16]{};
            swprintf_s(key, L"%04d-%02u-%02u", int(date.year()), unsigned(date.month()), unsigned(date.day()));
            auto& day = state.days.emplace_back();
            day.date = key;
            day.week = i / 7;
            day.weekday = i % 7;
            day.known = true;
            const int band = i % static_cast<int>(totalsKiB.size());
            day.totalKiB = totalsKiB[band];
            day.level = 1 + band;
        }
        state.today = state.days.back().date;
        state.days.back().isToday = true;
        return state;
    }
}
