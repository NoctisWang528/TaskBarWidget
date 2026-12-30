#include "CardPch.h"
#include "TrafficCalendarFixture.h"
#include "CardDraw.h"
#include "CardMotion.h"
#include "CardProtocol.h"

#include <climits>
#include <cstring>
#include <filesystem>
#include <iostream>
#include <iterator>
#include <sstream>
#include <stdexcept>

namespace
{
    using namespace Cards;
    using Microsoft::WRL::ComPtr;

    void Require(bool condition, const std::string& message)
    {
        if (!condition) throw std::runtime_error("Card rendering: " + message);
    }

    void Check(HRESULT result, const char* operation, const std::string& label)
    {
        if (SUCCEEDED(result)) return;
        std::ostringstream error;
        error << label << ": " << operation << " HRESULT=0x" << std::hex << result;
        throw std::runtime_error(error.str());
    }

    struct Frame
    {
        Kind kind{};
        UINT width{}, height{};
        std::vector<unsigned char> pixels; // Packed BGRA, cropped back to card coordinates.
        Layout::Table regions;

        const unsigned char* Pixel(UINT x, UINT y) const
        {
            return pixels.data() + (static_cast<size_t>(y) * width + x) * 4;
        }
    };

    std::string Label(Kind kind, float scale, bool dark, D2D1_POINT_2F offset)
    {
        std::ostringstream text;
        text << WideToUtf8(IdOf(kind)) << " scale=" << scale << " theme=" << (dark ? "dark" : "light")
             << " atlas=(" << offset.x << ',' << offset.y << ')';
        return text.str();
    }

    enum class FrameBackground { Theme, Transparent, Gallery };

    // A dedicated context avoids disturbing the caller's target/state. It shares
    // the real Graphics device, text formats and mask resources with the painters.
    Frame Render(Graphics& graphics, Kind kind, const Snapshot& snapshot, bool dark,
        float scale, D2D1_POINT_2F offset, const Paint::Interaction& interaction = {},
        const Paint::CoverTransition& coverTransition = {}, FrameBackground background = FrameBackground::Theme,
        int peripheralPage = 0, bool highContrast = false, bool reducedMotion = false,
        Paint::TrafficLayer trafficLayer = Paint::TrafficLayer::All, const TrafficSelectionFrame* selection = nullptr)
    {
        const auto label = Label(kind, scale, dark, offset);
        CardEnvironment environment;
        environment.graphics = &graphics;
        environment.dark = dark;
        if (interaction.glass) environment.material.kind = MaterialKind::LiquidGlass;
        environment.highContrast = highContrast;
        environment.reducedMotion = reducedMotion;
        const float width = Layout::WidthDip(kind);
        const float height = Paint::MeasureHeight(kind, snapshot, environment, width, peripheralPage);
        Frame frame;
        frame.kind = kind;
        frame.width = static_cast<UINT>(std::ceil(width * scale));
        frame.height = static_cast<UINT>(std::ceil(height * scale));
        const auto size = D2D1::SizeU(frame.width + 144, frame.height + 64);
        ComPtr<ID2D1Device> device;
        graphics.ResourceContext()->GetDevice(device.GetAddressOf());
        ComPtr<ID2D1DeviceContext> context;
        Check(device->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context.GetAddressOf()),
            "CreateDeviceContext", label);
        const auto format = D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED);
        ComPtr<ID2D1Bitmap1> target, readback;
        Check(context->CreateBitmap(size, nullptr, 0,
            D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET, format, 96, 96), target.GetAddressOf()),
            "CreateBitmap(target)", label);
        Check(context->CreateBitmap(size, nullptr, 0, D2D1::BitmapProperties1(
            D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS_CANNOT_DRAW, format, 96, 96),
            readback.GetAddressOf()), "CreateBitmap(readback)", label);
        context->SetTarget(target.Get());
        context->BeginDraw();
        // Seed stale state deliberately: Configure must reset both DPI and units.
        context->SetDpi(144, 144);
        context->SetUnitMode(D2D1_UNIT_MODE_PIXELS);
        DrawScope::Configure(context.Get(), scale, offset);
        float dpiX{}, dpiY{};
        context->GetDpi(&dpiX, &dpiY);
        D2D1_MATRIX_3X2_F transform{};
        context->GetTransform(&transform);
        Require(dpiX == 96 && dpiY == 96 && context->GetUnitMode() == D2D1_UNIT_MODE_DIPS &&
            transform._11 == scale && transform._22 == scale && transform._12 == 0 && transform._21 == 0 &&
            transform.dx == offset.x && transform.dy == offset.y, label + ": Configure left stale DPI/transform");
        context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        if (background == FrameBackground::Gallery)
        {
            // Draw the host's fallback on an opaque matte to expose the silhouette.
            context->Clear(D2D1::ColorF(dark ? 0x101010u : 0xD8D8D8u));
            const auto color = Draw::FallbackColor(dark);
            Draw::FillRound(context.Get(), Draw::Rect(0, 0, width, height), Layout::CornerRadius,
                Color{color.R / 255.f, color.G / 255.f, color.B / 255.f, 1});
        }
        else if (background == FrameBackground::Transparent)
            context->Clear(D2D1::ColorF(0, 0, 0, 0));
        else if (highContrast)
        {
            const auto system = GetSysColor(COLOR_WINDOW);
            context->Clear(D2D1::ColorF(GetRValue(system) / 255.f, GetGValue(system) / 255.f, GetBValue(system) / 255.f));
        }
        else
            context->Clear(dark ? D2D1::ColorF(0.12f, 0.13f, 0.14f) : D2D1::ColorF(0.94f, 0.95f, 0.96f));
        switch (kind)
        {
        case Kind::Weather: Paint::Weather(context.Get(), snapshot, environment, frame.regions, width, height, interaction); break;
        case Kind::Traffic:
            Paint::Traffic(context.Get(), snapshot, environment, frame.regions, width, height, interaction,
                trafficLayer, selection);
            break;
        case Kind::AiUsage: Paint::AiUsage(context.Get(), snapshot, environment, frame.regions, width, height, interaction); break;
        case Kind::Display: Paint::Display(context.Get(), snapshot, environment, frame.regions, width, height, interaction, false); break;
        case Kind::Device: Paint::Device(context.Get(), snapshot, environment, frame.regions, width, height, interaction); break;
        case Kind::Media: Paint::Media(context.Get(), snapshot, coverTransition, {}, environment, frame.regions, width, height, interaction); break;
        case Kind::PeripheralBattery: Paint::PeripheralBattery(context.Get(), snapshot, environment, frame.regions, width, height, interaction, peripheralPage); break;
        case Kind::Update: Paint::Update(context.Get(), snapshot, environment, frame.regions, width, height, interaction); break;
        }
        Check(context->EndDraw(), "EndDraw", label);
        context->SetTarget(nullptr);
        Check(readback->CopyFromBitmap(nullptr, target.Get(), nullptr), "CopyFromBitmap", label);
        frame.pixels.resize(static_cast<size_t>(frame.width) * frame.height * 4);
        D2D1_MAPPED_RECT mapped{};
        Check(readback->Map(D2D1_MAP_OPTIONS_READ, &mapped), "Map", label);
        for (UINT y = 0; y < frame.height; ++y)
            std::memcpy(frame.pixels.data() + static_cast<size_t>(y) * frame.width * 4,
                mapped.bits + (y + static_cast<UINT>(offset.y)) * mapped.pitch +
                static_cast<UINT>(offset.x) * 4, static_cast<size_t>(frame.width) * 4);
        Check(readback->Unmap(), "Unmap", label);
        return frame;
    }

    void WritePng(Graphics& graphics, const Frame& frame, const std::filesystem::path& path, float scale)
    {
        const auto label = WideToUtf8(path.wstring());
        ComPtr<IWICStream> stream;
        Check(graphics.Wic()->CreateStream(stream.GetAddressOf()), "CreateStream", label);
        Check(stream->InitializeFromFilename(path.c_str(), GENERIC_WRITE), "InitializeFromFilename", label);
        ComPtr<IWICBitmapEncoder> encoder;
        Check(graphics.Wic()->CreateEncoder(GUID_ContainerFormatPng, nullptr, encoder.GetAddressOf()), "CreateEncoder", label);
        Check(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache), "Initialize encoder", label);
        ComPtr<IWICBitmapFrameEncode> output;
        Check(encoder->CreateNewFrame(output.GetAddressOf(), nullptr), "CreateNewFrame", label);
        Check(output->Initialize(nullptr), "Initialize frame", label);
        Check(output->SetSize(frame.width, frame.height), "SetSize", label);
        Check(output->SetResolution(96 * scale, 96 * scale), "SetResolution", label);
        WICPixelFormatGUID format = GUID_WICPixelFormat32bppBGRA;
        Check(output->SetPixelFormat(&format), "SetPixelFormat", label);
        Require(IsEqualGUID(format, GUID_WICPixelFormat32bppBGRA), label + ": encoder changed pixel format");
        // Opaque premultiplied BGRA also satisfies PNG's straight-alpha input.
        const auto opacityError = label + ": preview must be opaque";
        for (size_t i = 3; i < frame.pixels.size(); i += 4)
            Require(frame.pixels[i] == 255, opacityError);
        Check(output->WritePixels(frame.height, frame.width * 4, static_cast<UINT>(frame.pixels.size()),
            const_cast<BYTE*>(frame.pixels.data())), "WritePixels", label);
        Check(output->Commit(), "Commit frame", label);
        Check(encoder->Commit(), "Commit encoder", label);
    }

    bool Inside(float x, float y, const D2D1_RECT_F& bounds)
    {
        return x >= bounds.left && x < bounds.right && y >= bounds.top && y < bounds.bottom;
    }

    D2D1_RECT_F Bounds(const Layout::Region& region, float padding = 0)
    {
        return D2D1::RectF(region.bounds.left - padding, region.bounds.top - padding,
            region.bounds.right + padding, region.bounds.bottom + padding);
    }

    const char* PixelRegion(const Frame& frame, float x, float y)
    {
        if (frame.kind != Kind::Weather) return "other-card";
        // These are the fixed weather fixture's actual painter rectangles, not
        // exclusion masks: every category still participates in exact comparison.
        if (Inside(x, y, D2D1::RectF(16, 51, 72, 107)))
            return "weather.hero-icon";
        for (int row = 0; row < 5; ++row)
        {
            const float top = 212 + row * 22.0f;
            if (Inside(x, y, D2D1::RectF(93, top, 116, top + 23)))
                return "weather.forecast-icon";
            if (Inside(x, y, D2D1::RectF(164, top + 11, 325, top + 16)))
                return "weather.forecast-gradient-rail";
            if (Inside(x, y, D2D1::RectF(16, top + 4, 92, top + 22)) ||
                Inside(x, y, D2D1::RectF(122, top + 4, 156, top + 22)) ||
                Inside(x, y, D2D1::RectF(333, top + 4, 368, top + 22)))
                return "weather.forecast-text";
        }
        if (Inside(x, y, D2D1::RectF(16, 325, 368, 340))) return "weather.alert-text";
        if (Inside(x, y, D2D1::RectF(84, 48, 226, 106))) return "weather.temperature-text";
        if (Inside(x, y, D2D1::RectF(16, 114, 368, 149))) return "weather.summary-text";
        if (Inside(x, y, D2D1::RectF(16, 20, 230, 44))) return "weather.city-text";
        for (const auto& region : frame.regions.All())
            if (Inside(x, y, Bounds(region, 1))) return "weather.control";
        return "weather.other";
    }

    struct PixelDiff
    {
        size_t count{}, deltaOne{}, deltaTwo{}, deltaLarger{}, alpha{}, edge{};
        UINT left{UINT_MAX}, top{UINT_MAX}, right{}, bottom{};
        int maxChannelDelta{};

        void Add(const Frame& before, const Frame& after, UINT x, UINT y)
        {
            ++count;
            left = std::min(left, x); top = std::min(top, y);
            right = std::max(right, x + 1); bottom = std::max(bottom, y + 1);
            int delta{};
            for (int channel = 0; channel < 4; ++channel)
                delta = std::max(delta, std::abs(int(before.Pixel(x, y)[channel]) - int(after.Pixel(x, y)[channel])));
            maxChannelDelta = std::max(maxChannelDelta, delta);
            if (delta == 1) ++deltaOne;
            else if (delta == 2) ++deltaTwo;
            else ++deltaLarger;
            if (before.Pixel(x, y)[3] != after.Pixel(x, y)[3]) ++alpha;
            // Report whether changed pixels sit on high-contrast edges or flat
            // gradients. This is evidence only, never a displacement heuristic
            // used to waive the byte-exact assertion.
            int contrast{};
            for (const auto step : {POINT{-1, 0}, POINT{1, 0}, POINT{0, -1}, POINT{0, 1}})
            {
                const int nx = static_cast<int>(x) + step.x, ny = static_cast<int>(y) + step.y;
                if (nx < 0 || ny < 0 || nx >= static_cast<int>(before.width) || ny >= static_cast<int>(before.height)) continue;
                for (int channel = 0; channel < 3; ++channel)
                    contrast = std::max(contrast, std::abs(int(before.Pixel(x, y)[channel]) - int(before.Pixel(nx, ny)[channel])));
            }
            if (contrast >= 12) ++edge;
        }

        void Describe(std::ostringstream& text) const
        {
            text << "count=" << count << " bbox=[" << left << ',' << top << ',' << right << ',' << bottom
                 << ") max-channel-delta=" << maxChannelDelta << " pixel-max-delta{1=" << deltaOne
                 << ",2=" << deltaTwo << ",>2=" << deltaLarger << "} alpha-changes=" << alpha
                 << " high-contrast-edge-pixels=" << edge;
        }
    };

    // Exact comparison intentionally catches single-pixel shifts. Hover feedback
    // is allowed only in its control (plus stroke/blur support), never in labels.
    size_t Compare(const Frame& before, const Frame& after, float scale, const std::string& label,
        const D2D1_RECT_F& allowed = {}, int channelTolerance = 0, const D2D1_RECT_F& secondAllowed = {})
    {
        Require(before.width == after.width && before.height == after.height, label + ": frame size changed");
        Require(before.regions.All().size() == after.regions.All().size(), label + ": region count changed");
        for (const auto& region : before.regions.All())
        {
            const auto* next = after.regions.Find(region.id);
            Require(next && EqualRect(&region.bounds, &next->bounds) && region.enabled == next->enabled,
                label + ": hit region moved/changed id=" + std::to_string(region.id));
        }
        size_t changed = 0;
        PixelDiff staticDiff, allDiff;
        std::map<std::string, PixelDiff> categories;
        UINT firstX{}, firstY{};
        for (UINT y = 0; y < before.height; ++y)
        for (UINT x = 0; x < before.width; ++x)
        {
            if (std::memcmp(before.Pixel(x, y), after.Pixel(x, y), 4) == 0) continue;
            ++changed;
            allDiff.Add(before, after, x, y);
            if (Inside((x + 0.5f) / scale, (y + 0.5f) / scale, allowed) ||
                Inside((x + 0.5f) / scale, (y + 0.5f) / scale, secondAllowed)) continue;
            const int previousMax = staticDiff.maxChannelDelta;
            staticDiff.Add(before, after, x, y);
            if (staticDiff.maxChannelDelta > previousMax) { firstX = x; firstY = y; }
            categories[PixelRegion(before, (x + 0.5f) / scale, (y + 0.5f) / scale)].Add(before, after, x, y);
        }
        if (staticDiff.maxChannelDelta > channelTolerance || staticDiff.alpha)
        {
            std::ostringstream error;
            error << label << ": static pixel changed; peak=(" << firstX << ',' << firstY << ") BGRA=";
            for (int channel = 0; channel < 4; ++channel)
                error << int(before.Pixel(firstX, firstY)[channel]) << "->" << int(after.Pixel(firstX, firstY)[channel]) << ' ';
            error << "\nall differences: "; allDiff.Describe(error);
            error << "\nstatic differences: "; staticDiff.Describe(error);
            size_t textPixels{}, iconPixels{};
            for (const auto& [category, diff] : categories)
            {
                if (category.find("text") != std::string::npos) textPixels += diff.count;
                if (category.find("icon") != std::string::npos) iconPixels += diff.count;
                error << '\n' << category << ": ";
                diff.Describe(error);
            }
            if (before.kind == Kind::Weather)
                error << "\nregion-summary: text-diff-pixels=" << textPixels << " icon-diff-pixels=" << iconPixels
                      << " other-diff-pixels=" << staticDiff.count - textPixels - iconPixels;
            Require(false, error.str());
        }
        if (staticDiff.count)
            std::cout << "Atlas raster quantization: " << label << " pixels=" << staticDiff.count
                << " max-channel-delta=" << staticDiff.maxChannelDelta << '\n';
        return changed;
    }

    Snapshot Fixture()
    {
        Snapshot snapshot;
        snapshot.weather.hasData = true;
        snapshot.weather.city = L"示例城市";
        snapshot.weather.temperature = L"23";
        snapshot.weather.weather = L"多云";
        snapshot.weather.conditionKind = L"cloudy";
        snapshot.weather.forecastView = true;
        snapshot.weather.observedAt = L"2026-10-30T12:00:00+08:00";
        WeatherAlert alert;
        alert.typeName = L"大风";
        alert.level = L"黄色";
        alert.title = L"大风黄色预警";
        alert.text = L"气象台发布大风黄色预警：预计今天下午至夜间，本市部分地区将出现阵风七至八级，"
            L"请注意防范高空坠物，妥善安置室外物品，避免在广告牌、临时搭建物及大树附近停留。"
            L"有关部门应当做好防风工作，驾驶人员注意道路交通安全。";
        snapshot.weather.alerts.push_back(alert); // One alert: no clock-dependent carousel changes.
        for (int i = 0; i < 5; ++i)
        {
            WeatherForecastDay day;
            day.min = std::to_wstring(12 + i);
            day.max = std::to_wstring(20 + i);
            day.dayKind = L"cloudy";
            snapshot.weather.forecast.push_back(day);
        }
        snapshot.media.title = L"固定媒体标题";
        snapshot.media.artist = L"示例艺术家";
        snapshot.media.source = L"示例播放器";
        snapshot.media.canPlayPause = snapshot.media.canPrevious = snapshot.media.canNext = snapshot.media.canSeek = true;
        snapshot.media.duration = 240;
        snapshot.media.position = 75;
        snapshot.lyrics.available = true;
        snapshot.lyrics.current = L"固定歌词正文，不随重绘移动";
        snapshot.lyrics.next = L"固定的下一行";
        snapshot.lyrics.currentLineIndex = 0;
        snapshot.lyrics.wordScan = 0.45;
        snapshot.lyrics.fontItalic = true;
        snapshot.lyrics.fontUnderline = true;
        snapshot.lyrics.fontStrikeOut = true;
        AudioEndpoint endpoint;
        endpoint.id = L"fixture-output";
        endpoint.name = L"固定输出设备";
        endpoint.isDefault = true;
        endpoint.volume = 0.55;
        snapshot.audio.outputs.push_back(endpoint);
        endpoint.id = L"fixture-input";
        endpoint.name = L"固定输入设备";
        snapshot.audio.inputs.push_back(endpoint);
        snapshot.traffic = Tests::TrafficCalendar();
        snapshot.traffic.scopeLabel = L"上传 + 下载";
        snapshot.aiUsage.providerId = L"codex";
        snapshot.aiUsage.providerName = L"ChatGPT";
        snapshot.aiUsage.enabledServices[L"openai"] = true;
        snapshot.aiUsage.providers = {{L"codex", L"ChatGPT", L"subscription", L"openai"}};
        snapshot.aiUsage.quotas = {{L"primary", L"5 hours", 10, 300, 1800000000},
            {L"weekly", L"Weekly", 19, 10080, 1800000000}};
        SYSTEMTIME now{}; GetLocalTime(&now);
        const std::chrono::sys_days today = std::chrono::year{now.wYear}/std::chrono::month{now.wMonth}/std::chrono::day{now.wDay};
        for (int i = 0; i < 84; ++i)
        {
            if (i % 7 == 2) continue;
            const std::chrono::year_month_day date{today - std::chrono::days{i}};
            wchar_t key[16]{}; swprintf_s(key, L"%04d-%02u-%02u", int(date.year()), unsigned(date.month()), unsigned(date.day()));
            snapshot.aiUsage.days[key] = i % 3 == 0 ? 0 : 1000;
        }
        const wchar_t* peripheralKinds[] = {L"mouse", L"keyboard", L"earbuds", L"headset", L"gamepad", L"pen", L"unknown"};
        for (int i = 0; i < 7; ++i)
        {
            PeripheralDevice device;
            device.id = L"peripheral-fixture-" + std::to_wstring(i);
            device.name = L"Synthetic " + std::wstring(peripheralKinds[i]);
            device.kind = peripheralKinds[i]; device.state = L"online"; device.connection = L"Bluetooth";
            device.showInCard = device.canRead = true;
            device.batteries.push_back({L"main", i == 0 ? 10 : i == 1 ? 20 : 75, L"", false, false});
            if (i == 2) device.batteries = {{L"left", 0, L"", false, false},
                {L"right", 85, L"", true, true}, {L"case", std::nullopt, L"Low", false, std::nullopt}};
            snapshot.peripheralBattery.devices.push_back(std::move(device));
        }
        snapshot.peripheralBattery.revision = 1;
        snapshot.update.phase = L"ready";
        snapshot.update.currentVersion = L"261028-1417";
        snapshot.update.latestVersion = L"261030-1200";
        snapshot.update.canInstall = true;
        return snapshot;
    }

    std::vector<DWRITE_LINE_METRICS> Lines(Graphics& graphics, const std::wstring& body,
        const std::string& label)
    {
        // Keep the original narrow wrapped-text cache regression alongside the
        // current card's single-line warning pixel comparison.
        const float width = (Layout::CardWidth - 2 * Layout::Padding) * 0.45f - 12.0f;
        const auto format = graphics.TextFormat(L"Microsoft YaHei UI", 10, 400, DWRITE_TEXT_ALIGNMENT_LEADING, true);
        Require(format != nullptr, label + ": wrapped TextFormat unavailable");
        ComPtr<IDWriteTextLayout> layout;
        Check(graphics.DWrite()->CreateTextLayout(body.c_str(), static_cast<UINT32>(body.size()),
            format, width, 100000, layout.GetAddressOf()), "CreateTextLayout", label);
        UINT32 count{};
        const auto result = layout->GetLineMetrics(nullptr, 0, &count);
        Require(result == E_NOT_SUFFICIENT_BUFFER && count > 3, label + ": long warning did not wrap");
        std::vector<DWRITE_LINE_METRICS> lines(count);
        Check(layout->GetLineMetrics(lines.data(), count, &count), "GetLineMetrics", label);
        UINT32 length{};
        for (const auto& line : lines) length += line.length;
        Require(length == body.size(), label + ": line lengths lost warning characters");
        return lines;
    }

    void EvictFormats(Graphics& graphics, const std::string& label)
    {
        for (int i = 0; i < 80; ++i)
            Require(graphics.TextFormat(L"Microsoft YaHei UI", 7.125f + i * 0.125f, 400,
                DWRITE_TEXT_ALIGNMENT_CENTER, i % 2 == 0) != nullptr, label + ": cache churn format creation");
    }

    void CompareLines(const std::vector<DWRITE_LINE_METRICS>& before,
        const std::vector<DWRITE_LINE_METRICS>& after, const std::string& label)
    {
        Require(before.size() == after.size(), label + ": wrapped line count changed");
        for (size_t i = 0; i < before.size(); ++i)
            Require(before[i].length == after[i].length && before[i].newlineLength == after[i].newlineLength &&
                before[i].trailingWhitespaceLength == after[i].trailingWhitespaceLength &&
                std::abs(before[i].baseline - after[i].baseline) < 0.0001f &&
                std::abs(before[i].height - after[i].height) < 0.0001f,
                label + ": wrapped length/baseline changed at line=" + std::to_string(i));
    }

    void CheckCircleAndGlyph(const Frame& before, const Frame& after, const Layout::Region& region,
        float scale, bool dark, const std::string& label)
    {
        const auto rect = Bounds(region);
        const float centerY = (rect.top + rect.bottom) / 2;
        // The circular transport/mute background is flat here, outside the glyph.
        const UINT sampleX = static_cast<UINT>((rect.left + 4) * scale);
        const UINT sampleY = static_cast<UINT>(centerY * scale);
        const float oldBackground = before.Pixel(sampleX, sampleY)[0];
        const float newBackground = after.Pixel(sampleX, sampleY)[0];
        const float foreground = dark ? 255.0f : 20.0f;
        size_t ink = 0, corners = 0;
        for (UINT y = 0; y < before.height; ++y)
        for (UINT x = 0; x < before.width; ++x)
        {
            const float dipX = (x + 0.5f) / scale, dipY = (y + 0.5f) / scale;
            if (Inside(dipX, dipY, D2D1::RectF(rect.left + 0.5f, rect.top + 0.5f, rect.left + 3, rect.top + 3)))
            {
                ++corners;
                Require(std::memcmp(before.Pixel(x, y), after.Pixel(x, y), 4) == 0,
                    label + ": circular corner received rectangular hover feedback");
            }
            if (!Inside(dipX, dipY, D2D1::RectF(rect.left + 8, rect.top + 8, rect.right - 8, rect.bottom - 8))) continue;
            // Compare recovered glyph coverage, not blended edge colours: changing
            // a background legitimately changes antialiased glyph pixel colours.
            const float oldCoverage = (before.Pixel(x, y)[0] - oldBackground) / (foreground - oldBackground);
            const float newCoverage = (after.Pixel(x, y)[0] - newBackground) / (foreground - newBackground);
            if (oldCoverage > 0.7f) ++ink;
            Require(std::abs(oldCoverage - newCoverage) <= 0.03f,
                label + ": glyph coverage moved or feedback painted above glyph at pixel=" +
                std::to_string(x) + "," + std::to_string(y));
        }
        Require(corners > 0 && ink > 4, label + ": circle/glyph check sampled no useful pixels");
    }

    // Opaque BGR pixels encoded as an in-memory BMP exercise the product decoder without files.
    std::wstring SolidCover(BYTE red, BYTE green, BYTE blue, LONG width = 1, LONG height = 1)
    {
        const DWORD stride = (width * 3 + 3) & ~3u;
        const BITMAPFILEHEADER header{0x4d42, 54 + stride * height, 0, 0, 54};
        const BITMAPINFOHEADER info{sizeof(BITMAPINFOHEADER), width, height, 1, 24, BI_RGB, stride * height, 0, 0, 0, 0};
        std::vector<BYTE> bytes(header.bfSize);
        std::memcpy(bytes.data(), &header, sizeof(header));
        std::memcpy(bytes.data() + sizeof(header), &info, sizeof(info));
        for (LONG y = 0; y < height; ++y)
        for (LONG x = 0; x < width; ++x)
        {
            auto* pixel = bytes.data() + 54 + y * stride + x * 3;
            pixel[0] = blue; pixel[1] = green; pixel[2] = red;
        }
        constexpr wchar_t alphabet[] = L"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        std::wstring uri = L"data:image/bmp;base64,";
        for (size_t i = 0; i < bytes.size(); i += 3)
        {
            const unsigned value = (unsigned(bytes[i]) << 16) |
                (i + 1 < bytes.size() ? unsigned(bytes[i + 1]) << 8 : 0) |
                (i + 2 < bytes.size() ? bytes[i + 2] : 0);
            uri += alphabet[(value >> 18) & 63]; uri += alphabet[(value >> 12) & 63];
            uri += i + 1 < bytes.size() ? alphabet[(value >> 6) & 63] : L'=';
            uri += i + 2 < bytes.size() ? alphabet[value & 63] : L'=';
        }
        return uri;
    }

    Snapshot GalleryFixture()
    {
        auto snapshot = Fixture();
        auto& weather = snapshot.weather;
        weather.observedAt = L"2026-10-20T12:00:00+08:00";
        weather.feelsLike = L"24";
        weather.humidity = L"62";
        weather.wind = L"东南风";
        weather.windSpeed = L"11";
        weather.airQuality = L"38";
        weather.airCategory = L"优";
        weather.uvIndex = L"4";
        weather.precipProbability = L"30";
        weather.sunrise = L"06:12";
        weather.sunset = L"17:36";
        constexpr const wchar_t* symbols[] = {L"cloudy", L"rain", L"overcast", L"clear", L"cloudy"};
        for (size_t i = 0; i < weather.forecast.size(); ++i)
        {
            weather.forecast[i].date = L"2026-10-" + std::to_wstring(20 + i);
            weather.forecast[i].dayKind = symbols[i % std::size(symbols)];
        }

        auto& traffic = snapshot.traffic;
        traffic.maxWeeksBack = 90;
        traffic.peakKiB = 0;
        for (auto& day : traffic.days)
        {
            day.level = (day.week * 5 + day.weekday * 3 + day.week * day.weekday) % 6;
            if (day.isToday) day.level = 4;
            day.known = day.level != 0;
            day.totalKiB = day.level < 2 ? 0 : (day.level - 1) * 826.0 * 1024;
            if (day.known) day.uploadKiB = std::floor(day.totalKiB * .16);
            traffic.peakKiB = std::max(traffic.peakKiB, day.totalKiB);
        }
        traffic.Select(traffic.days.at(65).date);

        // The product AI calendar anchors its 12 weeks to the local date.
        // Keep its date-dependent pixels in their own PNG for regression diffs.
        auto& usage = snapshot.aiUsage;
        usage.sourceLabel = L"示例订阅";
        usage.status = L"ready";
        usage.updatedAt = weather.observedAt;
        usage.lifetimeTokens = 2840000;
        int index = 0;
        for (auto& entry : usage.days)
        {
            const int level = (++index * 7) % 13;
            entry.second = 100 * level * level;
        }

        snapshot.audio.outputs.front().name = L"桌面扬声器";
        snapshot.audio.inputs.front().name = L"桌面麦克风";
        snapshot.audio.inputs.front().volume = 0.82;
        snapshot.media.title = L"示例音频";
        snapshot.media.coverDataUrl = SolidCover(65, 129, 160);
        snapshot.lyrics.current = L"当前行文字示例";
        snapshot.lyrics.next = L"下一行文字示例";
        snapshot.lyrics.fontItalic = snapshot.lyrics.fontUnderline = snapshot.lyrics.fontStrikeOut = false;

        auto& devices = snapshot.peripheralBattery.devices;
        devices[0].name = L"无线鼠标";
        devices[0].connection = L"usb-2.4g";
        devices[1].name = L"蓝牙键盘";
        devices[1].batteries.front().percentage = 78;
        devices[2].name = L"无线耳机";
        devices[2].batteries = {{L"left", 72, L"", false, false},
            {L"right", 85, L"", false, false}, {L"case", 50, L"", false, true}};
        for (auto& device : devices) device.updatedAt = weather.observedAt;
        auto& monitor = snapshot.display.monitors.emplace_back();
        monitor.id = L"gallery";
        monitor.name = L"桌面显示器";
        monitor.number = 1;
        monitor.communication = L"DDC/CI";
        monitor.showBrightness = monitor.supportsBrightness = monitor.hasBrightness = true;
        monitor.brightness = 65;
        monitor.showContrast = monitor.supportsContrast = monitor.hasContrast = true;
        monitor.contrast = 50;
        monitor.showInputSource = monitor.supportsInputSource = true;
        monitor.inputSources = {{15, L"DisplayPort"}, {17, L"HDMI"}};
        monitor.inputSource = 15;
        monitor.inputSourceLabel = L"DisplayPort";
        monitor.showRefreshRate = monitor.supportsRefreshRate = true;
        monitor.refreshRate = 144;
        monitor.refreshRates = {60, 120, 144};
        snapshot.update.message = L"更新包已通过校验";
        return snapshot;
    }

    void CheckGalleryFrame(const Frame& frame, float scale, const std::string& label)
    {
        const UINT left = static_cast<UINT>((frame.kind == Kind::Media ? Layout::Padding + Layout::MediaCover + 12.f : Layout::Padding) * scale);
        const UINT right = left + static_cast<UINT>(64 * scale);
        const UINT bottom = static_cast<UINT>(42 * scale);
        Require(frame.width >= right && frame.height >= bottom, label + ": card smaller than header");
        const auto background = frame.Pixel(frame.width / 2, 2)[1];
        Require(frame.Pixel(0, 0)[1] != background, label + ": missing rounded fallback background");
        Require(!frame.regions.All().empty(), label + ": painter produced no regions");
        if (frame.kind == Kind::Display)
        {
            for (int id : {800, 802, 803})
            {
                const auto* button = frame.regions.Find(id);
                Require(button != nullptr, label + ": missing display header button");
                const auto& rect = button->bounds;
                const auto shade = frame.Pixel(static_cast<UINT>((rect.left + 3) * scale),
                    static_cast<UINT>((rect.top + rect.bottom) * 0.5f * scale))[1];
                Require(std::abs(shade - background) < 40, label + ": display header fill obscures foreground");
            }
            Require(std::any_of(frame.regions.All().begin(), frame.regions.All().end(), [](const auto& region)
                { return region.enabled && region.action == L"displayMenu:gallery:refreshRate"; }),
                label + ": refresh rate selector unavailable");
        }

        // In gallery mode the area outside the common inset is the flat card fill.
        // Ignore rounded corners and allow one physical pixel for shape antialiasing.
        const auto limit = static_cast<UINT>(std::floor(Layout::Padding * scale)) - 1;
        const auto corner = static_cast<UINT>(std::ceil(Layout::CornerRadius * scale)) + 1;
        const auto* fill = frame.Pixel(frame.width / 2, 2);
        for (UINT y = 0; y < frame.height; ++y)
        for (UINT x = 0; x < frame.width; ++x)
        {
            if (x >= limit && y >= limit && x + limit < frame.width && y + limit < frame.height) continue;
            if ((x < corner || x + corner >= frame.width) && (y < corner || y + corner >= frame.height)) continue;
            const auto* pixel = frame.Pixel(x, y);
            if (std::abs(pixel[0] - fill[0]) > 4 || std::abs(pixel[1] - fill[1]) > 4 || std::abs(pixel[2] - fill[2]) > 4)
                Require(false, label + ": content outside 16-DIP padding at " + std::to_string(x) + "," + std::to_string(y));
        }
        // Sample the leading header text only. Skip the media cover so a decoded
        // bitmap cannot masquerade as a working DirectWrite path.
        size_t ink = 0;
        for (UINT y = static_cast<UINT>(16 * scale); y < bottom; ++y)
        for (UINT x = left; x < right; ++x)
            if (std::abs(frame.Pixel(x, y)[1] - background) > 48) ++ink;
        Require(ink > 10, label + ": header text missing");
    }

    void CheckImageCache(Graphics& graphics)
    {
        auto source = SolidCover(255, 0, 0, 256, 128);
        const auto copy = source;
        ComPtr<ID2D1Bitmap1> large = graphics.DecodeImage(source, 64, 64);
        ComPtr<ID2D1Bitmap1> scaledCover = graphics.DecodeImage(source, 64, 16);
        Require(large && scaledCover && large->GetPixelSize().width == 64 && large->GetPixelSize().height == 32 &&
            scaledCover->GetPixelSize().width == 32 && scaledCover->GetPixelSize().height == 16, "cover scale bounds");
        source = SolidCover(0, 255, 0, 256, 128);
        ComPtr<ID2D1Bitmap1> other = graphics.DecodeImage(source, 64, 64);
        Require(other && other.Get() != large.Get() && graphics.DecodeImage(copy, 64, 64) == large.Get(),
            "cache keys must own and compare cover content");
        graphics.ForgetImage(copy);
        ComPtr<ID2D1Bitmap1> fresh = graphics.DecodeImage(copy, 64, 64);
        ComPtr<ID2D1Bitmap1> freshSmall = graphics.DecodeImage(copy, 64, 16);
        Require(fresh && fresh != large && freshSmall && freshSmall != scaledCover &&
            large->GetPixelSize().width == 64 && graphics.DecodeImage(source, 64, 64) == other.Get(),
            "forget all sizes while preserving retained and unrelated covers");
        graphics.ForgetImage(source);
        graphics.ForgetImage(copy);

        // Each UTF-16 key alone exceeds 256 KiB. The 32nd entry must evict the first by byte budget.
        ComPtr<ID2D1Bitmap1> first = graphics.DecodeImage(copy, 10, 64);
        for (int width = 11; width <= 41; ++width)
            Require(graphics.DecodeImage(copy, width, 64) != nullptr, "decode under cache pressure");
        auto* replacement = graphics.DecodeImage(copy, 10, 64);
        Require(first && replacement && replacement != first.Get() && first->GetPixelSize().width == 10,
            "byte eviction must leave the retained cover alive");
        graphics.ForgetImage(copy);
    }

    void CheckCoverCrossfade(Graphics& graphics)
    {
        const std::wstring covers[] = {SolidCover(255, 0, 0), SolidCover(0, 255, 0), SolidCover(0, 0, 255)};
        ComPtr<ID2D1Bitmap1> bitmaps[3];
        for (int i = 0; i < 3; ++i)
        {
            bitmaps[i] = graphics.DecodeImage(covers[i], 128, 128);
            Require(bitmaps[i] != nullptr, "solid cover fixture must decode");
        }
        for (bool dark : {false, true})
        for (float scale : {1.0f, 1.5f})
        {
            const auto check = [&](const Frame& frame, int red, int green, int blue, const std::string& label) {
                // Sample an interior patch, away from the clip and any placeholder glyph edges.
                for (int y = 24; y < 40; ++y)
                for (int x = 24; x < 40; ++x)
                {
                    const auto pixel = frame.Pixel(static_cast<UINT>((Layout::Padding + x) * scale),
                        static_cast<UINT>((Layout::Padding + y) * scale));
                    Require(std::abs(int(pixel[0]) - blue) <= 1 && std::abs(int(pixel[1]) - green) <= 1 &&
                        std::abs(int(pixel[2]) - red) <= 1 && pixel[3] == 255, label + ": unexpected BGRA cover pixel");
                }
            };
            for (int current : {1, 2})
            {
                Snapshot snapshot;
                snapshot.media.coverDataUrl = covers[current];
                const auto render = [&](const Paint::CoverTransition& transition) {
                    return Render(graphics, Kind::Media, snapshot, dark, scale, D2D1::Point2F(17, 29),
                        {}, transition, FrameBackground::Transparent); // Transparent clear exposes accidental alpha holes.
                };
                const auto label = std::string(current == 1 ? "cover A->B" : "cover B->C (no stale A)") +
                    " scale=" + std::to_string(scale) + (dark ? " dark" : " light");
                for (float opacity : {1.0f, 0.5f, 0.0f})
                {
                    const int old = static_cast<int>(std::lround(255 * opacity));
                    const int incoming = static_cast<int>(std::lround(255 * (1 - opacity)));
                    check(render({bitmaps[current - 1].Get(), opacity}), current == 1 ? old : 0,
                        current == 1 ? incoming : old, current == 2 ? incoming : 0,
                        label + " outgoing=" + std::to_string(opacity));
                }
                check(render({}), 0, current == 1 ? 255 : 0, current == 2 ? 255 : 0,
                    label + " no transition");
                snapshot.media.coverDataUrl.clear();
                check(render({bitmaps[current - 1].Get(), 1.0f}), current == 1 ? 255 : 0,
                    current == 2 ? 255 : 0, 0, label + " outgoing covers placeholder");
            }
        }
        for (const auto& cover : covers) graphics.ForgetImage(cover);
    }

    void CheckPeripheralValueWidth(Graphics& graphics, float width)
    {
        for (const auto* family : {L"Microsoft YaHei UI", L"Segoe UI"})
        for (const auto* value : {L"右 ≈85%", L"右 ≈100%", L"左 100%", L"盒 100%", L"右 0%", L"#1 100%", L"#2 ≈85%"})
        {
            // The renderer reserves ten DIP for the eight-DIP charging vector and
            // its gap. Measure the remaining real two-column tile width in DWrite.
            const auto layout = Draw::FittedValueLayout(graphics, value, family, 9, 400,
                width, Layout::PeripheralCompactDetailHeight, DWRITE_TEXT_ALIGNMENT_CENTER);
            Require(bool(layout), "battery component text layout");
            DWRITE_TEXT_METRICS metrics{};
            Check(layout->GetMetrics(&metrics), "GetMetrics", "complete component value");
            Require(metrics.lineCount == 1 && metrics.widthIncludingTrailingWhitespace <= width &&
                metrics.height <= Layout::PeripheralCompactDetailHeight,
                "component value including percent must fit both dimensions");
            DWRITE_TRIMMING trimming{};
            ComPtr<IDWriteInlineObject> sign;
            layout->GetTrimming(&trimming, sign.GetAddressOf());
            DWRITE_LINE_METRICS line{};
            UINT32 lines{};
            Check(layout->GetLineMetrics(&line, 1, &lines), "GetLineMetrics", "complete component value");
            Require(trimming.granularity == DWRITE_TRIMMING_GRANULARITY_NONE && !sign && lines == 1 && !line.isTrimmed &&
                line.length == wcslen(value), "component value must never replace digits or percent with ellipsis");
        }
    }

    void CheckPeripheralAppearance(Graphics& graphics)
    {
        auto snapshot = Fixture();
        for (const auto& mode : {L"compact", L"detailed"})
        for (bool dark : {false, true})
        for (bool contrast : {false, true})
        for (float scale : {1.f, 1.25f, 1.5f, 1.75f, 2.f})
        {
            snapshot.peripheralBattery.mode = mode;
            const auto render = [&](const Snapshot& value, int page = 0, D2D1_POINT_2F offset = {})
            {
                return Render(graphics, Kind::PeripheralBattery, value, dark, scale, offset, {}, {},
                    FrameBackground::Theme, page, contrast);
            };
            const auto label = std::string("peripheral ") + WideToUtf8(mode) + (contrast ? " high contrast" : " normal") +
                (dark ? " dark " : " light ") + std::to_string(scale);
            const auto baseline = render(snapshot);
            if (snapshot.peripheralBattery.mode == L"compact")
            {
                const auto& tile = baseline.regions.Find(612)->bounds;
                CheckPeripheralValueWidth(graphics, (tile.right - tile.left) / 2.f - 3 - 10);
                Require(Layout::PeripheralCompactNameTop + Layout::PeripheralCompactNameHeight <= Layout::PeripheralCompactDetailsTop &&
                    Layout::PeripheralCompactDetailsTop + 2 * Layout::PeripheralCompactDetailHeight <= Layout::PeripheralCompactStatusTop &&
                    Layout::PeripheralCompactStatusTop + Layout::PeripheralCompactStatusHeight < baseline.regions.Find(602)->bounds.top &&
                    baseline.regions.Find(602)->bounds.bottom == Layout::HeightPeripheralCompact - Layout::Padding && !baseline.regions.Find(604),
                    "compact content and paging preserve the common inset without overlap");
                for (const auto& sample : {std::pair{L"超长名称的真无线耳机", 12.f}, std::pair{L"连接方式未知", 9.f}})
                {
                    const float available = sample.second == 12 ? Layout::PeripheralCompactNameHeight : Layout::PeripheralCompactStatusHeight;
                    const auto line = graphics.TextLayout(sample.first, L"Microsoft YaHei UI", sample.second,
                        sample.second == 12 ? 600 : 400, 1000, 1000, false, false, false, false, 1);
                    DWRITE_TEXT_METRICS metrics{};
                    Require(bool(line), "compact name/status metrics");
                    Check(line->GetMetrics(&metrics), "GetMetrics", "compact name/status");
                    Require(metrics.height <= available, "compact title/status line height fits its separate text rectangle");
                }
            }
            if (contrast)
                Compare(baseline, Render(graphics, Kind::PeripheralBattery, snapshot, !dark, scale, {}, {}, {},
                    FrameBackground::Theme, 0, true), scale, label + " current Windows high-contrast palette overrides app dark flag");
            Require(baseline.width == UINT(std::ceil(384 * scale)) &&
                baseline.height == UINT(std::ceil((snapshot.peripheralBattery.mode == L"detailed" ? 300 : 200) * scale)),
                label + ": fixed mode dimensions");
            Compare(baseline, render(snapshot), scale, label + " stable");
            Compare(baseline, render(snapshot, 0, {17, 29}), scale, label + " atlas", {}, 1);
            if (scale == 1.f && !dark)
            {
                auto offline = snapshot;
                auto& devices = offline.peripheralBattery.devices;
                devices[0].state = L"disconnected";
                devices[1].state = L"sleeping";
                devices[2].state = L"unavailable";
                devices[3].stale = true;
                for (auto& device : devices)
                    for (auto& part : device.batteries) part.charging = true;
                const auto cached = render(offline);
                for (int i = 0; i < offline.peripheralBattery.PageSize(); ++i)
                {
                    const auto& name = cached.regions.Find(610 + i)->name;
                    Require(name.find(L"保留上次读数") != std::wstring::npos && name.find(L"充电") == std::wstring::npos,
                        label + ": cached readings must not announce charging");
                }
                for (auto& device : devices)
                    for (auto& part : device.batteries) part.charging.reset();
                Compare(cached, render(offline), scale, label + " cached values never draw lightning");
            }
            for (int page = 0; page < snapshot.peripheralBattery.PageCount(); ++page)
            {
                const auto frame = render(snapshot, page);
                const int count = std::min(snapshot.peripheralBattery.PageSize(), 7 - page * snapshot.peripheralBattery.PageSize());
                Require(frame.regions.All().size() == size_t(4 + count), label + ": page readings and control count");
                const float pageHeight = snapshot.peripheralBattery.mode == L"detailed" ? 100.f + count * 50 : 200.f;
                Require(frame.height == UINT(std::ceil(pageHeight * scale)), label + ": tail page shrinks to actual rows");
                for (const auto& region : frame.regions.All())
                    Require(region.bounds.left >= 0 && region.bounds.top >= 0 &&
                        region.bounds.right <= 384 && region.bounds.bottom <= pageHeight,
                        label + ": fixed page geometry");
            }
            auto zero = snapshot; zero.peripheralBattery.devices[0].batteries[0].percentage = 0;
            auto missing = zero; missing.peripheralBattery.devices[0].batteries[0].percentage.reset();
            const auto region = Bounds(*baseline.regions.Find(610), 2);
            Require(Compare(baseline, render(zero), scale, label + " low/zero", region) > 4 &&
                Compare(render(zero), render(missing), scale, label + " zero/unknown", region) > 4,
                label + ": zero, missing and low readings must draw distinct pixels");
            auto independent = snapshot;
            independent.peripheralBattery.devices[2].batteries[0].percentage = 50;
            independent.peripheralBattery.devices[2].batteries[0].charging = true;
            const auto details = snapshot.peripheralBattery.mode == L"detailed" ?
                D2D1::RectF(262, 146, 370, 197) : D2D1::RectF(254, 116, 370, 143);
            const auto updated = render(independent);
            const bool compact = snapshot.peripheralBattery.mode == L"compact";
            // Only the left ear changed. Protect the right, case, icon and label
            // pixels separately, even when the status text and left arc update together.
            const auto leftArc = compact ? D2D1::RectF(287, 51, 312.5f, 90) : D2D1_RECT_F{};
            Require(Compare(baseline, updated, scale, label + " left ear", details, 0, leftArc) > 4,
                label + ": independent role change missing");
            if (compact && !contrast)
            {
                const auto changedIn = [&](const Frame& oldFrame, const Frame& newFrame, D2D1_RECT_F area)
                {
                    size_t count = 0;
                    for (UINT y = 0; y < oldFrame.height; ++y)
                        for (UINT x = 0; x < oldFrame.width; ++x)
                            if (Inside((x + 0.5f) / scale, (y + 0.5f) / scale, area) &&
                                std::memcmp(oldFrame.Pixel(x, y), newFrame.Pixel(x, y), 4)) ++count;
                    return count;
                };
                Require(changedIn(baseline, updated, leftArc) > 4, label + ": missing left ear progress");
                auto withCase = independent;
                auto& battery = withCase.peripheralBattery.devices[2].batteries[2];
                battery = {L"case", 100, L"", false, true};
                const auto charged = render(withCase);
                const auto caseArc = D2D1::RectF(290, 85, 334, 101);
                Compare(updated, charged, scale, label + " case only", details, 0, caseArc);
                Require(changedIn(updated, charged, caseArc) > 4, label + ": missing charging case progress");
                Compare(charged, render(withCase, 0, {111, 7}), scale, label + " three segments, atlas", {}, 1);

                auto numbered = snapshot;
                auto& cells = numbered.peripheralBattery.devices[2].batteries;
                cells = {{L"battery1", 100}, {L"battery 2", 30}};
                const auto both = render(numbered);
                cells[0].percentage.reset();
                const auto silent = render(numbered);
                const auto firstArc = D2D1::RectF(287, 51, 312.5f, 99);
                const auto secondArc = D2D1::RectF(314, 51, 338, 99);
                Require(changedIn(both, silent, firstArc) > 4 && !changedIn(both, silent, secondArc),
                    label + ": only the first numbered battery arc should change");
                Require(both.regions.Find(612)->name.find(L"电池 1 100%") != std::wstring::npos &&
                    both.regions.Find(612)->name.find(L"电池 2 30%") != std::wstring::npos,
                    label + ": numbered battery accessibility labels");
                Compare(silent, render(numbered, 0, {111, 7}), scale, label + " numbered segments, atlas", {}, 1);
                cells.push_back({L"battery3", 0});
                cells.push_back({L"battery4", 75});
                const auto emptyThird = render(numbered);
                cells[2].percentage = 100;
                const auto fullThird = render(numbered);
                Require(changedIn(emptyThird, fullThird, D2D1::RectF(287, 76, 312, 99)) > 4 &&
                    !changedIn(emptyThird, fullThird, D2D1::RectF(314, 76, 338, 99)),
                    label + ": numbered sectors must match their label columns");
            }
            auto refreshing = snapshot; refreshing.peripheralBattery.refreshing = true;
            const auto busy = render(refreshing);
            Require(!busy.regions.Find(601)->enabled, label + ": refresh busy feedback");
        }
    }

    // Product D2D painters only. These images do not contain the Composition
    // desktop backdrop/lens graph and cannot establish its visual correctness.
    void CheckGlassControls(Graphics& graphics, const std::filesystem::path& folder = {})
    {
        auto snapshot = Fixture();
        snapshot.media.sources.push_back({ L"glass-fixture", L"Synthetic source", L"" });
        snapshot.media.selectedSourceId = L"glass-fixture";
        for (bool dark : {false, true})
        for (float scale : {1.0f, 1.5f})
        for (Kind kind : {Kind::Device, Kind::Media})
        {
            Paint::Interaction idle;
            idle.glass = true;
            idle.dark = dark;
            const auto render = [&](const Snapshot& data, const Paint::Interaction& state)
            { return Render(graphics, kind, data, dark, scale, {}, state); };
            const auto baseline = render(snapshot, idle);
            const auto label = Label(kind, scale, dark, {}) + " glass-controls";
            const auto exportFrame = [&](const Frame& frame, const std::wstring& state)
            {
                if (folder.empty()) return;
                const auto name = std::wstring(L"glass-controls-") + IdOf(kind) + (dark ? L"-dark-" : L"-light-") +
                    std::to_wstring(static_cast<int>(scale * 100)) + L"-" + state + L".png";
                WritePng(graphics, frame, folder / name, scale);
            };
            exportFrame(baseline, L"idle");
            if (kind == Kind::Media)
            {
                const auto middle = [&](int id) {
                    const auto* button = baseline.regions.Find(id);
                    Require(button != nullptr, label + " transport button");
                    return button->bounds.top + button->bounds.bottom;
                };
                Require(middle(38) == middle(100) && middle(162) == middle(100),
                    label + " transport controls share one centerline");
            }
            else
            {
                auto full = snapshot;
                full.audio.outputs.front().volume = 1;
                const auto frame = render(full, idle);
                exportFrame(frame, L"full-volume");
                const auto* rail = frame.regions.Find(202);
                Require(rail && rail->bounds.right <= 384 - Layout::Padding - 40, label + " full-volume thumb clearance");
                const auto value = Draw::FittedValueLayout(graphics, L"100", L"Microsoft YaHei UI", 12, 600,
                    384 - Layout::Padding - rail->bounds.right - 13, 32, DWRITE_TEXT_ALIGNMENT_TRAILING);
                FLOAT size{};
                Require(value && SUCCEEDED(value->GetFontSize(0, &size)) && size >= 11.f,
                    label + " readable full-volume label");
            }
            Compare(baseline, render(snapshot, idle), scale, label + " idle-repeat");
            const std::vector<int> ids = kind == Kind::Device ? std::vector<int>{200, 201, 202}
                : std::vector<int>{2, 100, 4};
            for (int id : ids)
            {
                const auto* region = baseline.regions.Find(id);
                const auto control = label + " id=" + std::to_string(id);
                Require(region && region->enabled, control + ": enabled fixture missing");
                // Slider paint may extend beyond rail endpoints, as before; its
                // actual hit rectangle and action must remain exactly unchanged.
                const auto allowed = Bounds(*region, region->type == Layout::RegionType::Slider ? 10.0f : 2.0f);
                auto hover = idle; hover.hover[id] = 1.0f;
                auto press = hover; press.pressed = id;
                auto focus = idle; focus.focused = id;
                const auto hovered = render(snapshot, hover);
                const auto pressed = render(snapshot, press);
                const auto focused = render(snapshot, focus);
                exportFrame(hovered, std::to_wstring(id) + L"-hover");
                exportFrame(pressed, std::to_wstring(id) + L"-pressed");
                exportFrame(focused, std::to_wstring(id) + L"-focus");
                Require(Compare(baseline, hovered, scale, control + " hover", allowed) > 8,
                    control + ": glass hover produced no measurable control feedback");
                Require(Compare(hovered, pressed, scale, control + " press", allowed) > 8,
                    control + ": press is indistinguishable from hover");
                Require(Compare(baseline, focused, scale, control + " focus", allowed) > 8,
                    control + ": keyboard focus is not visible");
                Compare(baseline, render(snapshot, idle), scale, control + " leave clears feedback");
                for (const auto& actual : pressed.regions.All())
                {
                    const auto* original = baseline.regions.Find(actual.id);
                    Require(original && original->action == actual.action && original->type == actual.type,
                        control + ": interaction changed hit action/type");
                }
                if (region->type == Layout::RegionType::Slider)
                {
                    const float ratio = kind == Kind::Device ? 0.55f : 75.0f / 240.0f;
                    const float cx = region->bounds.left + (region->bounds.right - region->bounds.left) * ratio;
                    const float cy = (region->bounds.top + region->bounds.bottom) / 2.0f;
                    size_t outerThumbPixels = 0;
                    for (UINT y = 0; y < baseline.height; ++y)
                    for (UINT x = 0; x < baseline.width; ++x)
                    {
                        const float dx = (x + .5f) / scale - cx, dy = (y + .5f) / scale - cy;
                        if (std::abs(dx) < 9.5f && std::abs(dy) > 6.0f && std::abs(dy) < 9.5f &&
                            std::memcmp(baseline.Pixel(x, y), pressed.Pixel(x, y), 4) != 0) ++outerThumbPixels;
                    }
                    Require(outerThumbPixels > 4, control + ": drag did not expand/highlight the thumb beyond its idle radius");
                }
                auto reduced = hover; reduced.reducedMotion = true;
                const auto reducedHover = render(snapshot, reduced);
                exportFrame(reducedHover, std::to_wstring(id) + L"-reduced-hover");
                Compare(reducedHover, render(snapshot, reduced), scale, control + " reduced repeat");
                Require(Compare(baseline, reducedHover, scale, control + " reduced hover", allowed) > 8,
                    control + ": reduced motion removed interaction feedback");
                if (region->type == Layout::RegionType::Button)
                {
                    reduced.hover[id] = .25f;
                    Compare(reducedHover, render(snapshot, reduced), scale, control + " reduced hover snaps without lift");
                }
                auto disabled = snapshot;
                if (kind == Kind::Device)
                {
                    if (id == 200) disabled.audio.outputs.clear();
                    else disabled.audio.outputs.front().canControl = false;
                }
                else if (id == 2) disabled.media.sources.clear();
                else if (id == 100) disabled.media.canPlayPause = false;
                else disabled.media.canSeek = false;
                const auto disabledIdle = render(disabled, idle);
                const auto disabledPress = render(disabled, press);
                exportFrame(disabledPress, std::to_wstring(id) + L"-disabled");
                Require(disabledIdle.regions.Find(id) && !disabledIdle.regions.Find(id)->enabled,
                    control + ": disabled fixture is still interactive");
                Compare(disabledIdle, disabledPress, scale, control + " disabled ignores hover/press");
            }
            // Theme/reduced-motion metadata must not select glass when glass=false.
            auto legacy = idle; legacy.glass = false;
            const auto legacyIdle = render(snapshot, legacy);
            legacy.dark = !dark; legacy.reducedMotion = true;
            Compare(legacyIdle, render(snapshot, legacy), scale, label + " legacy flags preserve old output");
        }
        std::cout << "Glass control D2D comparisons passed: light/dark, 100/150% DPI, selector/button/slider, "
            "hover/press/focus/disabled, stable hit geometry and reduced motion. Not Composition backdrop acceptance.\n";
    }

    void CheckTrafficGlassSelection(Graphics& graphics)
    {
        using Paint::TrafficLayer;
        Snapshot snapshot;
        auto& traffic = snapshot.traffic;
        traffic = Tests::TrafficCalendar();
        std::vector<GlassControl> controls;
        Paint::Interaction glass;
        glass.glass = glass.compositedGlass = true;
        glass.glassControls = &controls;
        const auto render = [&](TrafficLayer layer, const TrafficSelectionFrame* frame = nullptr, bool reduced = false) {
            controls.clear();
            return Render(graphics, Kind::Traffic, snapshot, false, 1, {}, glass, {}, FrameBackground::Transparent,
                0, false, reduced, layer, frame);
        };

        const auto& from = traffic.days.at(0);
        const auto to = traffic.days.at(8 * 7);
        traffic.Select(from.date);
        const auto original = render(TrafficLayer::Calendar);
        TrafficSelectionMotion motion;
        motion.Start(from, to, 1000);
        traffic.Select(to.date);
        const auto middle = motion.Sample(to, 1080);
        const auto end = motion.Sample(to, 1160);
        const auto grid = render(TrafficLayer::Calendar, &middle);
        const auto* target = grid.regions.Find(traffic.CellId(to));
        Require(target && target->selected && controls.size() == traffic.days.size() &&
            std::none_of(controls.begin(), controls.end(), [](const auto& cell) { return cell.focused; }),
            "glass selection updates UIA without a destination lens rim");
        Compare(original, grid, 1, "glass calendar has no selection ring or moving halo");
        Compare(grid, render(TrafficLayer::Calendar), 1, "settling selection leaves glass grid pixels intact");

        // The summary is transparent over the entire grid except for one ring.
        const auto checkRing = [](const Frame& frame, const Layout::Region* cell) {
            size_t ink = 0;
            for (UINT y = static_cast<UINT>(Layout::TrafficGridTop); y < Layout::TrafficCalendarBottom; ++y)
            for (UINT x = 40; x < frame.width; ++x)
            {
                if (!frame.Pixel(x, y)[3]) continue;
                Require(cell && Inside(x + .5f, y + .5f, Bounds(*cell, 2)) &&
                    !Inside(x + .5f, y + .5f, Bounds(*cell, -4)), "unexpected glass summary ink in calendar");
                ++ink;
            }
            Require(cell ? ink > 40 : ink == 0, "missing or duplicate glass selection ring");
        };
        // At half time cubic easing has covered seven of the eight weeks.
        const auto* intermediate = grid.regions.Find(traffic.CellId(traffic.days.at(7 * 7)));
        Require(intermediate && !intermediate->selected, "moving ring does not move the hit target");
        checkRing(render(TrafficLayer::Summary, &middle), intermediate);
        Require(std::none_of(controls.begin(), controls.end(), [](const auto& c) {
            return c.kind == GlassControl::Kind::Cell;
        }), "summary motion does not collect lenses");
        const auto settled = render(TrafficLayer::Summary);
        checkRing(settled, target);
        Compare(settled, render(TrafficLayer::Summary, &end), 1, "glass final frame matches rest");
        Compare(settled, render(TrafficLayer::Summary, &middle, true), 1, "reduced motion skips glass selection");
        glass.focused = traffic.CellId(to);
        checkRing(render(TrafficLayer::Summary), nullptr);
        const auto focused = render(TrafficLayer::Calendar);
        Require(focused.pixels != grid.pixels, "keyboard focus stays on the glass calendar");
        glass.focused = 0;
        glass.compositedGlass = false;
        checkRing(render(TrafficLayer::Summary, &middle), nullptr);
        Require(render(TrafficLayer::Calendar, &middle).pixels != render(TrafficLayer::Calendar).pixels,
            "fallback keeps selection motion on the ordinary grid");
        glass.compositedGlass = true;
        traffic.days.erase(traffic.days.begin() + 8 * 7);
        Require(traffic.Selected() && traffic.Selected()->date == to.date, "offscreen reading remains selected");
        checkRing(render(TrafficLayer::Summary), nullptr);
    }

    void CheckAiUsageGlassCollection(Graphics& graphics)
    {
        auto snapshot = Fixture();
        SYSTEMTIME calendar{}; GetLocalTime(&calendar);
        using namespace std::chrono;
        const sys_days today = year{calendar.wYear}/month{calendar.wMonth}/day{calendar.wDay};
        const auto dateKey = [](sys_days day)
        {
            const year_month_day date{day};
            wchar_t text[16]{};
            swprintf_s(text, L"%04d-%02u-%02u", int(date.year()), unsigned(date.month()), unsigned(date.day()));
            return std::wstring(text);
        };
        snapshot.aiUsage.activityUtc = false;
        snapshot.aiUsage.activityUnit = L"tokens";
        snapshot.aiUsage.days = {{dateKey(today), 0}, {dateKey(today - days{1}), 1000},
            {dateKey(today - days{2}), 0}, {dateKey(today + days{1}), 1000000}};
        const auto first = today - days{weekday{today}.iso_encoding() - 1} - weeks{11};
        const auto sameRegions = [](const Frame& before, const Frame& after, const std::string& label)
        {
            Require(before.regions.All().size() == after.regions.All().size(), label + ": region count changed");
            for (const auto& region : before.regions.All())
            {
                const auto* next = after.regions.Find(region.id);
                Require(next && EqualRect(&region.bounds, &next->bounds) && region.type == next->type &&
                    region.enabled == next->enabled && region.focusable == next->focusable &&
                    region.selected == next->selected && region.action == next->action && region.name == next->name,
                    label + ": input/accessibility changed id=" + std::to_string(region.id));
            }
        };
        const auto closeValue = [](float a, float b) { return std::abs(a - b) < .0001f; };
        for (bool dark : {false, true})
        for (bool reduced : {false, true})
        for (float scale : {1.f, 1.5f})
        {
            const auto label = Label(Kind::AiUsage, scale, dark, {}) + (reduced ? " reduced" : " motion");
            std::vector<GlassControl> controls;
            Paint::Interaction glass;
            glass.glass = true; glass.compositedGlass = true; glass.dark = dark;
            glass.reducedMotion = reduced; glass.glassControls = &controls;
            const auto render = [&](const Paint::Interaction& interaction, bool contrast = false)
            {
                return Render(graphics, Kind::AiUsage, snapshot, dark, scale, {}, interaction, {},
                    FrameBackground::Transparent, 0, contrast, reduced);
            };
            auto unavailable = glass; unavailable.compositedGlass = false;
            const auto fallback = render(unavailable);
            Require(controls.empty(), label + ": unavailable composition collected controls");
            const auto collected = render(glass);
            sameRegions(fallback, collected, label);
            size_t expectedCells = 0, unknownCells = 0, zeroCells = 0, busyCells = 0;
            for (int index = 0; index < 84; ++index)
            {
                const int id = 800 + index;
                const auto* region = collected.regions.Find(id);
                Require(region && region->type == Layout::RegionType::Text && !region->focusable &&
                    region->action.empty(), label + ": day must remain read-only text");
                const auto day = first + days{index};
                const auto count = std::count_if(controls.begin(), controls.end(),
                    [&](const auto& control) { return control.id == id; });
                if (day > today)
                {
                    Require(count == 0 && region->name.find(L"未来") != std::wstring::npos,
                        label + ": future day acquired a lens or lost its accessible label");
                    continue;
                }
                ++expectedCells;
                Require(count == 1, label + ": missing/duplicate day lens");
                const auto& control = *std::find_if(controls.begin(), controls.end(),
                    [&](const auto& item) { return item.id == id; });
                const float x = 54.f + (index / 7) * 25.f, y = 159.f + (index % 7) * 25.f;
                Require(control.kind == GlassControl::Kind::Cell && control.bounds.left == x &&
                    control.bounds.top == y && control.bounds.right == x + 21 && control.bounds.bottom == y + 21 &&
                    control.radius == 4 && control.bounds.left == region->bounds.left &&
                    control.bounds.top == region->bounds.top && control.bounds.right == region->bounds.right &&
                    control.bounds.bottom == region->bounds.bottom && !control.pressed && control.hover == 0,
                    label + ": lens geometry/state differs from the 21-DIP calendar tile");
                const auto value = snapshot.aiUsage.days.find(dateKey(day));
                CardEnvironment environment; environment.dark = dark;
                environment.material.kind = MaterialKind::LiquidGlass;
                const auto palette = Draw::Colors(environment);
                Color expected{0, 0, 0, 0}, ink = palette.border;
                bool emphasized = day == today;
                if (value == snapshot.aiUsage.days.end())
                {
                    ++unknownCells; expected = WithAlpha(palette.secondary, .08f);
                    Require(region->name.find(L"无记录") != std::wstring::npos, label + ": unknown became zero");
                }
                else if (value->second == 0)
                {
                    ++zeroCells; emphasized = true;
                    Require(region->name.find(L"，0 tokens") != std::wstring::npos, label + ": zero became unknown");
                }
                else
                {
                    ++busyCells;
                    expected = WithAlpha(ParseColor(dark ? L"#B4E6FF" : L"#2365AA", Color{}), dark ? .45f : .55f);
                    const auto px = static_cast<UINT>((x + 10) * scale), py = static_cast<UINT>((y + 10) * scale);
                    Require(collected.Pixel(px, py)[3] < 255 && fallback.Pixel(px, py)[3] == 255,
                        label + ": opaque painter fill hides the collected lens");
                }
                if (day == today) ink = palette.accent;
                Require(closeValue(control.fillColor.a, expected.a) && (expected.a == 0 ||
                    (closeValue(control.fillColor.r, expected.r) && closeValue(control.fillColor.g, expected.g) && closeValue(control.fillColor.b, expected.b))) &&
                    control.focused == emphasized && (!emphasized || (closeValue(control.ink.r, ink.r) &&
                        closeValue(control.ink.g, ink.g) && closeValue(control.ink.b, ink.b) && closeValue(control.ink.a, ink.a))),
                    label + ": heatmap tint/zero border/today emphasis changed");
            }
            Require(expectedCells == 77 + weekday{today}.iso_encoding() && unknownCells > 0 && zeroCells == 2 && busyCells == 1 &&
                std::count_if(controls.begin(), controls.end(), [](const auto& c) { return c.kind == GlassControl::Kind::Cell; }) == expectedCells,
                label + ": calendar collection contains unexpected cells");

            // The shared button helper omits foreground backgrounds with a null collector;
            // the calendar must still use its full D2D fallback outside that header.
            auto noCollector = glass; noCollector.glassControls = nullptr;
            const auto nullFrame = render(noCollector);
            sameRegions(fallback, nullFrame, label + " null collector");
            Compare(fallback, nullFrame, scale, label + " null collector fallback", D2D1::RectF(0, 0, 384, 48));
            controls.clear();
            const auto contrast = render(glass, true);
            Require(std::none_of(controls.begin(), controls.end(), [](const auto& c) { return c.kind == GlassControl::Kind::Cell; }),
                label + ": high contrast collected a day lens");
            sameRegions(fallback, contrast, label + " high contrast");
            Compare(contrast, render(unavailable, true), scale, label + " high contrast fallback", D2D1::RectF(0, 0, 384, 48));
        }
        std::cout << "AI glass collection passed: read-only calendar geometry/tints, zero/unknown/future, fallback, light/dark, reduced motion and 100/150% DPI. Not Composition backdrop acceptance.\n";
    }

    void CheckHalo(const Frame& zero, const Frame& half, const Frame& full,
        const Layout::Region& region, float scale, const std::string& label)
    {
        size_t signal = 0;
        for (UINT y = 0; y < zero.height; ++y)
        for (UINT x = 0; x < zero.width; ++x)
        {
            const float dipX = (x + 0.5f) / scale, dipY = (y + 0.5f) / scale;
            if (!Inside(dipX, dipY, Bounds(region, 18)) || Inside(dipX, dipY, Bounds(region, 1.5f))) continue;
            for (int channel = 0; channel < 3; ++channel)
            {
                const int a = zero.Pixel(x, y)[channel], b = half.Pixel(x, y)[channel], c = full.Pixel(x, y)[channel];
                if (c != a) ++signal;
                // Fixed mask geometry makes the outer halo affine in opacity.
                // Three byte levels cover mask + blur + composite quantization.
                Require(std::abs(2 * b - a - c) <= 6,
                    label + ": outer halo changed shape at pixel=" + std::to_string(x) + "," + std::to_string(y));
            }
        }
        Require(signal > 0, label + ": halo produced no measurable outer feedback");
    }
}

// Static product-painter images only: no card HWND, compositor animation, IPC,
// peripheral service, device enumeration or product startup.
void ExportCardGallery(Cards::Graphics& graphics, const wchar_t* outputDirectory)
{
    Require(graphics.Ready(), "Graphics must already be initialized in the caller's apartment");
    Require(outputDirectory && *outputDirectory, "missing gallery output directory");
    const auto folder = std::filesystem::absolute(outputDirectory);
    std::filesystem::create_directories(folder);
    const auto snapshot = GalleryFixture();
    for (bool dark : {false, true})
    for (int percent : {100, 150})
    for (Kind kind : AllKinds)
    {
        const float scale = percent / 100.f;
        const auto frame = Render(graphics, kind, snapshot, dark, scale, {}, {}, {}, FrameBackground::Gallery);
        CheckGalleryFrame(frame, scale, Label(kind, scale, dark, {}));
        const auto name = L"gallery-" + std::wstring(IdOf(kind)) + (dark ? L"-dark-" : L"-light-") +
            std::to_wstring(percent) + L".png";
        WritePng(graphics, frame, folder / name, scale);
        if (kind == Kind::PeripheralBattery)
        {
            auto list = snapshot;
            list.peripheralBattery.mode = L"detailed";
            auto& devices = list.peripheralBattery.devices;
            devices.resize(4);
            devices[0].name = L"G502 X"; devices[0].brand = L"logitech";
            devices[1].name = L"ROG 夜魔"; devices[1].brand = L"asusrog"; devices[1].connection = L"usb";
            devices[1].batteries.front().charging = true;
            devices[2].name = L"AirPods Pro 2"; devices[2].brand = L"apple";
            devices[2].batteries = {{L"left", 70, L"", true, false},
                {L"right", 80, L"", true, false}, {L"case", 50, L"", true, true}};
            devices[3].name = L"无线耳机"; devices[3].connection = L"wireless";
            devices[3].stale = true; devices[3].state = L"sleeping";
            const auto detail = Render(graphics, kind, list, dark, scale, {}, {}, {}, FrameBackground::Gallery);
            CheckGalleryFrame(detail, scale, Label(kind, scale, dark, {}) + " detailed list");
            WritePng(graphics, detail, folder / (L"gallery-peripheralList-" +
                std::wstring(dark ? L"dark-" : L"light-") + std::to_wstring(percent) + L".png"), scale);
        }
    }
}

void WritePeripheralPreviews(Cards::Graphics& graphics, const wchar_t* directory)
{
    auto snapshot = Fixture();
    snapshot.peripheralBattery.devices.resize(4);
    snapshot.peripheralBattery.devices[0].name = L"ROG 龙鳞 Ace · 超长名称的无线鼠标";
    snapshot.peripheralBattery.devices[0].brand = L"asusrog";
    snapshot.peripheralBattery.devices[0].connection = L"usb-2.4g";
    snapshot.peripheralBattery.devices[1].name = L"Razer 黑寡妇 V4 · 无线机械键盘";
    snapshot.peripheralBattery.devices[1].brand = L"razer";
    snapshot.peripheralBattery.devices[1].connection = L"usb-2.4g";
    snapshot.peripheralBattery.devices[2].name = L"AirPods Pro 2 · 耳机名称过长的示例";
    snapshot.peripheralBattery.devices[2].brand = L"apple";
    snapshot.peripheralBattery.devices[2].kind = L"earbuds";
    snapshot.peripheralBattery.devices[2].connection = L"bluetooth";
    snapshot.peripheralBattery.devices[3].name = L"Logitech G PRO X · 无线耳机";
    snapshot.peripheralBattery.devices[3].brand = L"logitech";
    snapshot.peripheralBattery.devices[0].batteries[0].percentage = 0;
    snapshot.peripheralBattery.devices[1].batteries[0].percentage = 100;
    snapshot.peripheralBattery.devices[1].batteries[0].charging = true;
    snapshot.peripheralBattery.devices[2].batteries = {
        {L"left", 80, L"", true, false}, {L"right", 80, L"", true, false},
        {L"case", std::nullopt, L"", false, std::nullopt}};
    snapshot.peripheralBattery.devices[3].state = L"disconnected";
    snapshot.peripheralBattery.devices[3].stale = true;
    auto revised = snapshot.peripheralBattery;
    revised.devices[0].brand = L"razer";
    Require(!snapshot.peripheralBattery.SameAppearance(revised), "brand-only change repaints the peripheral card");
    revised = snapshot.peripheralBattery;
    revised.devices[0].source = L"hidpp20";
    Require(!snapshot.peripheralBattery.SameAppearance(revised), "source-only change repaints inferred brand artwork");
    Require(Cards::PeripheralBrandFrom(L"Renamed mouse", L"hidpp20") == Cards::PeripheralBrand::Logitech &&
        Cards::PeripheralBrandFrom(L"小米耳夹耳机", L"bluetooth-bas") == Cards::PeripheralBrand::Xiaomi &&
        Cards::PeripheralBrandFrom(L"Frog keyboard", L"windows-pnp") == Cards::PeripheralBrand::Unknown &&
        Cards::PeripheralBrandFrom(L"Renamed device", L"windows-pnp", L"asusrog") == Cards::PeripheralBrand::Rog,
        "explicit identity and legacy name/source brand inference");
    const auto folder = std::filesystem::absolute(directory);
    std::filesystem::create_directories(folder);
    CheckGlassControls(graphics, folder);
    int written = 0;
    for (const auto* mode : {L"compact", L"detailed"})
    for (bool dark : {false, true})
    for (bool contrast : {false, true})
    for (int percent : {100, 150, 200})
    {
        snapshot.peripheralBattery.mode = mode;
        const float scale = percent / 100.f;
        const auto render = [&](bool reduced)
        {
            return Render(graphics, Cards::Kind::PeripheralBattery, snapshot, dark, scale, {}, {}, {},
                FrameBackground::Theme, 0, contrast, reduced);
        };
        const auto normal = render(false), reduced = render(true);
        if (normal.pixels != reduced.pixels)
        {
            WritePng(graphics, normal, folder / L"unstable-normal.png", scale);
            WritePng(graphics, reduced, folder / L"unstable-reduced.png", scale);
        }
        if (snapshot.peripheralBattery.mode == L"compact")
        {
            const auto& tile = normal.regions.Find(612)->bounds;
            CheckPeripheralValueWidth(graphics, (tile.right - tile.left) / 2.f - 3 - 10);
        }
        Require(normal.pixels == reduced.pixels, "static battery previews must not depend on animation timing");
        Require(normal.width == static_cast<UINT>(384 * scale) &&
            normal.height == static_cast<UINT>((snapshot.peripheralBattery.mode == L"detailed" ? 300 : 200) * scale),
            "battery preview fixed dimensions");
        const std::wstring theme = contrast ? std::wstring(L"high-contrast-system-") + (dark ? L"dark-flag" : L"light-flag") :
            (dark ? L"dark" : L"light");
        for (bool reducedMotion : {false, true})
        {
            const auto path = folder / (L"peripheral-" + std::wstring(mode) + L"-" + theme + L"-" +
                std::to_wstring(percent) + (reducedMotion ? L"-reduced-motion.png" : L"-normal-motion.png"));
            WritePng(graphics, reducedMotion ? reduced : normal, path, scale);
            ++written;
        }
    }
    for (bool dark : {false, true})
    {
        const std::wstring theme = dark ? L"dark" : L"light";
        auto numbered = snapshot;
        numbered.peripheralBattery.devices[0].kind = L"gamepad";
        numbered.peripheralBattery.devices[0].name = L"无线手柄";
        numbered.peripheralBattery.devices[0].brand.clear();
        numbered.peripheralBattery.devices[0].batteries = {{L"battery1", 35}, {L"battery2", 30}};
        numbered.peripheralBattery.devices[1].name = L"组合键盘";
        numbered.peripheralBattery.devices[1].brand.clear();
        numbered.peripheralBattery.devices[1].batteries = {{L"battery 1", 100}, {L"battery 2", 5, L"", false, true},
            {L"battery 3", std::nullopt}, {L"battery 4", 65}};
        for (const auto* mode : {L"compact", L"detailed"})
        {
            numbered.peripheralBattery.mode = mode;
            const auto frame = Render(graphics, Kind::PeripheralBattery, numbered, dark, 1.5f, {});
            WritePng(graphics, frame, folder / (L"numbered-" + std::wstring(mode) + L"-" + theme + L".png"), 1.5f);
        }
        auto rows = snapshot;
        rows.peripheralBattery.mode = L"detailed";
        for (int count = 4; count >= 1; --count)
        {
            rows.peripheralBattery.devices.resize(count);
            const auto frame = Render(graphics, Kind::PeripheralBattery, rows, dark, 1, {});
            Require(frame.height == 100 + count * 50, "preview height follows actual device rows");
            WritePng(graphics, frame, folder / (L"rows-" + std::to_wstring(count) + L"-" + theme + L".png"), 1);
        }
        auto controls = Fixture();
        controls.weather.forecastView = false;
        for (int hour = 12; hour < 18; ++hour)
            controls.weather.hourly.push_back({L"2026-11-12T" + std::to_wstring(hour) + L":00:00+08:00",
                std::to_wstring(hour + 10), L"cloudy", L"0", L"10"});
        for (Kind kind : {Kind::Weather, Kind::Device, Kind::Media})
        {
            WritePng(graphics, Render(graphics, kind, controls, dark, 1.5f, {}),
                folder / (std::wstring(IdOf(kind)) + L"-" + theme + L".png"), 1.5f);
            if (kind == Kind::Device)
            {
                for (auto& endpoint : controls.audio.inputs) endpoint.isMuted = true;
                for (auto& endpoint : controls.audio.outputs) endpoint.isMuted = true;
                WritePng(graphics, Render(graphics, kind, controls, dark, 1.5f, {}),
                    folder / (L"device-muted-" + theme + L".png"), 1.5f);
            }
            if (kind == Kind::Weather)
            {
                controls.weather.forecastView = true;
                WritePng(graphics, Render(graphics, kind, controls, dark, 1.5f, {}),
                    folder / (L"weather-multiday-" + theme + L".png"), 1.5f);
            }
        }
    }
    // The card STA survives on-demand idle teardown. Releasing and recreating
    // graphics on this same thread must drop the logo cache and render again.
    const auto beforeRelease = Render(graphics, Cards::Kind::PeripheralBattery, snapshot, true, 1, {});
    graphics.Release();
    graphics.Release(); // Idle teardown and destruction may both release it.
    Require(graphics.Initialize(), "peripheral graphics reinitialization after release");
    const auto afterRelease = Render(graphics, Cards::Kind::PeripheralBattery, snapshot, true, 1, {});
    Require(beforeRelease.pixels == afterRelease.pixels, "brand rendering survives same-thread graphics release/recreate");
    std::cout << "Peripheral graphics release/recreate on the same thread passed.\n";
    std::cout << "Exported " << written << " static peripheral PNGs to " << Cards::WideToUtf8(folder.wstring())
        << "; high contrast uses the current Windows palette for both app-theme flags."
        << " All input is synthetic, no HWND/IPC/peripheral reads or animations.\n";
}

void TestCardRenderingStability(Cards::Graphics& graphics)
{
    Require(graphics.Ready(), "Graphics must already be initialized in the caller's apartment");
    CheckGlassControls(graphics);
    CheckTrafficGlassSelection(graphics);
    CheckAiUsageGlassCollection(graphics);
    CheckImageCache(graphics);
    CheckCoverCrossfade(graphics);
    CheckPeripheralAppearance(graphics);
    const Snapshot snapshot = Fixture();
    for (const bool dark : {false, true})
    {
        auto reversed = snapshot;
        auto& day = reversed.weather.forecast.front();
        std::swap(day.min, day.max);
        const auto ordered = Render(graphics, Kind::Weather, snapshot, dark, 1, {});
        const auto swapped = Render(graphics, Kind::Weather, reversed, dark, 1, {});
        Compare(ordered, swapped, 1, "inverted forecast uses the same low and high");
        Require(swapped.regions.Find(440) && ordered.regions.Find(440) &&
            swapped.regions.Find(440)->name == ordered.regions.Find(440)->name,
            "forecast accessibility agrees with the temperature bar");
    }
    // Taskbar themes arrive on the shared wire. Neither lyric row nor
    // the sung part of a word should inherit these four saturated colours.
    auto themed = snapshot;
    Protocol::Changes change;
    Require(Protocol::ApplySnapshot(themed, LR"({"lyrics":{"revision":800,"available":true,
        "currentLineIndex":0,"current":"当前歌词","next":"下一行","currentTranslation":"本行译文",
        "style":{"primaryColor":"#FFFF0000","secondaryColor":"#FF00FF00",
        "translationColor":"#FF0000FF","wordScanOverlayColor":"#FFFF00FF"}}})", change) &&
        change.lyrics && themed.lyrics.current == L"当前歌词", "recognize themed lyrics");
    auto neutral = snapshot;
    Require(Protocol::ApplySnapshot(neutral, LR"({"lyrics":{"revision":800,"available":true,
        "currentLineIndex":0,"current":"当前歌词","next":"下一行","currentTranslation":"本行译文"}})", change),
        "recognize lyrics without taskbar overrides");
    for (bool dark : {false, true})
    for (bool translation : {false, true})
    for (double scan : {-1., .5})
    {
        themed.lyrics.translationMode = neutral.lyrics.translationMode = translation;
        themed.lyrics.wordScan = neutral.lyrics.wordScan = scan;
        const auto normal = Render(graphics, Kind::Media, neutral, dark, 1.25f, {});
        const auto coloured = Render(graphics, Kind::Media, themed, dark, 1.25f, {});
        Require(normal.pixels == coloured.pixels, "taskbar colours must not affect card lyrics");
        auto changed = themed;
        changed.lyrics.current.clear();
        changed.lyrics.currentLineIndex = -1;
        Require(Render(graphics, Kind::Media, changed, dark, 1.25f, {}).pixels != normal.pixels,
            "media colour comparison must contain visible lyrics");
    }
    auto noCredits = snapshot;
    noCredits.weather.provider.clear(); noCredits.weather.alertsAttribution.clear(); noCredits.weather.airAttribution.clear();
    for (bool dark : {false, true})
    for (bool contrast : {false, true})
    {
        const auto baseline = Render(graphics, Kind::Weather, noCredits, dark, 1, {}, {}, {}, FrameBackground::Theme, 0, contrast);
        auto withCredits = noCredits;
        withCredits.weather.provider = L"和风天气";
        for (bool fallbackOnly : {false, true})
        {
            withCredits.weather.alertsAttribution = fallbackOnly ? L"" : L"https://developer.qweather.com/attribution.html";
            withCredits.weather.airAttribution = fallbackOnly ? L"" : L"Synthetic API provenance";
            const auto frame = Render(graphics, Kind::Weather, withCredits, dark, 1, {}, {}, {}, FrameBackground::Theme, 0, contrast);
            Require(!frame.regions.Find(402) && !frame.regions.Find(403) && !frame.regions.Find(451),
                "weather branding has no pointer, keyboard or accessibility regions");
            Compare(baseline, frame, 1, "weather API provenance and provider fallback do not paint card branding");
        }
    }
    auto revised = snapshot;
    // Automatic snapshot delivery with unchanged visible data must be pixel-stable.
    ++revised.weather.revision; ++revised.traffic.revision; ++revised.audio.revision;
    ++revised.media.revision; ++revised.lyrics.revision; ++revised.update.revision; ++revised.peripheralBattery.revision;
    ++revised.aiUsage.revision;
    constexpr size_t hoverIndex = 42;
    const auto& hoverDay = snapshot.traffic.days.at(hoverIndex);
    Require(hoverDay.known && hoverDay.totalKiB > 0 && hoverDay.level == 3, "expected a populated halo target");
    const int trafficTarget = snapshot.traffic.CellId(hoverDay);
    const Kind kinds[] = {Kind::Weather, Kind::Device, Kind::Media, Kind::Traffic, Kind::Update, Kind::PeripheralBattery, Kind::AiUsage};
    for (bool dark : {false, true})
    for (float dpi : {1.0f, 1.25f, 1.5f, 2.0f})
    for (float fit : {1.0f, 0.93f})
    {
        const float scale = dpi * fit;
        const D2D1_POINT_2F origin{};
        const auto label = Label(Kind::Weather, scale, dark, origin);
        const auto lines = Lines(graphics, snapshot.weather.alerts.front().text, label);
        const auto weather = Render(graphics, Kind::Weather, snapshot, dark, scale, origin);
        for (Kind kind : kinds) Render(graphics, kind, snapshot, dark, scale, origin);
        CompareLines(lines, Lines(graphics, snapshot.weather.alerts.front().text, label), label + " interleaved");
        EvictFormats(graphics, label);
        CompareLines(lines, Lines(graphics, snapshot.weather.alerts.front().text, label), label + " cache eviction");
        Compare(weather, Render(graphics, Kind::Weather, revised, dark, scale, origin), scale, label + " cache/revision");
        auto blank = snapshot;
        blank.weather.alerts.front().text = L" ";
        const auto withoutBody = Render(graphics, Kind::Weather, blank, dark, scale, origin);
        Require(Compare(weather, withoutBody, scale, label + " warning body presence",
            D2D1::RectF(15, 325, 369, 341)) > 20, label + ": real weather painter did not draw warning text");

        for (Kind kind : kinds)
        {
            const auto baseline = Render(graphics, kind, snapshot, dark, scale, origin);
            const auto kindLabel = Label(kind, scale, dark, origin);
            Compare(baseline, Render(graphics, kind, revised, dark, scale, origin), scale, kindLabel + " repeat/revision");
            if (kind == Kind::AiUsage)
            {
                Paint::Interaction glass;
                glass.glass = true; glass.dark = dark;
                const auto reflected = Render(graphics, kind, snapshot, dark, scale, origin, glass);
                Compare(reflected, Render(graphics, kind, revised, dark, scale, origin, glass), scale,
                    kindLabel + " glass repeat/revision");
                Compare(reflected, Render(graphics, kind, snapshot, dark, scale, {17, 29}, glass), scale,
                    kindLabel + " glass atlas translation", {}, 1);
            }
            const auto checkAtlas = [&](const Frame& reference, const Snapshot& input, const std::string& variant)
            {
                for (const auto offset : {D2D1::Point2F(17, 29), D2D1::Point2F(111, 7)})
                {
                    const auto translated = Render(graphics, kind, input, dark, scale, offset);
                    Compare(translated, Render(graphics, kind, input, dark, scale, offset), scale,
                        Label(kind, scale, dark, offset) + variant + " same-offset repeat");
                    // Integer translation can change a vector edge's final UNORM8
                    // rounding by one level. Repeated frames remain byte-exact;
                    // this narrow allowance applies only across atlas origins.
                    Compare(reference, translated, scale,
                        Label(kind, scale, dark, offset) + variant + " atlas translation (same-offset repeat byte-exact)", {}, 1);
                }
            };
            checkAtlas(baseline, snapshot, "");
            if (kind == Kind::Traffic)
            {
                // A client can still receive the pre-scroll 12-week contract.
                // Its different centering needs the same subpixel stability checks.
                auto legacy = snapshot;
                auto& calendar = legacy.traffic;
                const int skip = calendar.weeks - 12;
                Require(skip > 0, "scrollable fixture must be wider than the legacy contract");
                calendar.days.erase(calendar.days.begin(), calendar.days.begin() + skip * 7);
                for (auto& day : calendar.days) day.week -= skip;
                calendar.weeks = 12;
                calendar.weeksBack = calendar.maxWeeksBack = 0;
                calendar.FollowToday();
                const auto old = Render(graphics, kind, legacy, dark, scale, origin);
                Require(old.regions.All().size() == 84, "legacy calendar must not add paging buttons");
                checkAtlas(old, legacy, " legacy12");
            }

            const std::vector<int> ids = kind == Kind::Device ? std::vector<int>{200, 201, 202} :
                kind == Kind::Media ? std::vector<int>{100} : kind == Kind::Traffic ? std::vector<int>{trafficTarget} :
                kind == Kind::Weather ? std::vector<int>{400} : kind == Kind::PeripheralBattery ? std::vector<int>{600, 601, 603} :
                kind == Kind::AiUsage ? std::vector<int>{700, 701} : std::vector<int>{500};
            for (int id : ids)
            {
                const auto* region = baseline.regions.Find(id);
                Require(region && region->enabled, kindLabel + ": fixture control unavailable id=" + std::to_string(id));
                const auto controlLabel = kindLabel + " control=" + std::to_string(id);
                Frame half;
                for (float opacity : {0.25f, 0.5f, 1.0f})
                {
                    Paint::Interaction interaction;
                    interaction.hover[id] = opacity;
                    auto hovered = Render(graphics, kind, snapshot, dark, scale, origin, interaction);
                    const auto frameLabel = controlLabel + " hover=" + std::to_string(opacity);
                    auto allowed = Bounds(*region, kind == Kind::Traffic ? 20.0f : 2.0f);
                    if (region->type == Layout::RegionType::Slider)
                    {
                        const float center = (region->bounds.top + region->bounds.bottom) / 2.0f;
                        allowed = D2D1::RectF(allowed.left - 6, center - 7, allowed.right + 6, center + 7);
                    }
                    Require(Compare(baseline, hovered, scale, frameLabel, allowed) > 0, frameLabel + ": feedback absent");
                    if (id == 100 || id == 201)
                        CheckCircleAndGlyph(baseline, hovered, *region, scale, dark, frameLabel);
                    if (kind == Kind::Traffic && opacity == 1.0f)
                        CheckHalo(baseline, half, hovered, *region, scale, frameLabel);
                    if (opacity == 0.5f) half = std::move(hovered);
                }
                if (region->type == Layout::RegionType::Button)
                {
                    Paint::Interaction interaction;
                    interaction.pressed = id;
                    const auto pressed = Render(graphics, kind, snapshot, dark, scale, origin, interaction);
                    Require(Compare(baseline, pressed, scale, controlLabel + " pressed", Bounds(*region, 2)) > 0,
                        controlLabel + ": pressed feedback absent");
                    if (id == 100 || id == 201)
                        CheckCircleAndGlyph(baseline, pressed, *region, scale, dark, controlLabel + " pressed");
                }
                Paint::Interaction focus;
                focus.focused = id;
                const auto focused = Render(graphics, kind, snapshot, dark, scale, origin, focus);
                Require(Compare(baseline, focused, scale, controlLabel + " focused",
                    Bounds(*region, kind == Kind::Traffic ? 20.0f : 2.0f)) > 0,
                    controlLabel + ": keyboard focus feedback absent");
                if (id == 100 || id == 201)
                    CheckCircleAndGlyph(baseline, focused, *region, scale, dark, controlLabel + " focused");
                // Returning to the same immutable input must remove all hover residue.
                Compare(baseline, Render(graphics, kind, snapshot, dark, scale, origin), scale, controlLabel + " leave");
            }
        }
    }
    // Cells without a persistent halo must also approach zero continuously.
    // Testing only populated level-3 cells misses the old base-intensity jump.
    for (const int level : {0, 1})
    for (const bool dark : {false, true})
    {
        auto low = snapshot;
        auto& day = low.traffic.days.at(hoverIndex);
        day.level = level;
        day.known = level != 0;
        day.totalKiB = 0;
        constexpr float scale = 1.25f;
        const auto label = "low traffic level=" + std::to_string(level);
        const auto zero = Render(graphics, Kind::Traffic, low, dark, scale, {});
        Paint::Interaction interaction;
        interaction.hover[trafficTarget] = 0.001f;
        const auto nearZero = Render(graphics, Kind::Traffic, low, dark, scale, {}, interaction);
        for (size_t i = 0; i < zero.pixels.size(); ++i)
            if (std::abs(int(zero.pixels[i]) - int(nearZero.pixels[i])) > 1)
                Require(false, label + ": first hover frame jumps in brightness");
        interaction.hover[trafficTarget] = 0.5f;
        const auto half = Render(graphics, Kind::Traffic, low, dark, scale, {}, interaction);
        interaction.hover[trafficTarget] = 1.0f;
        const auto full = Render(graphics, Kind::Traffic, low, dark, scale, {}, interaction);
        const auto* target = zero.regions.Find(trafficTarget);
        Require(target && target->enabled, label + ": day must remain selectable");
        CheckHalo(zero, half, full, *target, scale, label);
    }
    std::cout << "Card pixel stability and Chinese line metrics passed: 100/125/150/200% DPI, "
        "100/93% fit, light/dark, three atlas origins, cache eviction, control shapes and low-level halos.\n";
}
