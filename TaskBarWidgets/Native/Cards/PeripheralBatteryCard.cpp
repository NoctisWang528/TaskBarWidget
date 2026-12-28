#include "CardPch.h"
#include "CardDraw.h"
#include "../Ipc/PeripheralPresentation.h"
#include <cwctype>

namespace Cards::Paint
{
    namespace
    {
        void DeviceName(ID2D1DeviceContext* context, Graphics& graphics, const PeripheralDevice& device,
            const CardEnvironment& environment, Color color, D2D1_RECT_F rect, float size, bool centered,
            std::vector<PeripheralName>* names)
        {
            const auto brand = PeripheralBrandFrom(device.name, device.source, device.brand);
            constexpr float logoSize = 16, gap = 5;
            const bool scroll = names && !environment.reducedMotion && !environment.highContrast;
            const bool logo = brand != PeripheralBrand::Unknown && rect.right - rect.left > logoSize + gap + size;
            DWRITE_TEXT_METRICS metrics{};
            if (scroll || (centered && logo))
            {
                const auto layout = graphics.TextLayout(device.name, environment.fontFamily, size, 600,
                    10000, rect.bottom - rect.top, false, false, false, false, 1);
                if (layout && FAILED(layout->GetMetrics(&metrics))) metrics = {};
            }
            float left = rect.left;
            if (logo)
            {
                if (centered && metrics.width > 0)
                    left += std::max(0.f, (rect.right - rect.left - logoSize - gap - metrics.width) / 2);
                if (DrawPeripheralBrand(graphics, context, brand, color, left,
                    rect.top + (rect.bottom - rect.top - logoSize) / 2, logoSize))
                {
                    rect.left = left + logoSize + gap;
                    centered = false;
                }
            }
            if (scroll && metrics.widthIncludingTrailingWhitespace > rect.right - rect.left + 0.5f)
            {
                const float width = std::ceil(metrics.widthIncludingTrailingWhitespace) + 1;
                D2D1_MATRIX_3X2_F transform{};
                context->GetTransform(&transform);
                if (width * transform._11 <= context->GetMaximumBitmapSize())
                {
                    names->push_back({device.name, rect, size, width});
                    return;
                }
            }
            Draw::Text(context, graphics, device.name, environment.fontFamily, size, 600, color, rect,
                centered ? DWRITE_TEXT_ALIGNMENT_CENTER : DWRITE_TEXT_ALIGNMENT_LEADING);
        }

        std::wstring Value(const PeripheralBatteryReading& battery)
        {
            if (!battery.percentage && battery.levelText.empty()) return L"—";
            std::wstring value = battery.percentage ? std::to_wstring(*battery.percentage) + L"%" : battery.levelText;
            if (battery.estimated) value = L"≈" + value;
            return value;
        }

        const PeripheralBatteryReading* PrimaryBattery(const PeripheralDevice& device)
        {
            if (device.batteries.size() == 1 && PeripheralTaskbar::PartLabel(device.batteries.front().role, true).empty())
                return &device.batteries.front();
            for (const auto& battery : device.batteries)
                if ((battery.role == L"main" || battery.role == L"primary") &&
                    (battery.percentage || !battery.levelText.empty())) return &battery;
            return nullptr; // Independent roles never become an averaged/maximum device percentage.
        }

        std::wstring ReadingTime(const std::wstring& value, bool full)
        {
            // DateTimeOffset JSON: ISO 8601 with Z or an explicit offset, with
            // optional fractional seconds. Never substitute the refresh time.
            const auto number = [&](size_t at, size_t count)
            {
                int result = 0;
                if (at + count > value.size()) return -1;
                for (size_t i = at; i < at + count; ++i)
                {
                    if (value[i] < L'0' || value[i] > L'9') return -1;
                    result = result * 10 + value[i] - L'0';
                }
                return result;
            };
            if (value.size() < 20 || value[4] != L'-' || value[7] != L'-' ||
                value[10] != L'T' || value[13] != L':' || value[16] != L':') return L"—";
            const int year = number(0, 4), month = number(5, 2), day = number(8, 2);
            const int hour = number(11, 2), minute = number(14, 2), second = number(17, 2);
            if (year < 1601 || month < 1 || month > 12 || day < 1 || day > 31 ||
                hour < 0 || hour > 23 || minute < 0 || minute > 59 || second < 0 || second > 59) return L"—";
            if (!std::chrono::year_month_day{std::chrono::year{year}, std::chrono::month{static_cast<unsigned>(month)},
                std::chrono::day{static_cast<unsigned>(day)}}.ok()) return L"—";
            size_t zone = 19;
            if (value[zone] == L'.')
            {
                const size_t start = ++zone;
                while (zone < value.size() && value[zone] >= L'0' && value[zone] <= L'9') ++zone;
                if (zone == start) return L"—";
            }
            int offset = 0;
            if (zone + 1 == value.size() && value[zone] == L'Z') {}
            else if (zone + 6 == value.size() && (value[zone] == L'+' || value[zone] == L'-') && value[zone + 3] == L':')
            {
                const int hours = number(zone + 1, 2), minutes = number(zone + 4, 2);
                if (hours < 0 || hours > 14 || minutes < 0 || minutes > 59 || (hours == 14 && minutes)) return L"—";
                offset = (hours * 60 + minutes) * (value[zone] == L'+' ? 1 : -1);
            }
            else return L"—";
            SYSTEMTIME stamp{};
            stamp.wYear = static_cast<WORD>(year); stamp.wMonth = static_cast<WORD>(month); stamp.wDay = static_cast<WORD>(day);
            stamp.wHour = static_cast<WORD>(hour); stamp.wMinute = static_cast<WORD>(minute); stamp.wSecond = static_cast<WORD>(second);
            FILETIME file{};
            if (!SystemTimeToFileTime(&stamp, &file)) return L"—";
            ULARGE_INTEGER ticks{}; ticks.LowPart = file.dwLowDateTime; ticks.HighPart = file.dwHighDateTime;
            const LONGLONG utc = static_cast<LONGLONG>(ticks.QuadPart) - offset * 600000000LL;
            if (utc < 0) return L"—";
            ticks.QuadPart = static_cast<ULONGLONG>(utc); file = {ticks.LowPart, ticks.HighPart};
            SYSTEMTIME local{}, today{};
            if (!FileTimeToSystemTime(&file, &stamp) || !SystemTimeToTzSpecificLocalTime(nullptr, &stamp, &local)) return L"—";
            GetLocalTime(&today);
            wchar_t text[32]{};
            if (full)
                swprintf_s(text, L"%04u-%02u-%02u %02u:%02u:%02u", local.wYear, local.wMonth, local.wDay, local.wHour, local.wMinute, local.wSecond);
            else if (local.wYear != today.wYear || local.wMonth != today.wMonth || local.wDay != today.wDay)
                swprintf_s(text, L"%02u/%02u %02u:%02u", local.wMonth, local.wDay, local.wHour, local.wMinute);
            else swprintf_s(text, L"%02u:%02u:%02u", local.wHour, local.wMinute, local.wSecond);
            return text;
        }

        enum class StatusFormat { Compact, Detailed, Accessible };

        std::wstring Status(const PeripheralDevice& device, StatusFormat format)
        {
            const bool accessible = format == StatusFormat::Accessible;
            auto connection = device.connection;
            std::transform(connection.begin(), connection.end(), connection.begin(),
                [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
            const std::wstring label = connection == L"bluetooth" || connection == L"ble" ? L"蓝牙" :
                connection == L"usb" ? L"USB" : connection == L"usb-2.4g" || connection == L"wireless" ? L"2.4G" : L"未知连接";
            if (!PeripheralTaskbar::IsLive(device))
            {
                const std::wstring state = device.state == L"sleeping" ? L"休眠" :
                    device.state == L"disconnected" ? L"已断开" : device.state == L"online" ? L"已过期" : L"不可用";
                const bool hasReading = std::any_of(device.batteries.begin(), device.batteries.end(),
                    [](const auto& part) { return part.percentage || !part.levelText.empty(); });
                auto result = format == StatusFormat::Compact ? state : label + (accessible ? L"，" : L" · ") + state;
                if (!hasReading) return result;
                const auto time = ReadingTime(device.updatedAt, accessible);
                if (accessible)
                {
                    result += L"，保留上次读数";
                    if (time != L"—") result += L"，数据读取时间 " + time;
                }
                else result += time == L"—" ? L" · 上次读数" : L" · 上次 " + time;
                return result;
            }
            return label + (accessible ? L"，数据读取时间 " : L" · ") + ReadingTime(device.updatedAt, accessible);
        }

        Color BatteryColor(const PeripheralBatteryReading& battery, bool stale, const Draw::Palette& palette,
            const CardEnvironment& environment)
        {
            if (environment.highContrast) return palette.primary;
            if (stale) return Mix(palette.primary, palette.secondary, .65f);
            if (!battery.percentage) return battery.levelText.empty() ? palette.secondary : palette.primary;
            if (*battery.percentage <= 10) return ParseColor(environment.dark ? L"#FF9090" : L"#B42318", palette.primary);
            if (*battery.percentage <= 20) return ParseColor(environment.dark ? L"#F5C56B" : L"#8A5700", palette.primary);
            return palette.accent;
        }

        void Ring(ID2D1DeviceContext* context, float x, float y, float radius,
            const PeripheralDevice& device, const PeripheralBatteryReading* primary,
            const Draw::Palette& palette, const CardEnvironment& environment)
        {
            auto& graphics = *environment.graphics;
            if (!primary || primary->percentage != 100) graphics.CircularArc(context, x, y, radius, 0, 360, palette.track);
            const auto segment = [&](const PeripheralBatteryReading* part, float start, float sweep)
            {
                if (!part || part->percentage.value_or(0) <= 0) return;
                graphics.CircularArc(context, x, y, radius, start, sweep * (*part->percentage / 100.f),
                    BatteryColor(*part, !PeripheralTaskbar::IsLive(device), palette, environment));
            };

            // Keep both ears on their own side and the case below them.
            // A missing part has no fill. Never synthesize an overall percentage.
            if (primary) { segment(primary, 0, 360); return; }
            const PeripheralBatteryReading *left{}, *right{}, *caseBattery{};
            for (const auto& part : device.batteries)
            {
                if (part.role == L"left") left = &part;
                else if (part.role == L"right") right = &part;
                else if (part.role == L"case") caseBattery = &part;
            }
            if (!left && !right)
            {
                // Independent numbered batteries have fixed sectors. Missing
                // slots stay empty and duplicate numbers never paint over one another.
                const PeripheralBatteryReading* slots[8]{};
                unsigned count = 0;
                for (const auto& part : device.batteries)
                {
                    auto n = PeripheralTaskbar::PartNumber(part.role);
                    if (!n || slots[n - 1]) return;
                    slots[n - 1] = &part;
                    count = std::max(count, n);
                }
                if (count > 3)
                {
                    // Top and bottom rows both run left-to-right, just like the labels.
                    const unsigned columns = (count + 1) / 2;
                    const float arc = 360.f / count;
                    const float origin = -.5f * columns * arc;
                    for (unsigned i = 0; i < count; ++i)
                    {
                        const unsigned sector = i < columns ? i : columns + count - i - 1;
                        segment(slots[i], origin + sector * arc + 4, arc - 8);
                    }
                    return;
                }
                left = slots[0]; right = slots[1]; caseBattery = slots[2];
            }
            const float span = caseBattery ? 112.f : 172.f;
            segment(left, -4, -span);
            segment(right, 4, span);
            if (caseBattery) segment(caseBattery, 124, 112);
        }
    }

    void PeripheralBattery(ID2D1DeviceContext* context, const Snapshot& snapshot,
        const CardEnvironment& environment, Layout::Table& regions, float widthDip, float heightDip,
        const Interaction& interaction, int page, std::vector<PeripheralName>* names)
    {
        if (!context || !environment.graphics) return;
        auto& graphics = *environment.graphics;
        const auto palette = Draw::Colors(environment);
        const auto& state = snapshot.peripheralBattery;
        const bool detailed = state.mode == L"detailed";
        const auto selected = state.Selected();
        page = state.ClampPage(page);
        const auto text = [&](const std::wstring& value, float size, Color color, D2D1_RECT_F rect,
            int weight = 400, DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT vertical = DWRITE_PARAGRAPH_ALIGNMENT_NEAR)
        { Draw::Text(context, graphics, value, environment.fontFamily, size, weight, color, rect, align,
            false, false, false, vertical); };
        const auto fittedText = [&](const std::wstring& value, float size, int weight, Color color,
            D2D1_RECT_F rect, DWRITE_TEXT_ALIGNMENT align, float bolt = 0.f)
        {
            // Reserve the bolt on the leading side. The measured pair stays
            // centered in tiles and percentages share a right edge in rows.
            const float reserve = bolt > 0 ? bolt + 2 : 0;
            rect.left += reserve;
            const auto layout = Draw::FittedValueLayout(graphics, value, environment.fontFamily, size, weight,
                rect.right - rect.left, rect.bottom - rect.top, align);
            const auto brush = graphics.Brush(context, color);
            if (!layout || !brush) return;
            DWRITE_TEXT_METRICS metrics{};
            if (bolt > 0 && SUCCEEDED(layout->GetMetrics(&metrics)))
                DrawGlyph(context, Glyph::Lightning, color, rect.left + metrics.left - reserve,
                    (rect.top + rect.bottom - bolt) / 2, bolt);
            context->DrawTextLayout({rect.left, rect.top}, layout.Get(), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        };
        constexpr float left = Layout::Padding;
        const float edge = widthDip - left;
        text(L"外设电量", 14, palette.primary, Draw::Rect(left, left, 200, Layout::HeaderBottom),
            600, DWRITE_TEXT_ALIGNMENT_LEADING, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        const auto button = [&](int id, D2D1_RECT_F rect, const std::wstring& action,
            const std::wstring& label, bool enabled = true)
        {
            Draw::ControlBackground(context, rect, 9, palette.fill, palette.accent, interaction, id, enabled);
            Draw::AddButton(regions, id, rect, action, label, enabled);
        };
        const auto mode = Draw::Rect(edge - 104, Layout::Padding, edge - 40, Layout::HeaderBottom);
        button(600, mode, detailed ? L"peripheralMode:compact" : L"peripheralMode:detailed",
            detailed ? L"切换为缩略模式" : L"切换为详细模式");
        text(detailed ? L"缩略" : L"详细", 12, palette.primary,
            mode, 600, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        const auto refresh = Draw::Rect(edge - 28, Layout::Padding, edge, Layout::HeaderBottom);
        button(601, refresh, L"refreshPeripheralBatteries", state.refreshing ? L"正在刷新" : L"刷新", !state.refreshing);
        DrawGlyph(context, Glyph::Refresh, interaction.glass
            ? WithAlpha(palette.primary, state.refreshing ? 0.4f : 0.9f)
            : state.refreshing ? palette.secondary : palette.primary,
            (refresh.left + refresh.right - 16) / 2, (refresh.top + refresh.bottom - 16) / 2, 16);

        const int first = page * state.PageSize();
        for (int item = 0; item < state.PageSize() && first + item < static_cast<int>(selected.size()); ++item)
        {
            const auto& device = *selected[first + item];
            const float tileWidth = (edge - left - 2 * 8) / 3;
            const float x = detailed ? left : left + item * (tileWidth + 8);
            const float y = Layout::PeripheralRowTop + (detailed ? item * 50.f : 0.f);
            const float right = detailed ? edge : x + tileWidth;
            const auto* primary = PrimaryBattery(device);
            const bool live = PeripheralTaskbar::IsLive(device);
            const auto colorFor = [&](const PeripheralBatteryReading& battery)
            { return BatteryColor(battery, !live, palette, environment); };
            const auto primaryColor = primary ? colorFor(*primary) : palette.secondary;
            const int count = static_cast<int>(device.batteries.size());
            const bool multiple = count > 1;
            const int columns = detailed ? (count + 2) / 3 : std::max(2, (count + 1) / 2);
            const float valuesLeft = detailed ? right - std::min(208.f, 104.f * columns) : x;
            const float nameRight = multiple ? valuesLeft - 12 : 270;
            const auto iconColor = live ? palette.primary : palette.secondary;
            if (detailed)
            {
                Draw::FillRound(context, Draw::Rect(x, y + 4, x + 36, y + 40), 18, palette.fill);
                DrawPeripheralIcon(graphics, context, device.kind, iconColor, x + 6, y + 10, 24);
                DeviceName(context, graphics, device, environment, palette.primary,
                    Draw::Rect(60, y + 1, nameRight, y + 20), 13, false, names);
                fittedText(Status(device, StatusFormat::Detailed), 11, 400, palette.secondary,
                    Draw::Rect(60, y + 21, nameRight, y + 37), DWRITE_TEXT_ALIGNMENT_LEADING);
                if (!multiple && primary && primary->percentage)
                    Draw::Progress(context, Draw::Rect(60, y + 41, nameRight, y + 44),
                        *primary->percentage / 100.f, palette.track, primaryColor, false);
            }
            else
            {
                Ring(context, x + tileWidth / 2, y + 24, 22, device, primary, palette, environment);
                DrawPeripheralIcon(graphics, context, device.kind, iconColor, x + tileWidth / 2 - 12, y + 12, 24);
                DeviceName(context, graphics, device, environment, palette.primary, Draw::Rect(x + 2, Layout::PeripheralCompactNameTop,
                    right - 2, Layout::PeripheralCompactNameTop + Layout::PeripheralCompactNameHeight),
                    12, true, names);
                fittedText(Status(device, StatusFormat::Compact), 10.5f, 400, palette.secondary,
                    Draw::Rect(x + 2, Layout::PeripheralCompactStatusTop, right - 2,
                        Layout::PeripheralCompactStatusTop + Layout::PeripheralCompactStatusHeight),
                    DWRITE_TEXT_ALIGNMENT_CENTER);
            }

            std::wstring accessible = device.name + L", " + Status(device, StatusFormat::Accessible);
            // A selected device pending its first reading gets the same explicit
            // unknown value and charging state in the visual and accessible text.
            const PeripheralBatteryReading missing{};
            for (int index = 0; index < std::max(1, count); ++index)
            {
                const auto& battery = count ? device.batteries[index] : missing;
                auto role = PeripheralTaskbar::PartLabel(battery.role, true);
                if (multiple && role.empty()) role = L"主";
                const auto value = Value(battery);
                accessible += L", " + (role.empty() ? value : role + L" " + value);
                if (multiple && PeripheralTaskbar::PartNumber(battery.role))
                    role = std::wstring(L"#") + battery.role.back();
                const auto label = role.empty() ? value : role + L" " + value;
                if (live)
                    accessible += !battery.charging.has_value() ? L", 充电状态未知" :
                        *battery.charging ? L", 充电中" : L", 未充电";
                const bool charging = live && battery.charging == true;

                const auto color = primary == &battery ? primaryColor : colorFor(battery);
                const auto align = detailed ? DWRITE_TEXT_ALIGNMENT_TRAILING : DWRITE_TEXT_ALIGNMENT_CENTER;
                if (!multiple)
                {
                    const auto rect = detailed ? Draw::Rect(278, y + 5, right, y + 39) :
                        Draw::Rect(x + 2, Layout::PeripheralCompactDetailsTop,
                            right - 2, Layout::PeripheralCompactDetailsTop + 2 * Layout::PeripheralCompactDetailHeight);
                    const float size = detailed ? (battery.percentage && role.empty() ? 24.f : 18.f) : 17.f;
                    fittedText(label, size, 600, color, rect, align, charging ? 16.f : 0.f);
                    continue;
                }

                // Keep left/right side by side in tiles. Center a lone case
                // beneath them, and keep labels and digits aligned in list rows.
                const int row = index / columns;
                const int rows = (count + columns - 1) / columns;
                const int cells = detailed ? columns : std::min(columns, count - row * columns);
                const float cellWidth = (right - valuesLeft) / cells;
                const float cellLeft = valuesLeft + (index % columns) * cellWidth;
                const float rowHeight = (detailed ? 45.f : 2 * Layout::PeripheralCompactDetailHeight) / rows;
                const float top = (detailed ? y : Layout::PeripheralCompactDetailsTop) + row * rowHeight;
                auto rect = Draw::Rect(cellLeft + 1, top, cellLeft + cellWidth - 1, top + rowHeight);
                if (detailed)
                {
                    const auto column = index % columns;
                    if (column) rect.left += 5;
                    if (column + 1 < columns) rect.right -= 5;
                    const float labelWidth = std::min(24.f, cellWidth * .28f);
                    fittedText(role, 11, 400, palette.secondary,
                        Draw::Rect(rect.left, top, rect.left + labelWidth, rect.bottom), DWRITE_TEXT_ALIGNMENT_CENTER);
                    rect.left += labelWidth;
                }
                const float size = detailed ? 13.f : (rows == 1 ? 12.f : 10.5f);
                fittedText(detailed ? value : label, size, 600, color, rect, align,
                    charging ? (detailed ? 12.f : 8.f) : 0.f);
            }
            Layout::Region reading;
            reading.id = 610 + item; reading.type = Layout::RegionType::Text;
            reading.bounds = {static_cast<LONG>(x), static_cast<LONG>(y), static_cast<LONG>(right),
                static_cast<LONG>(detailed ? y + 48 : Layout::PeripheralCompactStatusTop + Layout::PeripheralCompactStatusHeight)};
            reading.name = std::move(accessible); reading.action = L"peripheralReading"; reading.focusable = false;
            regions.Add(std::move(reading));
        }

        const float footer = Layout::PagingTop(heightDip);
        text(state.refreshing ? L"正在刷新…" : L"",
            11, palette.secondary, Draw::Rect(left, footer + 4, 220, footer + 22));
        const auto previous = Draw::Rect(edge - 140, footer, edge - 112, footer + Layout::PagingHeight);
        const auto next = Draw::Rect(edge - 28, footer, edge, footer + Layout::PagingHeight);
        const bool canPrevious = page > 0, canNext = page + 1 < state.PageCount();
        button(602, previous, L"peripheralPage:previous", L"上一页", canPrevious);
        button(603, next, L"peripheralPage:next", L"下一页", canNext);
        const auto pageInk = [&](bool enabled)
        {
            if (environment.highContrast) return enabled ? palette.primary : palette.secondary;
            if (interaction.glass) return WithAlpha(palette.primary, enabled ? 0.9f : 0.3f);
            return enabled ? palette.primary : WithAlpha(palette.secondary, .45f);
        };
        text(L"‹", 18, pageInk(canPrevious), previous,
            600, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        text(L"›", 18, pageInk(canNext), next,
            600, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        text(std::to_wstring(page + 1) + L" / " + std::to_wstring(state.PageCount()), 11, palette.secondary,
            Draw::Rect(edge - 108, footer, edge - 32, footer + Layout::PagingHeight),
            400, DWRITE_TEXT_ALIGNMENT_CENTER, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
    }
}
