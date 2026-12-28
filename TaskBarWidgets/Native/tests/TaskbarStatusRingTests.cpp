#include "../TrafficMonitor/TaskbarStatusRing.h"
#include "../TrafficMonitor/TaskbarRingSources.h"

#include <winrt/Windows.Foundation.h>

#include <windows.h>
#include <gdiplus.h>
#include <wincodec.h>
#include <wrl/client.h>
#include "../TrafficMonitor/TaskbarRingFrame.h"

#include <algorithm>
#include <cstdint>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

using namespace TaskbarStatusRing;

namespace
{
    void Require(bool condition, const char* message)
    {
        if (!condition) throw std::runtime_error(message);
    }

    std::uint32_t Over(std::uint32_t dst, std::uint32_t src)
    {
        const std::uint32_t sa = src >> 24;
        const std::uint32_t sr = (src >> 16) & 0xffu, sg = (src >> 8) & 0xffu, sb = src & 0xffu;
        const std::uint32_t da = dst >> 24, dr = (dst >> 16) & 0xffu, dg = (dst >> 8) & 0xffu, db = dst & 0xffu;
        const std::uint32_t ia = 255u - sa;
        const auto mix = [&](std::uint32_t s, std::uint32_t d) { return s + d * ia / 255u; };
        return (mix(sa, da) << 24) | (mix(sr, dr) << 16) | (mix(sg, dg) << 8) | mix(sb, db);
    }

    void SavePng(const std::uint32_t* premul, int width, int height, const std::filesystem::path& path)
    {
        using namespace Microsoft::WRL;
        Require(width > 0 && height > 0 && premul != nullptr, "PNG export needs a non-empty buffer.");
        const size_t count = static_cast<size_t>(width) * height;
        std::vector<std::uint32_t> straight(count);
        for (size_t i = 0; i < count; ++i)
        {
            const std::uint32_t p = premul[i];
            const unsigned a = p >> 24;
            const unsigned b = p & 0xffu, g = (p >> 8) & 0xffu, r = (p >> 16) & 0xffu;
            if (a == 0u || a == 255u) { straight[i] = p; continue; }
            const auto demul = [&](unsigned c) { return static_cast<unsigned>((c * 255u + a / 2u) / a); };
            straight[i] = (a << 24) | (demul(r) << 16) | (demul(g) << 8) | demul(b);
        }

        ComPtr<IWICImagingFactory> factory;
        Require(SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))),
            "WIC imaging factory could not be created.");
        ComPtr<IWICStream> stream;
        Require(SUCCEEDED(factory->CreateStream(&stream)), "WIC stream creation failed.");
        Require(SUCCEEDED(stream->InitializeFromFilename(path.c_str(), GENERIC_WRITE)), "WIC stream could not open the output file.");
        ComPtr<IWICBitmapEncoder> encoder;
        Require(SUCCEEDED(factory->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder)), "WIC PNG encoder creation failed.");
        Require(SUCCEEDED(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache)), "WIC encoder initialization failed.");
        ComPtr<IWICBitmapFrameEncode> frame;
        Require(SUCCEEDED(encoder->CreateNewFrame(&frame, nullptr)), "WIC frame creation failed.");
        Require(SUCCEEDED(frame->Initialize(nullptr)), "WIC frame initialization failed.");
        Require(SUCCEEDED(frame->SetSize(static_cast<UINT>(width), static_cast<UINT>(height))), "WIC frame sizing failed.");
        WICPixelFormatGUID format = GUID_WICPixelFormat32bppBGRA;
        Require(SUCCEEDED(frame->SetPixelFormat(&format)), "WIC pixel format could not be set.");
        const UINT stride = static_cast<UINT>(width) * 4u;
        Require(SUCCEEDED(frame->WritePixels(static_cast<UINT>(height), stride, stride * static_cast<UINT>(height),
            reinterpret_cast<BYTE*>(straight.data()))), "WIC pixel write failed.");
        Require(SUCCEEDED(frame->Commit()), "WIC frame commit failed.");
        Require(SUCCEEDED(encoder->Commit()), "WIC encoder commit failed.");
    }

    std::vector<std::uint32_t> RenderPixels(const Design& design, const Frame& frame, Palette palette, int side)
    {
        if (side <= 0) return {};
        TaskbarStatusRing::Image image;
        const Scene scene = Resolve(design, frame, palette);
        if (!image.Update(side, design, scene, palette)) return {};
        return std::vector<std::uint32_t>(image.Pixels(), image.Pixels() + static_cast<size_t>(side) * side);
    }

    struct Tile
    {
        int side = 0;
        std::vector<std::uint32_t> pixels;
        std::uint32_t background = 0xfff4f5f7u;
    };

    void ComposeAndSave(const std::vector<Tile>& tiles, int cell, int columns, const std::filesystem::path& path)
    {
        if (tiles.empty()) return;
        const int rows = static_cast<int>((tiles.size() + columns - 1) / columns);
        const int width = columns * cell;
        const int height = rows * cell;
        std::vector<std::uint32_t> canvas(static_cast<size_t>(width) * height);
        for (size_t i = 0; i < tiles.size(); ++i)
        {
            const int col = static_cast<int>(i % columns);
            const int row = static_cast<int>(i / columns);
            for (int y = 0; y < cell; ++y)
                for (int x = 0; x < cell; ++x)
                    canvas[static_cast<size_t>(row * cell + y) * width + (col * cell + x)] = tiles[i].background;
            if (static_cast<int>(tiles[i].pixels.size()) != tiles[i].side * tiles[i].side) continue;
            const int ox = col * cell + (cell - tiles[i].side) / 2;
            const int oy = row * cell + (cell - tiles[i].side) / 2;
            for (int y = 0; y < tiles[i].side; ++y)
                for (int x = 0; x < tiles[i].side; ++x)
                {
                    const std::uint32_t src = tiles[i].pixels[static_cast<size_t>(y) * tiles[i].side + x];
                    const size_t di = static_cast<size_t>(oy + y) * width + (ox + x);
                    canvas[di] = Over(canvas[di], src);
                }
        }
        SavePng(canvas.data(), width, height, path);
    }

    void TestPlacement()
    {
        Require(Place(false, true, 32, 8, 200).offsetX == 0, "Disabled ring has no offset.");
        const auto two = Place(true, true, 32, 8, 200);
        Require(two.x == 0 && two.y == 0 && two.side == 32 && two.offsetX == 40 && two.offsetY == 0,
            "Horizontal placement advances by side plus gap.");
        const auto one = Place(true, true, 21, 0, 200);
        Require(one.side == 21 && one.offsetX == 21, "Horizontal placement without gap.");
        const auto rail = Place(true, false, 32, 4, 46);
        Require(rail.x == 7 && rail.y == 0 && rail.side == 32 && !rail.offsetX && rail.offsetY == 36,
            "Vertical placement centers and advances vertically.");
        Require(Place(true, false, 32, 4, 22).side == 22, "Vertical placement clamps to available width.");
    }

    void TestDefaultsAndColors()
    {
        const Palette light = Colors(true);
        const Palette dark = Colors(false);
        Require(light.text != dark.text || light.cpu != dark.cpu, "Light and dark palettes differ.");
        Require(!light.highContrast, "Palettes are not high contrast by default.");
        Require((light.text >> 24) == 0xffu && (light.cpu >> 24) == 0xffu && (light.memory >> 24) == 0xffu,
            "Palette colors are opaque.");

        Require(Range{} == Range{0, 100, 75, 90}, "Default range keeps the historical thresholds.");
        Require(DefaultRange(Metric::Cpu) == Range{0, 100, 75, 90}, "CPU keeps the legacy 75/90 thresholds.");
        for (int metric = 0; metric < MetricCount; ++metric)
        {
            const Range r = DefaultRange(metric);
            Require(r.min >= 0 && r.min <= r.max, "Default range is ordered.");
            Require(r.warning >= 0 && r.critical >= 0, "Default thresholds are non-negative.");
            Require(r.warning <= r.critical, "Default thresholds do not invert.");
            if (r.warning > 0 || r.critical > 0)
                Require(r.warning < r.critical, "Active default thresholds are strictly ordered.");
        }
    }

    void TestExampleFrames()
    {
        const Frame normal = ExampleFrame(0);
        Require(normal.values[Metric::Cpu] == 37 && normal.values[Metric::Memory] == 72
            && normal.values[Metric::Traffic] == 2048, "Scenario 0 carries cpu, memory and traffic.");

        const Frame charging = ExampleFrame(1);
        Require(charging.charging, "Scenario 1 is charging.");
        Require(charging.values[Metric::Battery] >= 0, "Scenario 1 has a battery reading.");

        const Frame low = ExampleFrame(2);
        Require(low.network == Frame::Offline, "Scenario 2 is offline.");
        Require(low.values[Metric::Battery] >= 0 && low.values[Metric::Battery] < 20, "Scenario 2 has a low battery.");

        const Frame empty = ExampleFrame(3);
        Require(empty.values[Metric::Cpu] == -1 && empty.values[Metric::Battery] == -1
            && !empty.charging && !empty.bluetoothAudio && empty.devices.empty(), "Scenario 3 is empty.");

        const Frame bluetooth = ExampleFrame(4);
        Require(bluetooth.bluetoothAudio, "Scenario 4 uses Bluetooth audio.");
    }

    void TestFieldSchema()
    {
        const std::wstring schema = FieldSchema();
        Require(!schema.empty(), "FieldSchema returns content.");
        Require(schema.size() > 32, "FieldSchema is a meaningful description.");
    }

    void TestParseDefaultsAndRoundTrip()
    {
        Dashboard empty;
        Require(ParseDashboard(L"", empty), "Empty string is a valid default.");
        Require(empty == Dashboard{}, "Empty string yields the default dashboard.");

        Dashboard object;
        Require(!ParseDashboard(L"{}", object), "A non-empty configuration requires a version and items.");

        Dashboard round;
        Require(ParseDashboard(LR"({"v":1,"spacing":7,"items":[{"enabled":true,"shape":2,"size":80,"layout":0,"left":3,"leftColor":"#112233","low":15,"full":98}]})", round),
            "Versioned dashboard with a customized item parses.");
        Require(round.spacing == 7 && round.items.size() == 1, "Spacing and item count round-trip.");
        const Design& item = round.items[0];
        Require(item.enabled && item.shape == 2 && item.size == 80 && item.layout == 0 && item.left == 3,
            "Explicit numeric and flag fields round-trip.");
        Require(item.leftColor == 0xff112233u, "Hex color round-trips to opaque ARGB.");
        Require(item.low == 15 && item.full == 98, "Battery thresholds round-trip.");
        Require(item.right == 1 && item.center == 0 && item.footer == 0, "Omitted fields keep their defaults.");

        Dashboard ranges;
        Require(ParseDashboard(LR"({"v":1,"items":[{"ranges":{"0":[0,100,60,80],"1":[0,100,70,90]}}]})", ranges),
            "Per-metric range overrides parse.");
        Require(ranges.items[0].ranges[Metric::Cpu] == Range{0, 100, 60, 80}, "CPU range override applies.");
        Require(ranges.items[0].ranges[Metric::Memory] == Range{0, 100, 70, 90}, "Memory range override applies.");
        Require(ranges.items[0].ranges[Metric::Gpu] == DefaultRange(Metric::Gpu), "Unoverridden metrics keep defaults.");

        Dashboard adaptive;
        Require(ParseDashboard(LR"({"v":1,"items":[{"leftColor":""}]})", adaptive), "Empty color string parses.");
        Require(adaptive.items[0].leftColor == 0u, "Empty color string is the adaptive default.");

        Dashboard text;
        Require(ParseDashboard(LR"({"v":1,"items":[{"name":"CPU","symbol":"X"}]})", text), "Text fields parse.");
        Require(text.items[0].name == L"CPU" && text.items[0].symbol == L"X", "Text fields round-trip.");

        Dashboard multi;
        Require(ParseDashboard(LR"({"v":1,"spacing":3,"items":[{},{"enabled":false}]})", multi), "Multiple items parse.");
        Require(multi.items.size() == 2 && multi.items[0].enabled && !multi.items[1].enabled, "Multiple items round-trip.");

        Dashboard overwrite;
        Require(ParseDashboard(LR"({"v":1,"spacing":9,"items":[{}]})", overwrite), "Sparse payload parses.");
        Require(overwrite.spacing == 9 && overwrite.items.size() == 1, "Successful parse overwrites the result.");
    }

    void RequireReject(const std::wstring& json, const char* message)
    {
        Dashboard saved;
        saved.spacing = 11;
        Design special;
        special.name = L"keep-me";
        special.enabled = true;
        saved.items.assign(1, special);
        const Dashboard before = saved;
        Require(!ParseDashboard(json, saved), message);
        Require(saved == before, "Rejected input leaves the saved dashboard unchanged.");
    }

    void TestParseInvalid()
    {
        RequireReject(L"{", "Malformed JSON is rejected.");
        RequireReject(L"[]", "A non-object root is rejected.");
        RequireReject(LR"({"v":1,"items":[]})", "Zero items is rejected.");
        RequireReject(LR"({"v":1,"items":[{"enabled":false},{"enabled":false}]})", "All-disabled rings are rejected.");
        RequireReject(LR"({"v":1,"items":[{"outer":3,"center":10,"footer":5}]})", "Hiding outer, center and footer together is rejected.");
        RequireReject(LR"({"v":1,"items":[{"low":90,"full":90}]})", "Low threshold must be below full.");
        RequireReject(LR"({"v":1,"items":[{"low":95,"full":20}]})", "Inverted battery thresholds are rejected.");
        RequireReject(LR"({"v":1,"items":[{"shape":"round"}]})", "Wrong type for a numeric field is rejected.");
        RequireReject(LR"({"v":1,"items":[{"enabled":1}]})", "Wrong type for a flag is rejected.");
        RequireReject(LR"({"v":1,"spacing":"two","items":[{}]})", "Wrong type for spacing is rejected.");
        RequireReject(LR"({"v":1,"items":[{"shape":5}]})", "Out-of-range shape is rejected.");
        RequireReject(LR"({"v":1,"items":[{"left":25}]})", "Out-of-range metric is rejected.");
        RequireReject(LR"({"v":1,"items":[{"size":10}]})", "Out-of-range size is rejected.");
        RequireReject(LR"({"v":1,"items":[{"low":0}]})", "Out-of-range low threshold is rejected.");
        RequireReject(LR"({"v":1,"items":[{"full":101}]})", "Out-of-range full threshold is rejected.");
        RequireReject(LR"({"v":1,"items":[{"bogusField":1}]})", "Unknown field is rejected.");
        RequireReject(LR"({"v":1,"items":[{"ranges":{"20":[0,100,75,90]}}]})", "Out-of-range metric override is rejected.");
        RequireReject(LR"({"v":1,"items":[{"ranges":{"0":[0,100,75]}}]})", "Short range override is rejected.");
        RequireReject(LR"({"v":1,"items":[{"ranges":{"0":[0,100,75,90,95]}}]})", "Long range override is rejected.");
        RequireReject(LR"({"v":1,"items":[{"ranges":{"0":"high"}}]})", "Non-array range override is rejected.");
        RequireReject(LR"({"v":1,"items":[{"leftColor":"red"}]})", "Named color is rejected.");
        RequireReject(LR"({"v":1,"items":[{"leftColor":"#12345"}]})", "Short hex color is rejected.");
        RequireReject(LR"({"v":1,"items":[{"leftColor":"#12345G"}]})", "Invalid hex color is rejected.");
        RequireReject(LR"({"v":1,"items":[{"leftColor":123}]})", "Numeric color is rejected.");
    }

    void TestResolve()
    {
        const Palette light = Colors(true);
        Design d;

        Frame normal;
        normal.values[Metric::Cpu] = 37;
        normal.values[Metric::Memory] = 72;

        d.layout = 0;
        d.left = Metric::Cpu;
        d.ranges[Metric::Cpu] = Range{0, 100, 0, 0};
        Scene single = Resolve(d, normal, light);
        Require(!single.dual && single.outer, "Single layout disables the second arc.");
        Require(single.left.fill == 370, "CPU percentage fills the 0..1000 arc scale.");

        d.layout = 1;
        d.right = Metric::Memory;
        d.ranges[Metric::Memory] = Range{0, 100, 0, 0};
        Scene dual = Resolve(d, normal, light);
        Require(dual.dual, "Dual layout enables the second arc.");
        Require(dual.left.fill == 370 && dual.right.fill == 720, "Dual arcs fill from their own metrics.");

        Design threshold = d;
        threshold.colorMode = 1;
        threshold.layout = 0;
        threshold.left = Metric::Cpu;
        threshold.ranges[Metric::Cpu] = Range{0, 100, 50, 80};
        threshold.leftColor = 0xff203040u;
        threshold.warningColor = 0xfff5a524u;
        threshold.criticalColor = 0xffe45454u;

        Frame low; low.values[Metric::Cpu] = 30;
        Frame warn; warn.values[Metric::Cpu] = 60;
        Frame crit; crit.values[Metric::Cpu] = 90;
        Require(Resolve(threshold, low, light).left.color == threshold.leftColor, "Below warning keeps the base color.");
        Require(Resolve(threshold, warn, light).left.color == threshold.warningColor, "Warning level uses the warning color.");
        Require(Resolve(threshold, crit, light).left.color == threshold.criticalColor, "Critical level uses the critical color.");

        Design hidden = d;
        hidden.outer = 3;
        Require(!Resolve(hidden, normal, light).outer, "Hidden outer ring resolves off.");
        hidden.outer = 0;
        hidden.footer = 5;
        Require(!Resolve(hidden, normal, light).footer, "Hidden footer resolves off.");

        Palette contrast = light;
        contrast.highContrast = true;
        const Scene contrasted = Resolve(d, normal, contrast);
        Require(contrasted.outer && contrasted.left.fill == 370, "High-contrast palette still resolves.");

        const Scene scenario = Resolve(Design{}, ExampleFrame(0), light);
        Require(!scenario.center.text.empty(), "Default center shows a numeric reading.");
        Require(scenario.glow >= 0 && scenario.glow <= 100, "Glow stays within its documented range.");
    }

    void TestPeripheralHistory()
    {
        PeripheralTaskbar::Device cached{std::wstring(32, L'a'), L"Cached", L"online", false,
            {{L"main", 98, L"", false, true}}};
        cached.isHistory = true;
        PeripheralTaskbar::Device current{std::wstring(32, L'b'), L"Current", L"online", false,
            {{L"main", 24, L"", false, false}}};
        auto& provider = PeripheralTaskbar::Provider::Instance();
        provider.Apply({1, false, {cached, current}}, {cached.id});
        Frame sample;
        sample.values[Cpu] = 37;
        sample.devices = Devices();
        Require(sample.devices.size() == 2 && !sample.devices.front().connected && sample.devices.front().percent == -1,
            "Pinned history must not supply a current percentage even with an online state.");
        Design d;
        d.outer = 2;
        d.center = 7;
        d.deviceLayout = 1;
        const auto automatic = Resolve(d, sample, Colors(true));
        Require(automatic.left.fill == 240 && automatic.right.fill == -1 && automatic.center.text == L"24",
            "Automatic slots must skip pinned history.");
        d.device = cached.id;
        d.deviceFallback = 2;
        d.fallback = 0;
        const auto pinned = Resolve(d, sample, Colors(true));
        Require(!pinned.outer && pinned.center.text == L"37", "A cached value must respect both disconnect fallbacks.");
    }

    void TestForgottenRingAlias()
    {
        auto& provider = PeripheralTaskbar::Provider::Instance();
        const std::wstring saved(32, L'c'), old(32, L'd'), current(32, L'e');
        Design design;
        design.outer = 2;
        design.deviceLayout = 1;
        design.device = saved + L":left";
        design.deviceRight = saved + L":right";
        provider.Apply({2, false, {}, {{saved, old}}}, {saved});
        const auto pin = PinnedId(design.device);
        Require(pin == saved && PinnedId(design.deviceRight) == saved, "Keep raw pins across a changed alias.");
        PeripheralTaskbar::Device fresh{current, L"Fresh", L"online", false,
            {{L"left", 19, L"", false, false}, {L"right", 47, L"", false, false}}};
        provider.Apply({3, false, {fresh}, {{saved, current}}, {old, saved}}, {pin});
        Frame sample;
        sample.devices = Devices();
        auto scene = ResolveLive(design, sample, Colors(true));
        Require(sample.devices.size() == 2 && scene.left.fill == 190 && scene.right.fill == 470,
            "Both ring components follow a re-proven alias without retaining the previous target.");
        fresh.id = saved;
        fresh.batteries.front().percentage = 68;
        provider.Apply({4, false, {fresh}, {}, {current, saved}}, {pin});
        sample.devices = Devices();
        scene = ResolveLive(design, sample, Colors(true));
        Require(sample.devices.size() == 2 && scene.left.fill == 680 && scene.right.fill == 470,
            "A returned identity uses its own readings after the last alias is removed.");
    }

    void TestSourceChanges()
    {
        auto sample = ExampleFrame(0);
        const auto colors = Colors(false);
        Design d;
        for (int rate : {0, 1, 99, 100, 1023, 1024, 10239, 10240})
        {
            sample.values[Traffic] = rate;
            const int dots = (rate >= 1) + (rate >= 100) + (rate >= 1024) + (rate >= 10240);
            Require(Resolve(d, sample, colors).bottom.fill == 250 * dots, "Legacy traffic steps changed.");
        }
        d.outer = 1;
        auto charging = ExampleFrame(1);
        auto battery = Resolve(d, charging, colors);
        Require(!battery.dual && battery.animating && battery.glow > 0 && !battery.top.text.empty(), "Charging controls did not reach the outer ring.");
        d.split = true;
        const auto split = Resolve(d, charging, colors);
        Require(split.dual && split.left == split.right, "Split growth should be symmetric.");
        d.heartbeat = false;
        Require(Resolve(d, charging, colors).top.scale != battery.top.scale, "Heartbeat should modulate the bolt.");
        charging.phase = 0;
        Require(Resolve(d, charging, colors).glow == 0, "Reduced motion must suppress charging effects.");
        d.outer = 2;
        auto connected = ExampleFrame(4);
        connected.charging = true;
        connected.phase = 40;
        Require(!Resolve(d, connected, colors).animating, "An inactive battery fallback started animation.");
        d.deviceFallback = 1;
        d.top = 3;
        d.topMetric = Memory;
        auto headset = ExampleFrame(4);
        headset.devices.insert(headset.devices.begin(), {L"unknown", L"Unknown", -1, true});
        const auto stereo = Resolve(d, headset, colors);
        Require(stereo.dual && stereo.left.fill == 720 && stereo.right.fill == 860,
            "Automatic pairing must skip unavailable values without combining ear readings.");
        {
            auto symbols = d;
            symbols.deviceTop = true;
            symbols.center = 9; // Metric icon
            symbols.centerMetric = Peripheral;
            Require(Resolve(symbols, headset, colors).top.text == L"\uf4c0", "The example shows separate earbuds.");
            auto mouse = headset;
            mouse.devices[1].kind = L"mouse";
            auto scene = Resolve(symbols, mouse, colors);
            Require(scene.top.text == L"\ue962" && scene.center.text == L"\ue962", "Selected mouse icon.");
            mouse.devices[1].kind = L"unknown-future-kind";
            Require(Resolve(symbols, mouse, colors).top.text == L"\ue950", "Unrecognized kind fallback.");
            symbols.deviceTop = false;
            Require(Resolve(symbols, mouse, colors).top.text.empty(), "Disabled peripheral glyph.");
        }
        {
            auto cells = d;
            cells.deviceLayout = 1;
            cells.device.clear();
            cells.deviceRight = L"pad:battery2";
            cells.center = 7;
            cells.deviceTop = true;
            Frame frame;
            frame.devices = {{L"pad:battery2", L"Pad", 30, true, L"mouse"},
                             {L"pad:battery1", L"Pad", 35, true, L"keyboard"}};
            const auto checkPair = [&] {
                const auto scene = Resolve(cells, frame, colors);
                Require(scene.dual && scene.left.fill == 350 && scene.right.fill == 300,
                    "Automatic left selection must reserve the pinned right battery.");
                Require(scene.top.text == L"\ue765" && scene.center.text == L"35",
                    "Device readout and icon must match the actual first battery.");
            };
            checkPair();
            std::swap(frame.devices[0], frame.devices[1]);
            checkPair();
            cells.device = L"pad:battery1";
            cells.deviceRight.clear();
            checkPair();
        }
        d.device = L"missing";
        auto fallback = Resolve(d, headset, colors);
        Require(fallback.left.fill == 370 && fallback.top.text == L"72", "Disconnected device lost hardware fallback.");
        d.deviceFallback = 2;
        auto hidden = Resolve(d, headset, colors);
        Require(!hidden.outer && hidden.top.text.empty(), "Hidden source left a marker.");
        d.center = 10;
        Require(Resolve(d, sample, colors).center.text.empty(), "Intentionally hidden center should not show a dash.");
        d.center = 3; d.inputStyle = 2;
        auto chinese = Resolve(d, sample, colors);
        sample.latinInput = true;
        Require(Resolve(d, sample, colors).center.text != chinese.center.text, "IME mode did not change the center.");
        d.outer = 0; d.left = Download; d.ranges[Download] = {0, 10000000, 9000000, 9500000};
        sample.values[Download] = 7500000;
        Require(Resolve(d, sample, colors).left.fill == 750, "Wide rate range overflowed.");
        d.leftColor = 0xffee0000;
        auto hc = colors; hc.highContrast = true;
        Require(Resolve(d, sample, hc).left.color == colors.text, "User colors must not override high contrast.");
    }

    void TestMetricIconDemand()
    {
        Dashboard layout;
        auto& d = layout.items.front();
        d.layout = 0;
        d.left = Cpu;
        d.footer = 5;
        const auto resolve = [&] {
            Frame frame;
            frame.values[Cpu] = 37;
            // Mirror SampleFrame's gate so a prefilled fixture cannot mask missing demand.
            if (RequiredSources(layout).devices)
                frame.devices = {{L"mouse", L"Mouse", 80, true, L"mouse"},
                    {L"keyboard", L"Keyboard", 60, true, L"keyboard"}};
            return Resolve(d, frame, Colors(false));
        };

        d.center = 9;
        d.centerMetric = Peripheral;
        d.device = L"keyboard";
        Require(resolve().center.text == L"\ue765", "Center icon alone must sample the selected keyboard.");
        d.center = 1; // Network unavailable in this frame.
        d.fallback = 9;
        Require(resolve().center.text == L"\ue765", "The fallback metric icon also needs device kind.");
        d.center = 10;
        Require(RequiredSources(layout) == Demand{}, "A hidden center must ignore its fallback.");

        d.device.clear();
        d.centerMetric = Cpu;
        d.fallback = 10;
        d.topMetric = Peripheral;
        d.top = 1;
        Require(RequiredSources(layout) == Demand{}, "Automatic top follows the CPU arc, not topMetric.");
        d.top = 2;
        Require(resolve().top.text == L"\ue962", "Top icon alone must sample the first available mouse.");
        d.enabled = false;
        Require(RequiredSources(layout) == Demand{}, "A disabled ring must not request devices.");
        d.enabled = true;
        d.center = 0;
        d.outer = 3;
        Require(RequiredSources(layout) == Demand{}, "A hidden outer ring ignores its hardware marker.");
        d.outer = 1;
        Require(!RequiredSources(layout).devices, "The battery ring replaces the hardware marker.");

        d.outer = 2;
        d.deviceFallback = 1;
        d.topMetric = Volume;
        Require(!RequiredSources(layout).audio, "Hardware fallback needs no volume sample for an icon.");
        d.top = 3;
        Require(RequiredSources(layout).audio, "Hardware fallback still needs the volume value.");
        d.deviceFallback = 2;
        Require(!RequiredSources(layout).audio, "Hidden fallback must ignore the hardware value.");

        d.outer = 0;
        d.center = 9;
        d.top = 2;
        for (int metric : {Volume, Wifi, CpuTemp, Fan, BatteryTemp, Battery, Power})
        {
            d.centerMetric = d.topMetric = metric;
            Require(RequiredSources(layout) == Demand{}, "Static metric icons must not poll their values.");
        }
    }

    void TestNetworkCenter()
    {
        Design design;
        design.center = 1;
        auto sample = ExampleFrame(5);
        const auto palette = Colors(false);
        Require(sample.network == Frame::Wired && sample.values[Wifi] == -1,
            "Ethernet is connected without a wireless signal.");
        auto center = [&] { return Resolve(design, sample, palette).center.text; };
        Require(center() == L"\ue839", "Wired network must not fall through to the missing-value dash.");
        design.wiredWifi = true;
        Require(center() == L"\ue701", "Wired Wi-Fi override did not select its glyph.");
        design.wiredWifi = false;
        sample.network = Frame::Wireless;
        Require(center() == L"\ue701", "An unavailable bar count must not erase Wi-Fi.");
        sample.network = Frame::Connected;
        Require(center() == L"\ue968", "An online unclassified adapter needs the generic network glyph.");
        sample.network = Frame::Sharing;
        Require(center() == L"\ue704", "Confirmed sharing should retain its icon.");
        sample.network = Frame::Offline;
        Require(center() == L"\uf476", "Disconnected should retain its warning.");
        sample.network = Frame::Unknown;
        Require(center() == L"\u2014", "Unavailable telemetry must not invent an online connection.");
        design.fallback = 0;
        Require(center() == L"37", "Unavailable network should honor the user's fallback.");
    }

    void TestRenderAndCache()
    {
        Design d;
        const Palette light = Colors(true);
        const Scene scene = Resolve(d, ExampleFrame(0), light);

        TaskbarStatusRing::Image image;
        Require(!image.Update(0, d, scene, light) && !image.Update(-1, d, scene, light) && !image.Update(513, d, scene, light),
            "Invalid side lengths are rejected.");

        Require(image.Update(48, d, scene, light), "48 pixel ring renders.");
        Require(image.Side() == 48, "Image reports its side.");
        const std::uint32_t* first = image.Pixels();
        Require(first != nullptr, "Pixels are exposed.");

        Require(image.Update(48, d, scene, light) && image.Pixels() == first, "Unchanged input reuses the cached buffer.");

        std::vector<std::uint32_t> snapshot(first, first + 48 * 48);
        const Scene charging = Resolve(d, ExampleFrame(1), light);
        Require(image.Update(48, d, charging, light), "Changed scene re-renders.");
        Require(!std::equal(snapshot.begin(), snapshot.end(), image.Pixels()), "New scene changes the pixels.");
        Require(image.Update(48, d, scene, light), "Original scene re-renders.");
        Require(std::equal(snapshot.begin(), snapshot.end(), image.Pixels()), "Returning scene restores the cached pixels.");

        const int sizes[] = {11, 16, 21, 24, 32, 40, 48, 64, 80, 96, 128};
        for (int side : sizes)
        {
            TaskbarStatusRing::Image sized;
            Require(sized.Update(side, d, scene, light), "Multiple DPI sizes render.");
            int ink = 0;
            const std::uint32_t* pixels = sized.Pixels();
            for (int y = 0; y < side; ++y)
                for (int x = 0; x < side; ++x)
                {
                    const std::uint32_t p = pixels[static_cast<size_t>(y) * side + x];
                    const unsigned alpha = p >> 24;
                    Require((p & 0xffu) <= alpha && ((p >> 8) & 0xffu) <= alpha && ((p >> 16) & 0xffu) <= alpha,
                        "Pixels stay premultiplied.");
                    if (alpha >= 128) ++ink;
                }
            Require(ink > 0, "Each size draws visible content.");
        }

        Palette contrast = light;
        contrast.highContrast = true;
        Require(image.Update(48, d, scene, contrast), "High-contrast palette renders.");
        Require(!std::equal(snapshot.begin(), snapshot.end(), image.Pixels()), "High contrast changes the pixels.");

        for (int shape : {0, 1, 2})
        {
            Design outline = d;
            outline.shape = shape;
            TaskbarStatusRing::Image shaped;
            Require(shaped.Update(48, outline, scene, light), "Each outline shape renders.");
        }

        image.Clear();
        Require(image.Side() == 0, "Clear resets the image.");
    }

    void TestExport(const std::filesystem::path& dir)
    {
        std::filesystem::create_directories(dir);
        const Palette light = Colors(true);
        const Palette dark = Colors(false);
        const Design base;

        std::vector<Tile> samples;
        for (int side : {16, 21, 24, 32, 40, 48, 64, 80, 96, 128})
        {
            Tile t;
            t.side = side;
            t.background = 0xfff4f5f7u;
            t.pixels = RenderPixels(base, ExampleFrame(0), light, side);
            samples.push_back(std::move(t));
        }
        ComposeAndSave(samples, 144, 10, dir / L"ring-samples.png");

        std::vector<Tile> variants;
        auto add = [&](const Design& design, const Frame& frame, Palette palette, bool isLight)
        {
            Tile t;
            t.side = 112;
            t.background = isLight ? 0xfff4f5f7u : 0xff23272eu;
            t.pixels = RenderPixels(design, frame, palette, 112);
            variants.push_back(std::move(t));
        };

        for (int scenario = 0; scenario < 5; ++scenario)
        {
            add(base, ExampleFrame(scenario), light, true);
            add(base, ExampleFrame(scenario), dark, false);
        }
        for (int shape : {0, 1, 2})
        {
            Design outline = base;
            outline.shape = shape;
            add(outline, ExampleFrame(0), light, true);
        }
        for (int layout : {0, 1})
        {
            Design layoutDesign = base;
            layoutDesign.layout = layout;
            add(layoutDesign, ExampleFrame(0), light, true);
        }
        {
            Design threshold = base;
            threshold.colorMode = 1;
            threshold.layout = 0;
            threshold.left = Metric::Cpu;
            threshold.leftColor = 0xff43c97au;
            threshold.warningColor = 0xfff5a524u;
            threshold.criticalColor = 0xffe45454u;
            threshold.ranges[Metric::Cpu] = Range{0, 100, 50, 80};
            Frame low; low.values[Metric::Cpu] = 30;
            Frame warn; warn.values[Metric::Cpu] = 60;
            Frame crit; crit.values[Metric::Cpu] = 90;
            add(threshold, low, light, true);
            add(threshold, warn, light, true);
            add(threshold, crit, light, true);
        }
        {
            Palette hcl = light;
            hcl.highContrast = true;
            Palette hcd = dark;
            hcd.highContrast = true;
            add(base, ExampleFrame(0), hcl, true);
            add(base, ExampleFrame(0), hcd, false);
        }
        ComposeAndSave(variants, 112, 5, dir / L"variants.png");
        variants.clear();
        for (bool isLight : {false, true})
        {
            const auto palette = Colors(isLight);
            Design item;
            add(item, ExampleFrame(0), palette, isLight);
            item.shape = 1; item.outer = 1; item.center = 4; item.footer = 1; item.volumeStyle = 1;
            add(item, ExampleFrame(1), palette, isLight);
            item = Design(); item.outer = 2; item.center = 2; item.audioIcon = 1; item.footer = 1;
            add(item, ExampleFrame(4), palette, isLight);
            item = Design(); item.layout = 0; item.left = Memory; item.center = 1; item.top = 3;
            item.topMetric = Memory; item.footer = 2;
            add(item, ExampleFrame(0), palette, isLight);
            item = Design(); item.shape = 2; item.left = Download; item.right = Upload;
            item.ranges[Download] = item.ranges[Upload] = {0, 2048, 1600, 1800};
            item.center = 3; item.inputStyle = 2; item.footerStyle = 1;
            add(item, ExampleFrame(0), palette, isLight);
            item = Design(); item.outer = 1; item.center = 4; item.onBattery = 4; item.footer = 5;
            add(item, ExampleFrame(2), palette, isLight);
        }
        ComposeAndSave(variants, 136, 6, dir / L"ring-styles.png");
    }
}

int wmain(int argc, wchar_t** argv)
{
    winrt::init_apartment(winrt::apartment_type::single_threaded);
    Gdiplus::GdiplusStartupInput input;
    ULONG_PTR token{};
    if (Gdiplus::GdiplusStartup(&token, &input, nullptr) != Gdiplus::Ok) return 1;
    struct StopGdiPlus { ULONG_PTR token; ~StopGdiPlus() { Gdiplus::GdiplusShutdown(token); } } stop{token};
    try
    {
        TestPlacement();
        TestDefaultsAndColors();
        TestExampleFrames();
        TestFieldSchema();
        TestParseDefaultsAndRoundTrip();
        TestParseInvalid();
        TestResolve();
        TestPeripheralHistory();
        TestForgottenRingAlias();
        TestSourceChanges();
        TestMetricIconDemand();
        TestNetworkCenter();

        const std::filesystem::path output = argc == 2 ? std::filesystem::path(argv[1]) : std::filesystem::path{};
        TestRenderAndCache();
        if (!output.empty()) TestExport(output);

        std::cout << "Taskbar ring layouts, ring config parsing/validation, scene resolution, "
                     "cached premultiplied pixels, thresholds, outlines, DPI and contrast passed.\n";
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << error.what() << "\n";
        return 1;
    }
}
