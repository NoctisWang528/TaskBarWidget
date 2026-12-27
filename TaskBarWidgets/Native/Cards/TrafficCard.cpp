#include "CardPch.h"
#include "CardDraw.h"
#include "CardMotion.h"

namespace Cards::Paint
{
    namespace
    {
        constexpr float Slot = Layout::TrafficWeekWidth;
        constexpr float Cell = Slot - 4;
        constexpr float Radius = 4.5f;
        constexpr float GridTop = Layout::TrafficGridTop;
        enum class Ink { Normal, Top, Center };
        constexpr const wchar_t* Weekdays[]{ L"一", L"二", L"三", L"四", L"五", L"六", L"日" };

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
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction, TrafficLayer layer,
        const TrafficSelectionFrame* selection, bool rebuildRegions)
    {
        if (!context || !environment.graphics) return;
        auto& graphics = *environment.graphics;
        const auto palette = Draw::Colors(environment);
        const auto colors = Draw::Calendar(environment);
        constexpr float left = Layout::Padding;
        const float right = widthDip - left;
        const auto& traffic = snapshot.traffic;
        const auto* selected = traffic.Selected();
        const bool loading = traffic.days.empty();
        const int weeks = loading ? Layout::TrafficWeeks : std::clamp(traffic.weeks, 1, Layout::TrafficWeeks);
        const float gridLeft = std::floor((widthDip + 22 - weeks * Slot) / 2);
        const bool glass = interaction.glass && interaction.compositedGlass &&
            interaction.glassControls && !environment.highContrast;
        if (environment.highContrast || environment.reducedMotion) selection = nullptr;
        const auto bounds = [&](auto week, auto row) {
            const float x = gridLeft + week * Slot + 2;
            const float y = GridTop + row * Slot + 2;
            return Draw::Rect(x, y, x + Cell, y + Cell);
        };
        const auto ring = [&](D2D1_RECT_F cell, Color color) {
            Draw::StrokeRound(context, Draw::Rect(cell.left - 1, cell.top - 1, cell.right + 1, cell.bottom + 1),
                Radius + 1, color, 1.75f);
        };
        const auto drawSelection = [&] {
            if (!traffic.IsVisibleSelection(selected) || interaction.focused == traffic.CellId(*selected)) return;
            const auto cell = selection ? bounds(selection->week, selection->weekday)
                : bounds(selected->week, selected->weekday);
            ring(cell, palette.accent);
        };
        D2D1_MATRIX_3X2_F transform{};
        context->GetTransform(&transform);
        const auto text = [&](const std::wstring& label, float size, int weight, Color color, D2D1_RECT_F rect,
            DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING, Ink ink = Ink::Normal) {
            if (color.a <= 0) return;
            const auto layout = graphics.TextLayout(label, environment.fontFamily, size, weight,
                rect.right - rect.left, rect.bottom - rect.top, false, false, false, true, transform._11, align);
            const auto brush = graphics.Brush(context, color);
            if (!layout || !brush) return;
            auto origin = D2D1::Point2F(rect.left, rect.top);
            // Font line boxes have unequal ascender/descender padding. Align
            // the visible ink to the inset and the navigation chevrons.
            DWRITE_OVERHANG_METRICS overhang{};
            if (ink != Ink::Normal && SUCCEEDED(layout->GetOverhangMetrics(&overhang)))
            {
                origin.y += ink == Ink::Top ? overhang.top : (overhang.top - overhang.bottom) * .5f;
                if (align == DWRITE_TEXT_ALIGNMENT_CENTER) origin.x += (overhang.left - overhang.right) * .5f;
                else origin.x += align == DWRITE_TEXT_ALIGNMENT_TRAILING ? -overhang.right : overhang.left;
            }
            context->DrawTextLayout(origin, layout.Get(), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        };
        if (layer != TrafficLayer::Calendar)
        {
            text(L"流量消耗", 14, 600, palette.primary, Draw::Rect(left, Layout::Padding, 94, 40),
                DWRITE_TEXT_ALIGNMENT_LEADING, Ink::Top);
            // Only the summary can show the outgoing day. Selection, values
            // exposed to UIA and the grid's date identities are already current.
            const auto* outgoing = selection ? selection->outgoing : nullptr;
            const auto* reading = outgoing ? outgoing : selected;
            const float opacity = selection ? selection->opacity : 1.f;
            const auto fade = [opacity](Color color) { return WithAlpha(color, color.a * opacity); };
            if (reading && reading->date == traffic.today)
            {
                const auto tag = Draw::Rect(84, Layout::Padding, 121, Layout::Padding + 18);
                Draw::FillRound(context, tag, 9, WithAlpha(palette.accent, .12f * opacity));
                text(L"今天", 10, 600, fade(palette.accent), tag, DWRITE_TEXT_ALIGNMENT_CENTER, Ink::Center);
            }
            std::wstring date = reading ? reading->date : L"正在读取流量历史…";
            if (reading && reading->weekday >= 0 && reading->weekday < 7)
                date += L"  周" + std::wstring(Weekdays[reading->weekday]);
            text(date, 11, 400, fade(palette.secondary), Draw::Rect(left, 35, 181, Layout::TrafficCalendarTop),
                DWRITE_TEXT_ALIGNMENT_LEADING, Ink::Center);
            const auto usage = outgoing ? (outgoing->known ? FormatBytes(outgoing->totalKiB) : L"未记录")
                : traffic.SelectedUsage();
            const bool knownUsage = reading && reading->known;
            text(usage, knownUsage ? 23.f : 17.f, 600, fade(knownUsage ? palette.primary : palette.secondary),
                Draw::Rect(169, Layout::Padding, right, Layout::TrafficCalendarTop),
                DWRITE_TEXT_ALIGNMENT_TRAILING, Ink::Top);
            auto detail = reading ? reading->Breakdown() : std::wstring{};
            if (detail.empty()) detail = traffic.scopeLabel.empty() ? L"上传 + 下载" : traffic.scopeLabel;
            text(detail, 10.5f, 400, fade(palette.secondary), Draw::Rect(181, 35, right, Layout::TrafficCalendarTop),
                DWRITE_TEXT_ALIGNMENT_TRAILING, Ink::Center);

            for (int row = 0; row < 7; ++row)
            {
                const float y = GridTop + row * Slot;
                text(Weekdays[row], 10, 400, palette.secondary, Draw::Rect(left, y, gridLeft - 4, y + Slot),
                    DWRITE_TEXT_ALIGNMENT_CENTER);
            }
            const float bottom = heightDip - Layout::Padding;
            const float footer = Layout::PagingTop(heightDip);
            const float centerY = (footer + bottom) * .5f;
            Draw::Line(context, {left, footer - 3}, {right, footer - 3}, palette.border, 1);
            text(L"少", 10, 400, palette.secondary, Draw::Rect(left, footer, left + 14, bottom));
            for (int level = 1; level <= 5; ++level)
            {
                const float x = left + 17 + (level - 1) * 13.f;
                Draw::FillRound(context, Draw::Rect(x, centerY - 5, x + 10, centerY + 5), 3, colors.At(level));
            }
            text(L"多", 10, 400, palette.secondary, Draw::Rect(left + 84, footer, left + 100, bottom));
            const bool known = std::any_of(traffic.days.begin(), traffic.days.end(),
                [](const auto& day) { return day.known && !day.isFuture; });
            text(L"日峰值 " + (known ? FormatBytes(traffic.peakKiB) : std::wstring(L"—")), 10, 400, palette.secondary,
                Draw::Rect(120, footer, right - 130, bottom));

            if (traffic.maxWeeksBack > 0 && !loading)
            {
                const auto button = [&](int id, float x, float w, const wchar_t* action, const wchar_t* name,
                    bool enabled) {
                    const auto rect = Draw::Rect(x, footer, x + w, bottom);
                    Draw::ControlBackground(context, rect, 9, palette.fill, palette.accent, interaction, id, enabled);
                    const auto ink = enabled ? palette.primary : WithAlpha(palette.secondary, .45f);
                    if (id == Layout::TrafficToday)
                        text(L"今天", 11, 600, ink, rect, DWRITE_TEXT_ALIGNMENT_CENTER, Ink::Center);
                    else
                    {
                        const float centerX = x + w * .5f;
                        const float dx = id == Layout::TrafficPrevious ? -2.f : 2.f;
                        const auto tip = D2D1::Point2F(centerX + dx, centerY);
                        Draw::Line(context, {centerX - dx, centerY - 4}, tip, ink, 1.5f);
                        Draw::Line(context, tip, {centerX - dx, centerY + 4}, ink, 1.5f);
                    }
                    if (rebuildRegions) Draw::AddButton(regions, id, rect, action, name, enabled);
                };
                button(Layout::TrafficPrevious, right - 124, 31, L"traffic:older", L"向前四周",
                    traffic.weeksBack < traffic.maxWeeksBack);
                button(Layout::TrafficToday, right - 88, 52, L"traffic:today", L"回到今天", true);
                button(Layout::TrafficNext, right - 31, 31, L"traffic:newer", L"向后四周", traffic.weeksBack > 0);
            }
            if (layer == TrafficLayer::Summary)
            {
                // Keep the ring above the stationary lenses, including the settled frame.
                if (glass) drawSelection();
                return;
            }
        }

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
        if (auto* mask = environment.highContrast ? nullptr : graphics.BeginMask(context,
            Draw::Rect(gridLeft, GridTop, gridLeft + weeks * Slot, GridTop + 7 * Slot)))
        {
            const Color halo = colors.halo;
            for (const auto& day : traffic.days)
            {
                if (day.isFuture || !inGrid(day)) continue;
                const int id = traffic.CellId(day);
                const float hover = interaction.Hover(id);
                if (day.level < 2 && hover <= 0 && interaction.focused != id) continue;
                const auto cell = bounds(day.week, day.weekday);
                // The glass grid is cached throughout selection. Do not light up the destination early.
                float proximity = 0;
                if (!glass)
                    proximity = selection ? std::max(0.f, 1.f - std::abs(day.week - selection->week)) *
                        std::max(0.f, 1.f - std::abs(day.weekday - selection->weekday)) : (&day == selected ? 1.f : 0.f);
                const float base = interaction.focused == id ? .75f : .45f + .3f * proximity;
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
            const auto fill = day.isFuture ? Color{0, 0, 0, 0} : colors.At(day.level);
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
                control.focused = focused || (enabled && !day.known);
                control.ink = !focused && !day.known ? palette.border : palette.accent;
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
            if (focused) ring(cell, palette.primary);
            if (day.isToday && enabled)
                Draw::FillRound(context, Draw::Rect(cell.left + 7, cell.bottom - 6, cell.left + 12, cell.bottom - 2), 2,
                    !environment.highContrast && day.level >= 4 ? (environment.dark ? Color{0,0,0,1} : Color{1,1,1,1}) : palette.primary);
            if (!rebuildRegions) continue;
            auto usage = day.isFuture ? L"未来日期" : !day.known ? L"未记录" : FormatBytes(day.totalKiB);
            if (auto detail = day.Breakdown(); !detail.empty()) usage += L"，" + detail;
            Draw::AddCell(regions, id, cell, L"selectDay:" + day.date, day.date + L"，" + usage, enabled, active);
        }
        // Draw last so intervening cells cannot clip a long diagonal move.
        if (!glass || layer == TrafficLayer::All) drawSelection();
    }
}
