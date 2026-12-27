#pragma once
#include "NativeSettingsValidation.h"
#include <algorithm>
#include <chrono>
#include <climits>
#include <cstdint>
#include <functional>
#include <optional>
#include <stdexcept>
#include <vector>

namespace TrafficHistorySnapshot
{
    inline constexpr uint64_t MaxJsonInteger = (uint64_t{ 1 } << 53) - 1;

    struct Day
    {
        std::chrono::sys_days date;
        uint64_t totalKiB;
        std::optional<uint64_t> uploadKiB; // Zero is a reading. Missing means the split is unknown.
    };

    struct Window
    {
        int weeks{ 12 };
        int weeksBack{};
    };

    struct Page
    {
        std::vector<Day> days;
        std::chrono::sys_days oldestDate;
        std::optional<Window> window; // Absent for the legacy three-field response.

        std::optional<uint64_t> UploadKiB(const Day& day) const
        {
            if (!window || day.totalKiB > MaxJsonInteger || !day.uploadKiB || *day.uploadKiB > day.totalKiB)
                return std::nullopt;
            return day.uploadKiB;
        }
    };

    inline Window ParseWindow(double weeks, double weeksBack)
    {
        if (!NativeSettingsValidation::Integer(weeks, 1, 104) ||
            !NativeSettingsValidation::Integer(weeksBack, 0, INT_MAX))
            throw std::invalid_argument("Invalid traffic history window.");
        return { static_cast<int>(weeks), static_cast<int>(weeksBack) };
    }

    inline std::chrono::sys_days MondayOf(std::chrono::sys_days date)
    {
        return date - std::chrono::days{ std::chrono::weekday{ date }.iso_encoding() - 1 };
    }

    inline Page Select(const std::vector<Day>& snapshot, std::chrono::sys_days today,
        std::optional<Window> requested = std::nullopt)
    {
        using namespace std::chrono;
        // The local clock may have moved back since publication.
        const auto oldest = snapshot.empty() ? today : (std::min)(today, snapshot.front().date);
        const auto monday = MondayOf(today);
        const int span = static_cast<int>((monday - MondayOf(oldest)).count() / 7) + 1;
        const int count = requested ? requested->weeks : Window{}.weeks;
        // Clamp before converting the caller's offset into a calendar duration.
        if (requested)
            requested->weeksBack = (std::min)(requested->weeksBack, (std::max)(0, span - count));
        const auto anchor = monday - weeks{ requested ? requested->weeksBack : 0 };
        const auto first = anchor - weeks{ count - 1 };
        const auto lastDate = (std::min)(today, anchor + days{ 6 });
        const auto begin = std::ranges::lower_bound(snapshot, first, {}, &Day::date);
        const auto end = std::ranges::upper_bound(begin, snapshot.end(), lastDate, {}, &Day::date);
        return { { begin, end }, oldest, requested };
    }

    template<typename Record>
    std::chrono::year_month_day Date(const Record& record)
    {
        // Match the file loader's bounds before chrono narrows the components.
        if (record.year < 1900 || record.year > 3000 || record.month < 1 || record.month > 12 ||
            record.day < 1 || record.day > 31)
            return {};
        return std::chrono::year{ record.year } / std::chrono::month{ static_cast<unsigned>(record.month) }
            / std::chrono::day{ static_cast<unsigned>(record.day) };
    }

    template<typename Record>
    uint64_t Total(const Record& record)
    {
        // Legacy mixed records already store the entire total in down_kBytes.
        return record.mixed ? record.down_kBytes : record.up_kBytes + record.down_kBytes;
    }

    template<typename Record>
    Day MakeDay(std::chrono::sys_days date, const Record& record)
    {
        Day day{ date, Total(record), std::nullopt };
        // Check the operands before addition: even a small total may have wrapped.
        if (!record.mixed && !record.splitIncomplete && record.up_kBytes <= MaxJsonInteger &&
            record.down_kBytes <= MaxJsonInteger - record.up_kBytes)
            day.uploadKiB = record.up_kBytes;
        return day;
    }

    inline void AddDay(Day& sum, const Day& part)
    {
        if (sum.uploadKiB && part.uploadKiB && part.totalKiB <= MaxJsonInteger - sum.totalKiB)
            *sum.uploadKiB += *part.uploadKiB;
        else
            sum.uploadKiB.reset();
        sum.totalKiB += part.totalKiB; // Preserve the existing total, including unsigned arithmetic.
    }

    template<typename Records, typename Record>
    std::vector<Day> Build(std::chrono::sys_days today, const Records& history, const Record& current)
    {
        using std::chrono::sys_days;
        const auto currentDate = Date(current);
        bool currentSplitKnown = true;
        std::vector<Day> result;
        result.reserve(history.size() + 1);
        // CHistoryTrafficFile normally supplies newest first, already aggregated.
        for (auto it = history.rbegin(); it != history.rend(); ++it)
        {
            const auto date = Date(*it);
            if (!date.ok() || sys_days{ date } > today) continue;
            const auto day = MakeDay(sys_days{ date }, *it);
            if (date != currentDate)
                result.push_back(day);
            else if (!day.uploadKiB)
                currentSplitKnown = false;
        }
        if (currentDate.ok() && sys_days{ currentDate } <= today)
        {
            // Today's reading replaces stale totals, but a mixed baseline remains unknown.
            result.push_back(MakeDay(sys_days{ currentDate }, current));
            if (!currentSplitKnown) result.back().uploadKiB.reset();
        }

        // Normalized input needs no sorting or second aggregation.
        if (std::ranges::adjacent_find(result, std::ranges::greater_equal{}, &Day::date) == result.end())
            return result;

        std::ranges::sort(result, {}, &Day::date);
        size_t unique = 0;
        for (const auto& day : result)
        {
            if (unique && result[unique - 1].date == day.date)
                AddDay(result[unique - 1], day);
            else
                result[unique++] = day;
        }
        result.resize(unique);
        return result;
    }

    template<typename Record>
    void RefreshCurrent(std::vector<Day>& snapshot, std::chrono::sys_days date, const Record& current)
    {
        if (snapshot.empty() || snapshot.back().date != date) return;
        auto updated = MakeDay(date, current);
        // New samples cannot separate a mixed baseline.
        if (!snapshot.back().uploadKiB) updated.uploadKiB.reset();
        snapshot.back() = updated;
    }
}
