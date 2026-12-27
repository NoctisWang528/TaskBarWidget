#include "CardPch.h"
#include "CardDraw.h"

#include <cwctype>

namespace Cards::Paint
{
    namespace
    {
        constexpr size_t HourPageSize{ 6 }, DayPageSize{ 5 };
        bool HasValue(const std::wstring& value) { return !value.empty() && value != L"--"; }
        const std::wstring& ShownCity(const WeatherState& weather)
        {
            return weather.stale && HasValue(weather.lastSuccessCity) ? weather.lastSuccessCity : weather.city;
        }
        bool HasWeather(const WeatherState& weather)
        {
            return HasValue(ShownCity(weather)) && (weather.hasData || HasValue(weather.temperature) ||
                HasValue(weather.weather) || !weather.forecast.empty() || !weather.hourly.empty() || !weather.alerts.empty() ||
                HasValue(weather.airQuality) || HasValue(weather.airCategory) ||
                HasValue(weather.pm25) || HasValue(weather.pm10));
        }
        std::optional<std::chrono::year_month_day> Date(const std::wstring& text)
        {
            if (text.size() < 10 || text[4] != L'-' || text[7] != L'-' ||
                (text.size() > 10 && text[10] != L'T' && text[10] != L' ')) return {};
            for (size_t i : { 0, 1, 2, 3, 5, 6, 8, 9 })
                if (text[i] < L'0' || text[i] > L'9') return {};
            const int year = (text[0] - L'0') * 1000 + (text[1] - L'0') * 100 +
                (text[2] - L'0') * 10 + text[3] - L'0';
            const unsigned month = (text[5] - L'0') * 10 + text[6] - L'0';
            const unsigned day = (text[8] - L'0') * 10 + text[9] - L'0';
            const std::chrono::year_month_day date{ std::chrono::year{year},
                std::chrono::month{month}, std::chrono::day{day} };
            return year >= 1601 && date.ok() ? std::optional{date} : std::nullopt;
        }
        int Minutes(const std::wstring& text)
        {
            const size_t start = text.size() > 10 && Date(text) ? 11 : 0;
            if (text.size() < start + 5 || text[start + 2] != L':') return -1;
            for (size_t i : { start, start + 1, start + 3, start + 4 })
                if (text[i] < L'0' || text[i] > L'9') return -1;
            const int hour = (text[start] - L'0') * 10 + text[start + 1] - L'0';
            const int minute = (text[start + 3] - L'0') * 10 + text[start + 4] - L'0';
            size_t end = start + 5;
            if (text.size() > end && text[end] == L':')
            {
                if (text.size() < end + 3 || text[end + 1] < L'0' || text[end + 1] > L'5' ||
                    text[end + 2] < L'0' || text[end + 2] > L'9') return -1;
                end += 3;
            }
            if (text.size() > end && text.substr(end) != L"Z")
            {
                if (text.size() != end + 6 || (text[end] != L'+' && text[end] != L'-') ||
                    text[end + 3] != L':' || Minutes(text.substr(end + 1)) < 0) return -1;
            }
            return hour < 24 && minute < 60 ? hour * 60 + minute : -1;
        }
        std::wstring Clock(int minutes)
        {
            if (minutes < 0) return L"--:--";
            wchar_t clock[6]{};
            swprintf_s(clock, L"%02d:%02d", minutes / 60, minutes % 60);
            return clock;
        }
        bool Night(int minutes)
        {
            return minutes >= 0 && (minutes >= 20 * 60 || minutes < 6 * 60);
        }
        std::wstring DayLabel(const std::wstring& text, const std::wstring& observed)
        {
            const auto date = Date(text);
            if (!date) return HasValue(text) && text.size() <= 32 && text.find(L'-') == std::wstring::npos ? text : L"日期未知";
            if (date == Date(observed)) return L"今天";
            static const wchar_t* weekdays[] = { L"周日", L"周一", L"周二", L"周三", L"周四", L"周五", L"周六" };
            const auto weekday = std::chrono::weekday{std::chrono::sys_days{*date}}.c_encoding();
            return std::to_wstring(unsigned(date->month())) + L"/" +
                std::to_wstring(unsigned(date->day())) + L" " + weekdays[weekday];
        }
        size_t PageStart(int offset, size_t count, size_t pageSize)
        {
            if (!count) return 0;
            return std::min(static_cast<size_t>(std::max(0, offset)) / pageSize,
                (count - 1) / pageSize) * pageSize;
        }
        // Reject mismatched units rather than turning rainfall into probability.
        std::wstring Unit(const std::wstring& value, const std::wstring& unit, double maximum = 1e6)
        {
            if (!HasValue(value)) return L"--";
            wchar_t* end{};
            const double number = std::wcstod(value.c_str(), &end);
            if (end == value.c_str() || !std::isfinite(number) || number < 0 || number > maximum) return L"--";
            while (std::iswspace(*end)) ++end;
            auto suffix = std::wstring(end);
            while (!suffix.empty() && std::iswspace(suffix.back())) suffix.pop_back();
            if (!suffix.empty() && suffix != unit) return L"--";
            std::wstring numeric(value.c_str(), static_cast<size_t>(end - value.c_str()));
            while (!numeric.empty() && std::iswspace(numeric.back())) numeric.pop_back();
            return numeric + (unit.empty() || unit == L"%" ? L"" : L" ") + unit;
        }
        std::wstring Precipitation(const std::wstring& mm, const std::wstring& percent)
        {
            return mm == L"--" ? percent : percent == L"--" ? mm : mm + L" · " + percent;
        }
        bool TemperatureNumber(const std::wstring& value, float& result)
        {
            if (!HasValue(value)) return false;
            wchar_t* end = nullptr;
            const double parsed = std::wcstod(value.c_str(), &end);
            if (end == value.c_str() || !std::isfinite(parsed)) return false;
            while (*end == L' ') ++end;
            if (*end && std::wstring(end) != L"\u00b0" && std::wstring(end) != L"\u2103" &&
                std::wstring(end) != L"\u00b0C") return false;
            result = static_cast<float>(parsed);
            return std::isfinite(result);
        }
        std::wstring Temperature(const std::wstring& value)
        {
            float number{};
            return TemperatureNumber(value, number) ? FormatTemperature(value) : L"--";
        }
        void SunPath(ID2D1DeviceContext* context, const CardEnvironment& environment,
            const Draw::Palette& palette, float left, float right, int sunrise, int sunset, int observed)
        {
            if (right <= left || sunrise < 0 || sunset <= sunrise) return;
            auto& graphics = *environment.graphics;
            ID2D1Factory* factory = graphics.D2DFactory();
            winrt::com_ptr<ID2D1PathGeometry> path;
            winrt::com_ptr<ID2D1GeometrySink> sink;
            if (!factory || FAILED(factory->CreatePathGeometry(path.put())) || FAILED(path->Open(sink.put()))) return;

            // A quadratic with linear x keeps the daylight fraction and marker on the same curve.
            constexpr float horizon = 178, rise = 19;
            sink->BeginFigure({ left, horizon }, D2D1_FIGURE_BEGIN_HOLLOW);
            sink->AddQuadraticBezier(D2D1::QuadraticBezierSegment(
                { (left + right) * .5f, horizon - 2 * rise }, { right, horizon }));
            sink->EndFigure(D2D1_FIGURE_END_OPEN);
            if (FAILED(sink->Close())) return;

            const auto track = graphics.Brush(context, environment.highContrast ? palette.primary : palette.track);
            if (track)
            {
                context->DrawLine({ left, horizon }, { right, horizon }, track.Get(), .75f);
                context->DrawGeometry(path.get(), track.Get(), 1.25f);
            }
            if (observed < 0) return;
            const float t = std::clamp(static_cast<float>(observed - sunrise) / (sunset - sunrise), 0.f, 1.f);
            const D2D1_POINT_2F point{ left + (right - left) * t, horizon - 4 * rise * t * (1 - t) };
            const Color gold = environment.highContrast ? palette.accent :
                environment.dark ? Color{ 1, .79f, .34f } : Color{ .89f, .52f, .04f };
            const auto sun = graphics.Brush(context, gold);
            if (!sun) return;
            if (t > 0)
            {
                context->PushAxisAlignedClip(Draw::Rect(left - 2, horizon - rise - 2, point.x, horizon + 2),
                    D2D1_ANTIALIAS_MODE_ALIASED);
                context->DrawGeometry(path.get(), sun.Get(), 2.f);
                context->PopAxisAlignedClip();
            }
            context->FillEllipse(D2D1::Ellipse(point, 3.75f, 3.75f), sun.Get());
        }

        // One brush in card coordinates keeps each temperature the same colour across rows and pages.
        winrt::com_ptr<ID2D1LinearGradientBrush> TemperatureGradient(ID2D1DeviceContext* context,
            float left, float width, float minimum, float span, bool dark)
        {
            const D2D1_GRADIENT_STOP stops[] = {
                { 0.f, D2D1::ColorF(dark ? 0x939DFF : 0x5866CF) },       // -20
                { 1.f / 6, D2D1::ColorF(dark ? 0x69ADFF : 0x347DDA) },
                { 2.f / 6, D2D1::ColorF(dark ? 0x53CCF6 : 0x139CC9) },
                { 3.f / 6, D2D1::ColorF(dark ? 0x48D7BF : 0x16AA99) },
                { 4.f / 6, D2D1::ColorF(dark ? 0xA8DA67 : 0x8BBC42) },
                { 5.f / 6, D2D1::ColorF(dark ? 0xFFBF58 : 0xEE9D28) },
                { 1.f, D2D1::ColorF(dark ? 0xFF8073 : 0xE65540) } };    // 40
            const float start = left + (-20.f - minimum) / span * width;
            const float end = left + (40.f - minimum) / span * width;
            winrt::com_ptr<ID2D1GradientStopCollection> collection;
            winrt::com_ptr<ID2D1LinearGradientBrush> brush;
            if (end > start && SUCCEEDED(context->CreateGradientStopCollection(stops, 7, collection.put())))
                context->CreateLinearGradientBrush(D2D1::LinearGradientBrushProperties(
                    { start, 0 }, { end, 0 }), collection.get(), brush.put());
            return brush;
        }

        void AlertIcon(ID2D1DeviceContext* context, const CardEnvironment& environment,
            const Draw::Palette& palette, const std::wstring& level, float x, float y)
        {
            // Use only the reported colour. Unknown levels and high contrast keep the system ink.
            Color fill = palette.primary;
            if (!environment.highContrast)
            {
                if (level == L"黄色") fill = { 1, .78f, .14f };
                else if (level == L"琥珀色") fill = { 1, .67f, .08f };
                else if (level == L"橙色") fill = { 1, .54f, .15f };
                else if (level == L"红色") fill = { 1, .32f, .29f };
                else if (level == L"蓝色") fill = { .26f, .62f, 1 };
                else if (level == L"绿色") fill = { .22f, .76f, .49f };
                else if (level == L"紫色") fill = { .72f, .52f, .98f };
                else if (level == L"灰色") fill = { .54f, .55f, .58f };
                else if (level == L"白色") fill = { 1, 1, 1 };
                else if (level == L"黑色") fill = { .07f, .07f, .07f };
            }
            const float brightness = .299f * fill.r + .587f * fill.g + .114f * fill.b;
            const Color mark = environment.highContrast ? palette.panel :
                brightness > .5f ? Color{ .09f, .08f, .07f } : Color{ 1, 1, 1 };
            const auto circle = Draw::Rect(x - 6, y - 6, x + 6, y + 6);
            Draw::FillRound(context, circle, 6, fill);
            if (!environment.highContrast && (environment.dark ? level == L"黑色" : level == L"白色"))
                Draw::StrokeRound(context, circle, 6, palette.secondary, 1);
            Draw::FillRound(context, Draw::Rect(x - .8f, y - 3.7f, x + .8f, y + .9f), .8f, mark);
            Draw::FillRound(context, Draw::Rect(x - .9f, y + 2, x + .9f, y + 3.8f), .9f, mark);
        }

        void TextBlock(ID2D1DeviceContext* context, const CardEnvironment& environment,
            const std::wstring& text, float left, float top, float width, float size, int weight, Color color)
        {
            if (text.empty() || width <= 0.0f || !environment.graphics) return;
            auto& graphics = *environment.graphics;
            const auto format = graphics.TextFormat(environment.fontFamily, size, weight,
                DWRITE_TEXT_ALIGNMENT_LEADING, true);
            if (!format || !graphics.DWrite()) return;
            winrt::com_ptr<IDWriteTextLayout> layout;
            if (FAILED(graphics.DWrite()->CreateTextLayout(text.c_str(), static_cast<UINT32>(text.size()),
                format, width, 100000.0f, layout.put()))) return;
            if (context)
            {
                const auto brush = graphics.Brush(context, color);
                if (brush) context->DrawTextLayout(D2D1::Point2F(left, top), layout.get(), brush.Get());
            }
        }
        std::wstring Status(const WeatherState& weather)
        {
            std::vector<std::wstring> parts;
            const auto append = [&](const std::wstring& part)
            {
                if (HasValue(part) && std::find(parts.begin(), parts.end(), part) == parts.end())
                    parts.push_back(part);
            };
            if (weather.updating) append(L"正在更新");
            if (weather.stale) append(HasValue(weather.lastSuccessCity)
                ? L"当前显示上次成功数据（" + weather.lastSuccessCity + L"）" : L"当前显示上次成功数据");
            if (weather.state == L"error" || !HasWeather(weather)) append(weather.message);
            append(weather.alertsError);
            append(weather.airError);
            append(weather.hourlyError);
            std::wstring text;
            for (const auto& part : parts) text += (text.empty() ? L"" : L" · ") + part;
            return text;
        }
        std::wstring EmptyText(const WeatherState& weather)
        {
            const auto status = Status(weather);
            if (!HasValue(ShownCity(weather)))
                return L"还没有设置天气城市。设置城市后，这里会显示当前天气和预报。" +
                    (status.empty() ? std::wstring{} : L" · " + status);
            return status.empty() ? L"当前天气来源还没有完整数据。可以稍后刷新，或在天气设置中切换来源。" : status;
        }
        std::wstring AirText(const WeatherState& weather)
        {
            std::wstring text;
            const auto append = [&](const std::wstring& part)
            {
                if (HasValue(part)) text += (text.empty() ? L"" : L" · ") + part;
            };
            if (HasValue(weather.airQuality))
            {
                const auto standard = HasValue(weather.airIndexName) ? weather.airIndexName :
                    HasValue(weather.airIndexCode) ? weather.airIndexCode : L"AQI（标准未提供）";
                append(standard + L" " + weather.airQuality);
            }
            append(weather.airCategory);
            if (!HasValue(weather.airQuality))
            {
                if (HasValue(weather.pm25)) append(L"PM2.5 " + weather.pm25 + L" " +
                    (HasValue(weather.pm25Unit) ? weather.pm25Unit : L"（单位未提供）"));
                if (HasValue(weather.pm10)) append(L"PM10 " + weather.pm10 + L" " +
                    (HasValue(weather.pm10Unit) ? weather.pm10Unit : L"（单位未提供）"));
            }
            return text.empty() ? text : L"空气质量 · " + text;
        }
        void StatusLine(ID2D1DeviceContext* context, const Snapshot& snapshot,
            const CardEnvironment& environment, float left, float top, float width,
            Layout::Table& regions)
        {
            const auto status = Status(snapshot.weather);
            if (status.empty()) return;
            auto& graphics = *environment.graphics;
            const auto palette = Draw::Colors(environment);
            Draw::Text(context, graphics, status, environment.fontFamily, 10.5f, 400, palette.secondary,
                Draw::Rect(left, top, left + width, top + 14));
            Draw::AddText(regions, 450, Draw::Rect(left, top, left + width, top + 14), status);
        }
    }

    float WeatherHeight(const Snapshot& snapshot, const CardEnvironment&, float)
    {
        const auto& weather = snapshot.weather;
        if (!HasWeather(weather)) return 152.0f;  // compact empty state, no forecast/alert/metrics
        const bool hasAlert = !weather.alerts.empty();
        const bool hasStatus = !Status(weather).empty();
        // The forecast list keeps its fixed 212..324 region so page transitions
        // stay stable; only the optional alert/status rows grow the card below it.
        float bottom = 324.0f;
        if (hasAlert || hasStatus) bottom = 340.0f;
        if (hasAlert && hasStatus) bottom = 354.0f;
        return bottom + Layout::Padding;
    }

    void Weather(ID2D1DeviceContext* context, const Snapshot& snapshot, const CardEnvironment& environment,
        Layout::Table& regions, float widthDip, float heightDip, const Interaction& interaction)
    {
        if (!context || !environment.graphics) return;
        auto& graphics = *environment.graphics;
        const auto palette = Draw::Colors(environment);
        const auto& weather = snapshot.weather;
        const bool hasWeather = HasWeather(weather);
        const bool hasAlert = hasWeather && !weather.alerts.empty();
        const float left = Layout::Padding, right = widthDip - Layout::Padding;
        const float width = right - left;
        const auto text = [&](const std::wstring& value, float x, float y, float w, float h,
            float size, int weight, Color ink, DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT_LEADING)
        {
            Draw::Text(context, graphics, value, environment.fontFamily, size, weight, ink,
                Draw::Rect(x, y, x + w, y + h), align, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        };
        auto cityInteraction = interaction;
        cityInteraction.glass = false;
        const auto button = [&](int id, D2D1_RECT_F rect, const std::wstring& action,
            const std::wstring& label, bool enabled, bool selected = false)
        {
            if (id != 404 && id != 405)
                Draw::ControlBackground(context, rect, id == 400 ? 14.f : 6.f, WithAlpha(palette.fill, 0),
                    palette.accent, id == 401 ? cityInteraction : interaction, id, enabled);
            else if (interaction.focused == id)
                Draw::StrokeRound(context, rect, 14, palette.accent, 1.5f);
            Layout::Region region;
            region.id = id; region.bounds = RECT{ static_cast<LONG>(rect.left), static_cast<LONG>(rect.top),
                static_cast<LONG>(rect.right), static_cast<LONG>(rect.bottom) };
            region.action = action; region.name = label; region.enabled = enabled; region.selected = selected;
            regions.Add(std::move(region));
        };
        const float tabsLeft = right - 130;
        const auto cityRect = Draw::Rect(left, Layout::Padding, tabsLeft - 8, Layout::HeaderBottom);
        button(401, cityRect, L"openWeatherSettings", L"打开天气设置", true);
        Draw::Text(context, graphics, HasValue(ShownCity(weather)) ? ShownCity(weather) : L"设置天气城市",
            environment.fontFamily, 14, 600, palette.primary, Draw::Rect(left, Layout::Padding, cityRect.right - 4, Layout::HeaderBottom),
            DWRITE_TEXT_ALIGNMENT_LEADING, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        const auto tabs = Draw::Rect(tabsLeft - 2, Layout::Padding, tabsLeft + 90, Layout::HeaderBottom);
        // Decorative visuals must not reuse the paging input IDs 406/407.
        Draw::ControlBackground(context, tabs, 14, WithAlpha(palette.primary, .06f), palette.accent, interaction, 4406);
        const float selectedLeft = tabsLeft + (weather.forecastView ? 44.f : 0.f);
        const auto selection = Draw::Rect(selectedLeft, Layout::Padding + 2, selectedLeft + 44, Layout::HeaderBottom - 2);
        if (interaction.glass && interaction.compositedGlass)
        {
            if (interaction.glassControls)
            {
                GlassControl control;
                control.id = 4407; control.kind = GlassControl::Kind::Segment;
                control.bounds = selection; control.radius = 12; control.on = true;
                control.hover = std::max(interaction.Hover(404), interaction.Hover(405));
                control.pressed = interaction.pressed == 404 || interaction.pressed == 405;
                control.ink = palette.accent;
                interaction.glassControls->push_back(control);
            }
        }
        else if (environment.highContrast) Draw::FillRound(context, selection, 12, palette.primary);
        else Draw::FillRound(context, selection, 12, environment.dark ?
            WithAlpha(palette.primary, .18f) : Color{ 1, 1, 1, .9f });
        button(404, Draw::Rect(tabsLeft, Layout::Padding, tabsLeft + 44, Layout::HeaderBottom), L"weatherView:today", L"小时", true, !weather.forecastView);
        button(405, Draw::Rect(tabsLeft + 44, Layout::Padding, tabsLeft + 88, Layout::HeaderBottom), L"weatherView:forecast", L"多日", true, weather.forecastView);
        for (int tab = 0; tab < 2; ++tab)
            Draw::Text(context, graphics, tab ? L"多日" : L"小时", environment.fontFamily, 12, 600,
                (tab == 1) == weather.forecastView ? (environment.highContrast ? palette.panel : palette.primary) :
                    palette.secondary,
                Draw::Rect(tabsLeft + tab * 44, Layout::Padding, tabsLeft + (tab + 1) * 44, Layout::HeaderBottom),
                DWRITE_TEXT_ALIGNMENT_CENTER, false, false, false, DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        const auto refreshRect = Draw::Rect(right - 28, Layout::Padding, right, Layout::HeaderBottom);
        button(400, refreshRect, L"refreshWeather", L"刷新天气", !weather.updating);
        DrawGlyph(context, Glyph::Refresh, WithAlpha(palette.primary, weather.updating ? 0.4f : 0.9f),
            right - 22, 22, 16);

        if (!hasWeather)
        {
            const float statusTop = heightDip - Layout::Padding - 14.0f;
            StatusLine(context, snapshot, environment, left, statusTop, width, regions);
            const auto empty = EmptyText(weather);
            const float clipBottom = statusTop - 4.0f;
            context->PushAxisAlignedClip(Draw::Rect(left, 70, right, clipBottom), D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            TextBlock(context, environment, empty, left, 70, width, 12, 400, palette.primary);
            context->PopAxisAlignedClip();
            Draw::AddText(regions, 452, Draw::Rect(left, 70, right, clipBottom), empty);
            return;
        }

        const auto icon = [&](const std::wstring& kind, bool night, float x, float y, float size)
        {
            const auto symbol = SymbolFromKind(kind);
            if (!environment.highContrast)
                graphics.WeatherIcon(context, symbol, night, environment.dark, x, y, size);
            else
            {
                const auto ink = palette.primary;
                const auto shade = Mix(ink, palette.panel, .38f);
                const WeatherPalette contrast{ ink, ink, shade, ink, ink, ink, ink, ink, ink, ink };
                DrawWeatherSymbol(context, symbol, night, contrast, x, y, size);
            }
        };
        const int observed = Minutes(weather.observedAt);
        icon(weather.conditionKind, Night(observed), left, 51, 56);
        const auto temperature = Temperature(weather.temperature);
        const float temperatureLeft = left + 68;
        const float temperatureWidth = std::min(142.0f, width * 0.43f);
        float heroSize = 44;
        winrt::com_ptr<IDWriteTextLayout> hero;
        while (heroSize > 18)
        {
            const auto format = graphics.TextFormat(environment.fontFamily, heroSize, 300, DWRITE_TEXT_ALIGNMENT_LEADING, false);
            if (!format || !graphics.DWrite()) break;
            winrt::com_ptr<IDWriteTextLayout> layout;
            if (FAILED(graphics.DWrite()->CreateTextLayout(temperature.c_str(), static_cast<UINT32>(temperature.size()),
                format, temperatureWidth, 60, layout.put()))) break;
            DWRITE_TEXT_METRICS metrics{};
            if (FAILED(layout->GetMetrics(&metrics))) break;
            if (metrics.widthIncludingTrailingWhitespace <= temperatureWidth)
            {
                hero = std::move(layout);
                break;
            }
            // Estimate the next whole DIP, then verify it with the actual font.
            heroSize = std::clamp(std::ceil(heroSize * temperatureWidth / metrics.widthIncludingTrailingWhitespace),
                18.f, heroSize - 1);
        }
        if (hero)
        {
            hero->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            const auto brush = graphics.Brush(context, palette.primary);
            if (brush) context->DrawTextLayout({ temperatureLeft, 48 }, hero.get(), brush.Get(), D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        else text(temperature, temperatureLeft, 48, temperatureWidth, 60, heroSize, 300, palette.primary);
        const float conditionLeft = temperatureLeft + temperatureWidth + 8;
        text(weather.weather, conditionLeft, 59, right - conditionLeft, 22, 13, 600, palette.primary);
        const auto feelsLike = HasValue(weather.feelsLike) ? L"体感 " + Temperature(weather.feelsLike) : L"体感 --";
        text(feelsLike, conditionLeft, 83, right - conditionLeft, 18, 12, 400, palette.secondary);
        Draw::AddText(regions, 410, Draw::Rect(left, 48, right, 108),
            temperature + L" · " + weather.weather + L" · " + feelsLike);

        struct Metric { std::wstring label, value, accessible; };
        std::wstring wind = HasValue(weather.windSpeed) ? Unit(weather.windSpeed, L"km/h") : L"--";
        if (wind == L"--" && HasValue(weather.windScale)) wind = weather.windScale + L"级";
        const auto air = AirText(weather);
        const auto airLabel = HasValue(weather.airQuality) ? L"AQI" : HasValue(weather.airCategory) ? L"空气质量" :
            HasValue(weather.pm25) ? L"PM2.5" : HasValue(weather.pm10) ? L"PM10" : L"空气质量";
        const auto aqi = HasValue(weather.airQuality) ? weather.airQuality +
            (HasValue(weather.airCategory) ? L" " + weather.airCategory : L"") :
            HasValue(weather.airCategory) ? weather.airCategory :
            HasValue(weather.pm25) ? weather.pm25 + (HasValue(weather.pm25Unit) ? L" " + weather.pm25Unit : L"（单位未提供）") :
            HasValue(weather.pm10) ? weather.pm10 + (HasValue(weather.pm10Unit) ? L" " + weather.pm10Unit : L"（单位未提供）") : L"--";
        std::vector<Metric> metrics{ { L"湿度", Unit(weather.humidity, L"%", 100), L"" },
            { HasValue(weather.wind) ? weather.wind : L"风力", wind, L"风力 " + weather.wind + L" " + wind },
            { airLabel, aqi, air } };
        const auto uv = Unit(weather.uvIndex, L"");
        if (uv != L"--") metrics.push_back({ L"紫外线", uv, L"" });
        const auto mm = Unit(weather.precipitation, L"mm"), percent = Unit(weather.precipProbability, L"%", 100);
        const auto precip = Precipitation(mm, percent);
        if (precip != L"--") metrics.push_back({ mm != L"--" && percent != L"--" ? L"降水 " + percent : L"降水",
            mm != L"--" ? mm : percent, L"降水 " + precip });
        const float metricWidth = width / static_cast<float>(metrics.size());
        for (size_t i = 0; i < metrics.size(); ++i)
        {
            const float x = left + i * metricWidth;
            text(metrics[i].label, x, 115, metricWidth - 6, 14, 10.5f, 400, palette.secondary);
            text(metrics[i].value, x, 130, metricWidth - 6, 18, 11, 600, palette.primary);
            Draw::AddText(regions, 411 + static_cast<int>(i), Draw::Rect(x, 114, x + metricWidth - 4, 149),
                metrics[i].accessible.empty() ? metrics[i].label + L" " + metrics[i].value : metrics[i].accessible);
        }

        const int sunrise = Minutes(weather.sunrise), sunset = Minutes(weather.sunset);
        if (sunrise >= 0 || sunset >= 0)
        {
            const auto dawn = L"日出 " + Clock(sunrise), dusk = L"日落 " + Clock(sunset);
            text(dawn, left, 162, 75, 18, 11, 400, palette.secondary);
            text(dusk, right - 75, 162, 75, 18, 11, 400, palette.secondary, DWRITE_TEXT_ALIGNMENT_TRAILING);
            Draw::AddText(regions, 420, Draw::Rect(left, 157, right, 182), dawn + L" · " + dusk);
            SunPath(context, environment, palette, left + 82, right - 82, sunrise, sunset, observed);
        }
        else text(L"日出 / 日落时间暂无数据", left, 163, width, 18, 11, 400, palette.secondary,
            DWRITE_TEXT_ALIGNMENT_CENTER);

        // The lower panel reserves the same geometry in both views, on every page.
        const size_t pageSize = weather.PageSize();
        const size_t count = weather.PageItemCount();
        const size_t start = PageStart(weather.forecastOffset, count, pageSize);
        const auto page = count ? std::to_wstring(start / pageSize + 1) + L" / " +
            std::to_wstring((count + pageSize - 1) / pageSize) : L"";
        text(weather.forecastView ? L"每日预报" : L"逐小时预报", left, 186, width - 130, 24, 12, 600, palette.primary);
        text(page, right - 130, 186, 62, 24, 11, 400, palette.secondary, DWRITE_TEXT_ALIGNMENT_TRAILING);
        for (int i = 0; i < 2; ++i)
        {
            const auto rect = Draw::Rect(right - 60 + i * 32, 186, right - 32 + i * 32, 210);
            const bool enabled = i ? start + pageSize < count : start > 0;
            button(406 + i, rect, i ? L"weatherPage:next" : L"weatherPage:previous", i ? L"下一页" : L"上一页", enabled);
            const float centerX = (rect.left + rect.right) / 2, centerY = (rect.top + rect.bottom) / 2;
            const float direction = i ? 1.0f : -1.0f;
            const auto ink = graphics.Brush(context, enabled ? palette.primary :
                WithAlpha(palette.primary, environment.highContrast ? .55f : .32f));
            if (!ink) continue;
            const D2D1_POINT_2F tip{ centerX + direction * 2, centerY };
            context->DrawLine({ centerX - direction * 2, centerY - 4 }, tip, ink.Get(), 1.5f);
            context->DrawLine(tip, { centerX - direction * 2, centerY + 4 }, ink.Get(), 1.5f);
            context->FillEllipse(D2D1::Ellipse(tip, .75f, .75f), ink.Get());
        }
        if (!count)
        {
            const auto unavailable = weather.forecastView ? L"暂无每日预报" :
                HasValue(weather.hourlyError) ? weather.hourlyError : L"当前来源暂未提供逐小时预报";
            text(unavailable, left + 8, 251, width - 16, 40, 12, 400, palette.secondary, DWRITE_TEXT_ALIGNMENT_CENTER);
            Draw::AddText(regions, 430, Draw::Rect(left, 212, right, 322), unavailable);
        }
        else if (!weather.forecastView)
        {
            const float column = width / HourPageSize;
            for (size_t i = start; i < std::min(count, start + HourPageSize); ++i)
            {
                const auto& hour = weather.hourly[i];
                const float x = left + (i - start) * column;
                const int minutes = Minutes(hour.time);
                const auto time = Clock(minutes), degrees = Temperature(hour.temperature);
                text(time, x, 219, column, 18, 11.5f, 400, palette.secondary, DWRITE_TEXT_ALIGNMENT_CENTER);
                icon(hour.conditionKind, Night(minutes), x + (column - 32) / 2, 241, 32);
                text(degrees, x, 277, column, 20, 13, 600, palette.primary, DWRITE_TEXT_ALIGNMENT_CENTER);
                const auto amount = Unit(hour.precipitation, L"mm");
                const auto probability = Unit(hour.precipProbability, L"%", 100);
                const auto& rain = probability == L"--" ? amount : probability;
                text(rain, x, 300, column, 16, 11, 400, rain == L"--" ? palette.secondary :
                    environment.highContrast ? palette.primary : palette.accent, DWRITE_TEXT_ALIGNMENT_CENTER);
                Draw::AddText(regions, 430 + static_cast<int>(i - start), Draw::Rect(x, 214, x + column, 320),
                    time + L" · " + degrees + L" · 降水 " + Precipitation(amount, probability));
            }
        }
        else
        {
            float minimum{}, maximum{};
            bool hasRange = false;
            // One scale across all pages makes temperature bars comparable.
            for (const auto& day : weather.forecast)
            {
                float low{}, high{};
                if (!TemperatureNumber(day.min, low) || !TemperatureNumber(day.max, high)) continue;
                if (high < low) std::swap(low, high);
                if (!hasRange) { minimum = low; maximum = high; hasRange = true; }
                minimum = std::min(minimum, low); maximum = std::max(maximum, high);
            }
            const float span = std::max(1.0f, maximum - minimum);
            const float railLeft = left + 148, railRight = right - 43, railWidth = railRight - railLeft;
            winrt::com_ptr<ID2D1LinearGradientBrush> gradient;
            if (hasRange && !environment.highContrast && railWidth >= 4 && std::isfinite(span))
                gradient = TemperatureGradient(context, railLeft, railWidth, minimum, span, environment.dark);
            const auto track = graphics.Brush(context, environment.highContrast ? palette.border :
                WithAlpha(palette.primary, environment.dark ? .17f : .12f));
            for (size_t i = start; i < std::min(count, start + DayPageSize); ++i)
            {
                const auto& day = weather.forecast[i];
                const float y = 212 + (i - start) * 22;
                const auto label = DayLabel(day.date, weather.observedAt);
                float low{}, high{};
                const bool validLow = TemperatureNumber(day.min, low), validHigh = TemperatureNumber(day.max, high);
                auto lowText = validLow ? FormatTemperature(day.min) : L"--";
                auto highText = validHigh ? FormatTemperature(day.max) : L"--";
                if (validLow && validHigh && high < low)
                {
                    std::swap(low, high);
                    std::swap(lowText, highText);
                }
                text(label, left, y, 76, 22, 11.5f, label == L"今天" ? 600 : 400, palette.primary);
                icon(day.dayKind, false, left + 77, y - .5f, 23);
                text(lowText, left + 102, y, 38, 22, 11.5f, 400, palette.secondary, DWRITE_TEXT_ALIGNMENT_TRAILING);
                text(highText, right - 38, y, 38, 22, 11.5f, 600, palette.primary, DWRITE_TEXT_ALIGNMENT_TRAILING);
                const auto rain = Precipitation(Unit(day.precipitation, L"mm"), Unit(day.precipProbability, L"%", 100));
                Draw::AddText(regions, 440 + static_cast<int>(i - start), Draw::Rect(left, y, right, y + 22),
                    label + L" · " + day.weatherDay + L" · " + lowText + L" 至 " + highText + L" · 降水 " + rain);
                if (railWidth < 4) continue;
                const auto rail = Draw::Rect(railLeft, y + 8.5f, railRight, y + 13.5f);
                if (track) context->FillRoundedRectangle(D2D1::RoundedRect(rail, 2.5f, 2.5f), track.Get());
                if (!validLow || !validHigh || !std::isfinite(span)) continue;
                const float offset = std::min(railWidth - 4, std::clamp((low - minimum) / span, 0.0f, 1.0f) * railWidth);
                const float fillWidth = std::min(railWidth - offset, std::max(4.0f, (high - low) / span * railWidth));
                const auto fill = Draw::Rect(railLeft + offset, rail.top, railLeft + offset + fillWidth, rail.bottom);
                if (gradient) context->FillRoundedRectangle(D2D1::RoundedRect(fill, 2.5f, 2.5f), gradient.get());
                else Draw::FillRound(context, fill, 2.5f, palette.primary);
            }
        }
        if (hasAlert)
        {
            const auto& alert = weather.alerts[(GetTickCount64() / 4000) % weather.alerts.size()];
            const auto type = HasValue(alert.typeName) ? alert.typeName : HasValue(alert.type) ? alert.type : L"天气预警";
            const auto title = HasValue(alert.level) ? alert.level + L" · " + type : type;
            const auto description = HasValue(alert.text) ? alert.text : HasValue(alert.title) ? alert.title : title;
            const auto warning = description == title ? title : title + L" · " + description;
            AlertIcon(context, environment, palette, alert.level, left + 6, 333);
            text(warning, left + 17, 326, width - 17, 14, 10.5f, 400, palette.primary);
            Draw::AddText(regions, 452, Draw::Rect(left, 325, right, 340), warning);
        }
        StatusLine(context, snapshot, environment, left, hasAlert ? 340.0f : 326.0f, width, regions);
    }
}
