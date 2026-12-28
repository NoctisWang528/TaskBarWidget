// Offscreen alias/layout fixture. Define PERIPHERAL_ALIAS_CARD_TEST_MAIN
// for a standalone runner linked with the native card objects/libraries.
#include "CardPch.h"
#include "CardDraw.h"
#include "CardProtocol.h"
#include <iostream>
#include <iterator>
#include <stdexcept>

namespace
{
    void RequireAliasCard(bool value, const char* message)
    { if (!value) throw std::runtime_error(message); }

    void CheckPeripheralIcons(Cards::Graphics& graphics, ID2D1DeviceContext* context, ID2D1Bitmap1* target, ID2D1Bitmap1* readback)
    {
        // Reuse the 1x fixture surface. Check silhouettes without depending on
        // the exact antialiasing of a particular Direct2D rasterizer.
        const wchar_t* kinds[] = {L"mouse", L"keyboard", L"headset", L"earbuds", L"gamepad", L"pen",
            L"speaker", L"touchpad", L"remote", L"watch", L"tablet", L"microphone", L"unknown"};
        context->SetTarget(target); context->BeginDraw();
        Cards::DrawScope::Configure(context, 1, {});
        context->Clear(D2D1::ColorF(0, 0.f));
        for (UINT i = 0; i < std::size(kinds); ++i)
            Cards::DrawPeripheralIcon(graphics, context, kinds[i], {1, 1, 1, 1}, 2 + i * 28.f, 2, 24);
        winrt::check_hresult(context->EndDraw()); context->SetTarget(nullptr);
        winrt::check_hresult(readback->CopyFromBitmap(nullptr, target, nullptr));
        D2D1_MAPPED_RECT pixels{};
        winrt::check_hresult(readback->Map(D2D1_MAP_OPTIONS_READ, &pixels));
        std::vector<std::string> masks(std::size(kinds));
        for (UINT i = 0; i < masks.size(); ++i)
            for (UINT y = 0; y < 28; ++y)
                for (UINT x = 0; x < 28; ++x)
                    masks[i] += pixels.bits[y * pixels.pitch + (i * 28 + x) * 4 + 3] >= 128 ? '#' : ' ';
        winrt::check_hresult(readback->Unmap());
        for (const auto& mask : masks)
            RequireAliasCard(std::count(mask.begin(), mask.end(), '#') > 32 &&
                std::count(masks.begin(), masks.end(), mask) == 1, "distinct nonempty peripheral artwork");
    }
}

void TestPeripheralAliasesAndLayout(Cards::Graphics& graphics)
{
    using namespace Cards;
    RequireAliasCard(PeripheralBrandFrom(L"AirPods", L"apple-ble-proximity", L"beats") == PeripheralBrand::Unknown &&
        PeripheralBrandFrom(L"Powerbeats3", L"apple-ble-proximity", L"apple") == PeripheralBrand::Unknown &&
        PeripheralBrandFrom(L"AirPods", L"hidpp20", L"unknown") == PeripheralBrand::Unknown &&
        PeripheralBrandFrom(L"ROG", L"hidpp20", L"razer") == PeripheralBrand::Razer &&
        PeripheralBrandFrom(L"Renamed", L"apple-ble-proximity", L"apple") == PeripheralBrand::Apple,
        "explicit brand codes take precedence and Beats has no Apple mark");
    RequireAliasCard(PeripheralBrandFrom(L"Frog Logi2 SuperAirPods", L"razer-probe") == PeripheralBrand::Unknown &&
        PeripheralBrandFrom(L"ROG_Ace", L"") == PeripheralBrand::Rog &&
        PeripheralBrandFrom(L"AirPods Pro", L"") == PeripheralBrand::Apple &&
        PeripheralBrandFrom(L"Beats Studio", L"apple-ble-proximity") == PeripheralBrand::Unknown,
        "legacy brand hints respect device name boundaries and shared sources");
    PeripheralBatteryState icons;
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(icons, LR"({"version":2,"revision":1,"aliases":{},"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","kind":"mouse","name":"Pad","canRead":true,"showInCard":true}]})") &&
        icons.Visible() && icons.devices[0].kind == L"mouse", "legacy device uses detected icon");
    auto detected = icons;
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(icons, LR"({"version":2,"revision":2,"aliases":{},"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","kind":"mouse","iconKind":"gamepad","name":"Pad","canRead":true,"showInCard":true}]})") &&
        icons.devices[0].kind == L"gamepad" && !icons.SameAppearance(detected), "changed icon invalidates visible card");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(icons, LR"({"version":2,"revision":3,"aliases":{},"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","kind":"mouse","iconKind":"obsolete","name":"Pad","canRead":true,"showInCard":true}]})") &&
        icons.SameAppearance(detected), "unrecognized icon falls back to detected kind");

    PeripheralBatteryState state;
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":1,"revision":1,
        "devices":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Old mouse","canRead":true,"showInCard":true}]})"), "v1 compatibility");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":2,
        "aliases":{"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
        "devices":[{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"Mouse","canRead":true,"showInCard":true}]})"), "v2 aliases");
    RequireAliasCard(state.devices.size() == 1 && state.aliases.size() == 1, "one canonical card device");
    RequireAliasCard(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":3,
        "aliases":{"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"devices":[]})") &&
        state.revision == 2 && state.devices.size() == 1, "card rejects historical alias cycles atomically");
    RequireAliasCard(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":3,
        "aliases":{"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa":"cccccccccccccccccccccccccccccccc"},"devices":[]})"), "card rejects alias conflicts");
    RequireAliasCard(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":3,
        "aliases":{},"devices":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]})"), "canonical device conflicts");
    RequireAliasCard(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":3,"revision":3,"devices":[]})"), "unknown version");
    RequireAliasCard(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":3,
        "forgottenIds":["bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","bad"],"aliases":{},"devices":[]})") &&
        state.revision == 2 && state.aliases.size() == 1, "invalid forget list leaves card state intact");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":3,
        "forgottenIds":["bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"],"aliases":{},
        "devices":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},{"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]})") &&
        state.aliases.empty() && state.devices.size() == 2, "forgotten target releases the old card identity");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":4,
        "aliases":{"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},"devices":[]})") &&
        Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":5,
        "forgottenIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],
        "aliases":{"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa":"cccccccccccccccccccccccccccccccc"},
        "devices":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","showInCard":true,"canRead":true}]})") &&
        state.devices.size() == 1 && state.devices.front().id == L"cccccccccccccccccccccccccccccccc" &&
        state.devices.front().showInCard, "newly proven card alias and selection survive forgetting");

    Snapshot opening;
    auto& battery = opening.peripheralBattery;
    opening.config.enabled[L"peripheralBattery"] = true;
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(battery, LR"({"version":2,"revision":1,
        "aliases":{},"mode":"detailed","hideDisconnected":true,"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Cached","showInCard":true,"canRead":false,
         "compatibility":"implemented","state":"unavailable","stale":true,"batteries":[{"percentage":0}]},
        {"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"Offline","showInCard":true,"state":"disconnected",
         "batteries":[{"percentage":71}]},
        {"id":"cccccccccccccccccccccccccccccccc","name":"Opt out","showInCard":false,"canRead":true}]})") &&
        opening.CanDisplay(Kind::PeripheralBattery) && battery.Selected().size() == 1 &&
        battery.Selected().front()->batteries.front().percentage == 0, "first layout keeps cached zero, excludes offline and opt-out");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(battery, LR"({"version":2,"revision":2,
        "aliases":{},"mode":"detailed","hideDisconnected":true,"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Cached","showInCard":true,"state":"disconnected",
         "stale":true,"batteries":[{"percentage":0}]}]})") && !opening.CanDisplay(Kind::PeripheralBattery),
        "confirmed disconnect retires the card when the last selected device leaves");
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(battery, LR"({"version":2,"revision":3,
        "aliases":{},"devices":[{"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Cached",
        "showInCard":true,"canRead":true,"state":"online","batteries":[]}]})") &&
        opening.CanDisplay(Kind::PeripheralBattery), "first live read may still be pending");
    opening.config.enabled[L"peripheralBattery"] = false;
    RequireAliasCard(!opening.CanDisplay(Kind::PeripheralBattery), "pending readings cannot override card opt-out");

    PeripheralBatteryState offline;
    RequireAliasCard(Protocol::ApplyPeripheralBatteryReply(offline, LR"({"version":2,"revision":1,"aliases":{},"devices":[
        {"id":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","state":"online","isHistory":true,"showInCard":true,"batteries":[{"percentage":90,"charging":true}]},
        {"id":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","state":"disconnected","showInCard":true,"batteries":[{"percentage":0,"charging":true}]},
        {"id":"cccccccccccccccccccccccccccccccc","state":"sleeping","showInCard":true,"batteries":[{"levelText":"Low","charging":false}]},
        {"id":"dddddddddddddddddddddddddddddddd","state":"unavailable","showInCard":true,"batteries":[{"percentage":50,"charging":true}]},
        {"id":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","state":"online","stale":true,"showInCard":true,"batteries":[{"percentage":60,"charging":true}]}
    ]})"), "parse cached readings");
    RequireAliasCard(offline.devices.front().isHistory && offline.Selected().size() == 4 &&
        offline.Selected().front()->batteries.front().percentage == 0, "history stays out of cards even with hiding disabled");
    for (const auto& device : offline.devices)
        RequireAliasCard(!device.batteries.front().charging.has_value(), "cached charging must not survive parsing");
    offline.hideDisconnected = true;
    RequireAliasCard(offline.Selected().size() == 3 && offline.Selected().front()->state == L"sleeping",
        "only disconnected devices follow the card hide setting");
    offline.devices.resize(1);
    RequireAliasCard(!offline.Visible(), "history alone cannot open a card");

    Snapshot snapshot;
    const std::optional<int> readings[] = {1, 0, std::nullopt, 100, 99};
    for (int i = 0; i < 5; ++i)
    {
        PeripheralDevice device;
        device.id = std::wstring(32, wchar_t(L'a' + i)); device.name = L"Fixture mouse";
        device.canRead = device.showInCard = true; device.kind = L"mouse"; device.state = L"online";
        device.updatedAt = L"2026-10-20T12:00:00Z";
        device.batteries.push_back({L"main", readings[i], L"", false, false});
        if (i == 4)
        {
            device.state = L"disconnected";
            device.stale = true;
            device.canRead = false;
        }
        snapshot.peripheralBattery.devices.push_back(device);
    }
    for (const auto* mode : {L"compact", L"detailed"})
    for (bool highContrast : {false, true})
    for (bool dark : {false, true})
    for (float scale : {1.f, 1.5f, 2.f})
    {
        snapshot.peripheralBattery.mode = mode;
        for (int page = 0; page < snapshot.peripheralBattery.PageCount(); ++page)
        {
            CardEnvironment environment;
            environment.graphics = &graphics; environment.highContrast = highContrast; environment.dark = dark;
            environment.reducedMotion = true;
            const float height = Paint::MeasureHeight(Kind::PeripheralBattery, snapshot, environment, 384, page);
            const auto size = D2D1::SizeU(UINT(std::ceil(384 * scale)), UINT(std::ceil(height * scale)));
            Microsoft::WRL::ComPtr<ID2D1Device> device;
            graphics.ResourceContext()->GetDevice(device.GetAddressOf());
            Microsoft::WRL::ComPtr<ID2D1DeviceContext> context;
            winrt::check_hresult(device->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, context.GetAddressOf()));
            Microsoft::WRL::ComPtr<ID2D1Bitmap1> target, readback;
            const auto format = D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED);
            winrt::check_hresult(context->CreateBitmap(size, nullptr, 0,
                D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_TARGET, format, 96, 96), target.GetAddressOf()));
            winrt::check_hresult(context->CreateBitmap(size, nullptr, 0, D2D1::BitmapProperties1(
                D2D1_BITMAP_OPTIONS_CPU_READ | D2D1_BITMAP_OPTIONS_CANNOT_DRAW, format, 96, 96), readback.GetAddressOf()));
            context->SetTarget(target.Get()); context->BeginDraw();
            DrawScope::Configure(context.Get(), scale, {});
            context->Clear(D2D1::ColorF(0, 0.f));
            Layout::Table regions;
            Paint::Interaction interaction; interaction.focused = 601;
            Paint::PeripheralBattery(context.Get(), snapshot, environment, regions, 384, height, interaction, page);
            winrt::check_hresult(context->EndDraw()); context->SetTarget(nullptr);
            RequireAliasCard(!regions.Find(604), "removed attribution has no input or accessibility region");
            const int visible = std::min(snapshot.peripheralBattery.PageSize(), 5 - page * snapshot.peripheralBattery.PageSize());
            RequireAliasCard(height == (snapshot.peripheralBattery.mode == L"compact" ? 200.f : 100.f + visible * 50) &&
                regions.All().size() == size_t(4 + visible), "natural card height and active region count");
            RequireAliasCard(regions.Find(602)->bounds.bottom == height - Layout::Padding,
                "paging ends at the natural bottom inset");
            const auto* focus = regions.NextFocus(nullptr, 1);
            bool reachable = false;
            for (int i = 0; focus && i < 10; ++i)
            { reachable |= focus->id == 601; focus = regions.NextFocus(focus, 1); }
            RequireAliasCard(reachable && regions.Hit({354, 26})->id == 601,
                "refresh remains reachable by keyboard and hit testing");
            for (const auto& region : regions.All())
                if (region.action == L"peripheralReading") RequireAliasCard(
                    region.bounds.bottom <= Layout::PagingTop(height), "readings cannot overlap paging");
            winrt::check_hresult(readback->CopyFromBitmap(nullptr, target.Get(), nullptr));
            D2D1_MAPPED_RECT pixels{};
            winrt::check_hresult(readback->Map(D2D1_MAP_OPTIONS_READ, &pixels));
            size_t painted = 0;
            for (UINT y = UINT(Layout::PagingTop(height) * scale); y < UINT((height - Layout::Padding) * scale); ++y)
                for (UINT x = UINT(16 * scale); x < UINT(368 * scale); ++x)
                    painted += pixels.bits[y * pixels.pitch + x * 4 + 3] != 0;
            // With a transparent clear the track is translucent and progress is opaque in every theme.
            // Sample immediately before/after noon and opposite the start, away from the device glyph.
            struct RingAlpha { BYTE before, after, bottom; };
            RingAlpha rings[3]{};
            const bool compact = snapshot.peripheralBattery.mode == L"compact";
            if (compact)
            {
                for (int item = 0; item < visible; ++item)
                {
                    const auto& tile = regions.Find(610 + item)->bounds;
                    const UINT x = UINT((tile.left + tile.right) * .5f * scale);
                    const UINT top = UINT((tile.top + 2) * scale), bottom = UINT((tile.top + 46) * scale);
                    const auto alpha = [&](UINT px, UINT py) { return pixels.bits[py * pixels.pitch + px * 4 + 3]; };
                    rings[item] = {alpha(x - 1, top), alpha(x, top), alpha(x, bottom)};
                }
            }
            winrt::check_hresult(readback->Unmap());
            RequireAliasCard(painted > 10, "paging paints at the natural height in light/dark/high contrast at every DPI");
            if (!page && !dark && !highContrast && scale == 1.f)
            {
                if (compact) CheckPeripheralIcons(graphics, context.Get(), target.Get(), readback.Get());
                auto parts = snapshot;
                auto& devices = parts.peripheralBattery.devices;
                devices[0].kind = L"earbuds";
                devices[0].batteries = {{L"left", 0, L"", false, false}, {L"right", 100, L"", true, true},
                    {L"case", std::nullopt, L"", true, std::nullopt}};
                devices[1].batteries = {{L"right", std::nullopt, L"", false, true}};
                devices[2].batteries.clear();
                Layout::Table readingsTable;
                context->SetTarget(target.Get()); context->BeginDraw();
                context->Clear(D2D1::ColorF(0, 0.f));
                Paint::PeripheralBattery(context.Get(), parts, environment, readingsTable, 384, height, interaction, 0);
                winrt::check_hresult(context->EndDraw()); context->SetTarget(nullptr);
                const auto& ears = readingsTable.Find(610)->name;
                RequireAliasCard(ears.find(L"左 0%, 未充电") != std::wstring::npos &&
                    ears.find(L"右 ≈100%, 充电中") != std::wstring::npos &&
                    ears.find(L"盒 —, 充电状态未知") != std::wstring::npos,
                    "each part retains its own value, estimate and charging state");
                RequireAliasCard(readingsTable.Find(611)->name.find(L"右 —, 充电中") != std::wstring::npos &&
                    readingsTable.Find(612)->name.find(L"—, 充电状态未知") != std::wstring::npos,
                    "a lone charging ear and a pending first read remain distinct");
            }
            if (!compact) continue;
            // Endpoints can partially cover the adjacent pixel. Require the gap/mark to
            // differ from the ink on the other side of noon on both D3D rasterizers.
            const auto gap = [](const RingAlpha& r) { return r.before > 0 && r.after > r.before + 40; };
            const auto track = [](BYTE alpha) { return alpha > 0 && alpha < 128; };
            if (page == 0)
            {
                RequireAliasCard(gap(rings[0]) && rings[0].after > 128 && track(rings[0].bottom),
                    "one percent starts clockwise at noon without rounding down to zero");
                for (int item : {1, 2})
                    RequireAliasCard(track(rings[item].before) && track(rings[item].after) && track(rings[item].bottom),
                        "zero and unknown have an empty track");
                RequireAliasCard(regions.Find(611)->name.find(L"0%") != std::wstring::npos &&
                    regions.Find(612)->name.find(L"%") == std::wstring::npos &&
                    regions.Find(612)->name.find(L"—") != std::wstring::npos, "zero and unknown stay distinct");
            }
            else
            {
                RequireAliasCard(rings[0].before > 128 && rings[0].after > 128 && rings[0].bottom > 128,
                    "full battery closes the ring at noon");
                const auto& cached = regions.Find(611)->name;
                RequireAliasCard(gap(rings[1]) && rings[1].after > 128 && rings[1].bottom > 128 &&
                    cached.find(L"99%") != std::wstring::npos && cached.find(L"已断开") != std::wstring::npos &&
                    cached.find(L"保留上次读数") != std::wstring::npos,
                    "visible disconnected device keeps its last reading and the one percent gap");
            }
        }
    }
    std::cout << "Peripheral card v1/v2 alias validation and natural layout/paging/keyboard regions passed.\n";
}

#ifdef PERIPHERAL_ALIAS_CARD_TEST_MAIN
int main()
{
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        {
            Cards::Graphics graphics;
            RequireAliasCard(graphics.Initialize(), "graphics initialization");
            TestPeripheralAliasesAndLayout(graphics);
        }
        winrt::uninit_apartment();
        return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
    catch (const winrt::hresult_error& error) { std::wcerr << error.message().c_str() << '\n'; return 1; }
}
#endif
