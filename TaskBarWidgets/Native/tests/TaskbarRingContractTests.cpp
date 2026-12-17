#include "../TrafficMonitor/TaskbarRingSettings.h"
#include "../TrafficMonitor/TaskbarRingSources.h"
#include "../TrafficMonitor/TaskbarRingSignals.h"
#include "../TrafficMonitor/TaskbarRingStrip.h"
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <cassert>
#include <iostream>

using namespace TaskbarStatusRing;

int wmain()
{
    winrt::init_apartment(winrt::apartment_type::single_threaded);
    Settings saved;
    assert(saved.Json().empty() && saved.Layout().items.size() == 1);
    assert(RequiredSources(saved.Layout()) == Demand{});
    Dashboard glyphs;
    auto& glyph = glyphs.items[0];
    glyph.center = 9; glyph.centerMetric = Fan; glyph.top = 2; glyph.topMetric = Wifi;
    assert(RequiredSources(glyphs) == Demand{});
    // A lower-cost virtual default route cannot mask the actual Ethernet link.
    NetworkPath route;
    route.Consider(53, 10, false, true, 0, 0);
    route.Consider(6, 11, false, true, 0, 0);
    route.Consider(71, 12, true, false, 0, 5);
    assert(route.medium == Frame::Unknown);
    route.Consider(6, 13, true, true, 0, 25);
    route.Consider(71, 12, true, true, 20, 10);
    route.Consider(6, 13, true, true, 256, 25);
    assert(route.medium == Frame::Wired && route.index == 13 && route.cost == 25);
    route.Consider(71, 12, true, true, 0, 10);
    assert(route.medium == Frame::Wireless && route.index == 12);
    route.Consider(6, 13, true, true, UINT32_MAX, 15);
    assert(route.index == 12);
    assert(NetworkPath::Medium(117) == Frame::Wired && NetworkPath::Medium(243) == Frame::Hotspot);
    SignalReader reader;
    const auto noSignals = reader.Read({}, 0);
    assert(noSignals.volume == -1 && noSignals.wifi == -1 && noSignals.network == Frame::Unknown);
    assert(saved.Assign(LR"({"v":1,"spacing":3,"items":[{"name":"[task_bar]","size":50},{"enabled":false,"center":2},{"left":17,"right":18,"center":1,"footer":1}]})"));
    const auto previous = saved;
    const auto demand = RequiredSources(saved.Layout());
    assert(demand.network && demand.audio && demand.fan && demand.batteryTemperature && !demand.devices && !demand.power);
    assert(demand.hardware == (BatteryHardware | HI_MBD));
    const auto ini = saved.IniValue();
    assert(ini.find(L"[task_bar]") == std::wstring::npos);
    assert(saved.Assign(ini) && saved.Layout() == previous.Layout());
    assert(!saved.Assign(LR"({"v":1,"items":[{"size":1}]})"));
    assert(!saved.Assign(L"{\r\n}"));
    assert(saved.Layout() == previous.Layout());

    Strip strip;
    strip.Arrange(saved.Layout(), true, 32, 3);
    assert(strip.slots.size() == 2 && strip.width == 51 && strip.height == 32);
    assert(strip.Hit(0, 0) == -1 && strip.Hit(0, 8) == 0 && strip.Hit(15, 23) == 0 && strip.Hit(15, 24) == -1);
    assert(strip.Hit(18, 16) == -1 && strip.Hit(19, 0) == 2 && strip.Hit(50, 31) == 2 && strip.Hit(51, 31) == -1);
    strip.Arrange(saved.Layout(), false, 32, 3);
    assert(strip.height == 51 && strip.width == 32 && strip.Hit(8, 0) == 0 && strip.Hit(0, 19) == 2);
    assert(saved.Assign(LR"({"v":1,"items":[{"outer":2,"deviceFallback":0,"center":3}]})"));
    const auto device = RequiredSources(saved.Layout());
    assert(device.devices && device.power && device.input && !device.network && !device.audio);
    assert(previous.Layout().items.size() == 3);

    const auto schema = winrt::Windows::Data::Json::JsonObject::Parse(FieldSchema());
    assert(schema.GetNamedArray(L"metrics").Size() == MetricCount);
    assert(schema.GetNamedArray(L"ranges").Size() == MetricCount);
    assert(schema.GetNamedObject(L"fields").GetNamedObject(L"left").GetNamedArray(L"options").Size() == MetricCount);
    std::cout << "Ring settings round-trip, inactive sources, device demand and multi-ring hit tests passed.\n";
}
