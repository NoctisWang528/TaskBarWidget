#include "CardPch.h"
#include "CardDraw.h"

namespace Cards::Paint
{
    namespace
    {
        constexpr float Slot = Layout::TrafficWeekWidth;
        constexpr float Cell = Slot - 4;
        constexpr float Radius = 4.5f;
        constexpr float GridTop = Layout::TrafficGridTop;
        constexpr float Footer = Layout::TrafficCalendarBottom + 6;
        constexpr const wchar_t* Weekdays[]{ L"一", L"二", L"三", L"四", L"五", L"六", L"日" };

        Color RampColor(int level, bool dark)
        {
            static const wchar_t* light[] = { L"#00FFFFFF", L"#E1E6EC", L"#BDDDFC", L"#79B7F7",
                L"#3389E3", L"#1459AA" };
            static const wchar_t* night[] = { L"#00202B37", L"#363C45", L"#284D77", L"#347FC2",
                L"#63B6F7", L"#B4E6FF" };
            if (level < 0) return Color{ 0, 0, 0, 0 };
            level = std::clamp(level, 0, 5);
            return ParseColor(dark ? night[level] : light[level], Color{});
        }

        Color HighContrastLevel(int level)
        {
            const COLORREF text = GetSysColor(COLOR_WINDOWTEXT);
            const COLORREF highlight = GetSysColor(COLOR_HIGHLIGHT);
            if (level <= 0) return Color{ 0, 0, 0, 0 };
            if (level == 1)
                return Color{ GetRValue(text) / 255.0f, GetGValue(text) / 255.0f,
                    GetBValue(text) / 255.0f, 0.18f };
            const float ratio = (level - 1) / 4.0f;
            return Color{ GetRValue(highlight) / 255.0f, GetGValue(highlight) / 255.0f,
                GetBValue(highlight) / 255.0f, 0.25f + ratio * 0.75f };
        }

        std::wstring MonthLabel(const TrafficDay& day)
        {
            if (day.date.size() < 10) return {};
            if (day.date[5] < L'0' || day.date[5] > L'1' ||
                day.date[6] < L'0' || day.date[6] > L'9') return {};
            const int month = (day.date[5] - L'0') * 10 + day.date[6] - L'0';
            if (month < 1 || month > 12) return {};
            return std::to_wstring(month) + L"\u6708";
        }
    }

    void Traffic(ID2D1DeviceContext* context, const Snapshot& snapshot, const CardEnvironment& environment,
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction, TrafficLayer layer)
    {
        UNREFERENCED_PARAMETER(heightDip);
        if (!context || !environment.graphics) return;
        auto& graphics = *environment.graphics;
        const auto palette = Draw::Colors(environment);
        constexpr float left = Layout::Padding;
        const float right = widthDip - left;
        const auto& traffic = snapshot.traffic;
        const auto* selected = traffic.Selected();
        const bool loading = traffic.days.empty();
        const int weeks = loading ? Layout::TrafficWeeks : std::clamp(traffic.weeks, 1, Layout::TrafficWeeks);
        const float gridLeft = std::floor((widthDip + 22 - weeks * Slot) / 2);
        const bool glass = interaction.glass && interaction.compositedGlass &&
            interaction.glassControls && !environment.highContrast;
        const auto text = [&](const std::wstring& label, float size, int weight, Color color, D2D1_RECT_F rect,
            DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING) {
            Draw::Text(context, graphics, label, environment.fontFamily, size, weight, color, rect,
                align, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        };
        const auto colorFor = [&](int level) {
            return environment.highContrast ? HighContrastLevel(level) : RampColor(level, environment.dark);
        };
        if (layer != TrafficLayer::Calendar)
        {
            // One date, one value. The aggregate stays in the compatibility
            // payload and is never a fallback for an absent daily record.
            text(L"流量消耗", 14, 600, palette.primary, Draw::Rect(left, 9, 94, 33));
            if (selected && selected->date == traffic.today)
            {
                const auto tag = Draw::Rect(84, 13, 121, 31);
                Draw::FillRound(context, tag, 9, WithAlpha(palette.accent, .12f));
                text(L"今天", 10, 600, palette.accent, tag, DWRITE_TEXT_ALIGNMENT_CENTER);
            }
            std::wstring date = selected ? selected->date : L"正在读取流量历史…";
            if (selected && selected->weekday >= 0 && selected->weekday < 7)
                date += L"  周" + std::wstring(Weekdays[selected->weekday]);
            text(date, 11, 400, palette.secondary, Draw::Rect(left, 32, 181, 52));
            text(traffic.SelectedUsage(), selected && selected->known ? 23.f : 17.f, 600,
                selected && selected->known ? palette.primary : palette.secondary,
                Draw::Rect(169, 3, right, 36), DWRITE_TEXT_ALIGNMENT_TRAILING);
            text(traffic.scopeLabel.empty() ? L"上传 + 下载" : traffic.scopeLabel,
                10, 400, palette.secondary, Draw::Rect(181, 33, right, 52), DWRITE_TEXT_ALIGNMENT_TRAILING);

            for (int row = 0; row < 7; ++row)
            {
                const float y = GridTop + row * Slot;
                text(Weekdays[row], 10, 400, palette.secondary, Draw::Rect(left, y, gridLeft - 4, y + Slot),
                    DWRITE_TEXT_ALIGNMENT_CENTER);
            }
            Draw::Line(context, {left, Footer - 3}, {right, Footer - 3}, palette.border, 1);
            text(L"少", 10, 400, palette.secondary, Draw::Rect(left, Footer, left + 14, Footer + 28));
            for (int level = 1; level <= 5; ++level)
            {
                const float x = left + 17 + (level - 1) * 13.f;
                Draw::FillRound(context, Draw::Rect(x, Footer + 9, x + 10, Footer + 19), 3, colorFor(level));
            }
            text(L"多", 10, 400, palette.secondary, Draw::Rect(left + 84, Footer, left + 100, Footer + 28));
            const bool known = std::any_of(traffic.days.begin(), traffic.days.end(),
                [](const auto& day) { return day.known && !day.isFuture; });
            text(L"日峰值 " + (known ? FormatBytes(traffic.peakKiB) : std::wstring(L"—")), 10, 400, palette.secondary,
                Draw::Rect(120, Footer, right - 130, Footer + 28));

            if (traffic.maxWeeksBack > 0 && !loading)
            {
                const auto button = [&](int id, float x, float w, const wchar_t* action, const wchar_t* name,
                    const wchar_t* label, bool enabled) {
                    const auto rect = Draw::Rect(x, Footer, x + w, Footer + 28);
                    Draw::ControlBackground(context, rect, 9, palette.fill, palette.accent, interaction, id, enabled);
                    text(label, id == Layout::TrafficToday ? 11.f : 18.f, 600,
                        enabled ? palette.primary : WithAlpha(palette.secondary, .45f), rect, DWRITE_TEXT_ALIGNMENT_CENTER);
                    Draw::AddButton(regions, id, rect, action, name, enabled);
                };
                button(Layout::TrafficPrevious, right - 124, 31, L"traffic:older", L"向前四周", L"‹",
                    traffic.weeksBack < traffic.maxWeeksBack);
                button(Layout::TrafficToday, right - 88, 52, L"traffic:today", L"回到今天", L"今天", true);
                button(Layout::TrafficNext, right - 31, 31, L"traffic:newer", L"向后四周", L"›", traffic.weeksBack > 0);
            }
            if (layer == TrafficLayer::Summary) return;
        }

        const auto bounds = [&](int week, int row) {
            const float x = gridLeft + week * Slot + 2;
            const float y = GridTop + row * Slot + 2;
            return Draw::Rect(x, y, x + Cell, y + Cell);
        };
        const auto inGrid = [weeks](const TrafficDay& day) {
            return day.week >= 0 && day.week < weeks && day.weekday >= 0 && day.weekday < 7;
        };
        if (loading)
        {
            for (int week = 0; week < weeks; ++week)
                for (int row = 0; row < 7; ++row)
                {
                    if (glass)
                    {
                        GlassControl c;
                        c.id = 300 + week * 7 + row;
                        c.kind = GlassControl::Kind::Cell;
                        c.bounds = bounds(week, row);
                        c.radius = Radius;
                        c.enabled = false;
                        c.fillColor = Color{0, 0, 0, 0};
                        interaction.glassControls->push_back(c);
                    }
                    else Draw::StrokeRound(context, bounds(week, row), Radius, WithAlpha(palette.secondary, .2f), 1);
                }
            return;
        }

        // Show the year when the calendar departs from the headline's
        // year. A short leading month cannot fit the longer year label.
        float endLabel = 0;
        auto labelYear = selected ? selected->date.substr(0, 4) : std::wstring{};
        std::wstring previous;
        for (const auto& day : traffic.days)
        {
            if (day.weekday != 0 || !inGrid(day)) continue;
            auto month = MonthLabel(day);
            if (month.empty() || month == previous) continue;
            previous = month;
            const auto year = day.date.substr(0, 4);
            const bool showYear = year != labelYear && day.date.substr(8, 2) <= L"14";
            const float width = showYear ? 63.f : 34.f;
            const float x = std::min(right - width, gridLeft + day.week * Slot + 2);
            if (x < endLabel) continue;
            if (showYear)
            {
                labelYear = year;
                month = year + L"年" + month;
            }
            text(month, 10.5f, 500, palette.secondary, Draw::Rect(x, Layout::TrafficCalendarTop, x + width, GridTop));
            endLabel = x + width;
        }

        // A single blur pass stays below the grid and never changes the value
        // encoded by the interior of a cell.
        if (auto* mask = environment.highContrast ? nullptr : graphics.BeginMask(context))
        {
            const Color halo = ParseColor(environment.dark ? L"#6969BDFA" : L"#345281D3", Color{});
            for (const auto& day : traffic.days)
            {
                if (day.isFuture || !inGrid(day)) continue;
                const int id = traffic.CellId(day);
                const float hover = interaction.Hover(id);
                if (day.level < 2 && hover <= 0 && interaction.focused != id) continue;
                const auto cell = bounds(day.week, day.weekday);
                const float base = &day == selected || interaction.focused == id ? .75f : .45f;
                const float intensity = day.level >= 2 || interaction.focused == id
                    ? base + hover * .65f : (base + .65f) * hover;
                Draw::FillRound(mask, Draw::Rect(cell.left + 1, cell.top + 1, cell.right - 1, cell.bottom - 1),
                    Radius - 1, WithAlpha(halo, halo.a * intensity));
            }
            graphics.EndMask(context, 4);
        }

        for (const auto& day : traffic.days)
        {
            if (!inGrid(day)) continue;
            const auto cell = bounds(day.week, day.weekday);
            const int id = traffic.CellId(day);
            const bool enabled = !day.isFuture && !day.date.empty();
            const bool active = enabled && &day == selected;
            const bool focused = enabled && interaction.focused == id;
            const auto fill = day.isFuture ? Color{0, 0, 0, 0} : colorFor(day.level);
            const float hover = enabled ? interaction.Hover(id) : 0;
            if (glass)
            {
                GlassControl control;
                control.id = id;
                control.kind = GlassControl::Kind::Cell;
                control.bounds = cell;
                control.radius = Radius;
                control.enabled = enabled;
                control.hover = hover;
                control.pressed = enabled && interaction.pressed == id;
                control.focused = active || focused || (enabled && !day.known);
                control.ink = !active && !focused && !day.known ? palette.border : palette.accent;
                control.fillColor = WithAlpha(fill, fill.a * (environment.dark ? .45f : .55f));
                interaction.glassControls->push_back(control);
            }
            else if (enabled)
            {
                if (fill.a > 0) Draw::FillRound(context, cell, Radius, fill);
                if (hover > 0 || interaction.pressed == id)
                    Draw::FillRound(context, cell, Radius, WithAlpha(palette.accent, interaction.pressed == id ? .22f : .16f * hover));
                if (!day.known || hover > 0)
                    Draw::StrokeRound(context, cell, Radius, !day.known ? Mix(palette.border, palette.accent, hover)
                        : WithAlpha(palette.accent, hover), 1);
            }
            if (active || focused)
            {
                const auto ring = Draw::Rect(cell.left - 1, cell.top - 1, cell.right + 1, cell.bottom + 1);
                Draw::StrokeRound(context, ring, Radius + 1, focused ? palette.primary : palette.accent, 1.75f);
            }
            if (day.isToday && enabled)
                Draw::FillRound(context, Draw::Rect(cell.left + 7, cell.bottom - 6, cell.left + 12, cell.bottom - 2), 2,
                    !environment.highContrast && day.level >= 4 ? (environment.dark ? Color{0,0,0,1} : Color{1,1,1,1}) : palette.primary);
            const auto usage = day.isFuture ? L"未来日期" : !day.known ? L"未记录" : FormatBytes(day.totalKiB);
            Draw::AddCell(regions, id, cell, L"selectDay:" + day.date, day.date + L"，" + usage, enabled, active);
        }
    }
}
