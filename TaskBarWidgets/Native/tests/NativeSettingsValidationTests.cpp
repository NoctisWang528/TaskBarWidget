#include "../TrafficMonitor/NativeSettingsValidation.h"
#include "../TrafficMonitor/NetworkSelection.h"
#include "../TrafficMonitor/DisplayItemSet.h"
#include "../TrafficMonitor/MediaDisplayState.h"
#include "../TrafficMonitor/TrafficHistorySnapshot.h"
#include <cassert>
#include <limits>

void TestTrafficHistory()
{
    using namespace std::chrono;
    struct Record { int year, month, day; uint64_t up_kBytes, down_kBytes; bool mixed; };
    const sys_days today{ year{ 2026 } / 10 / 13 };
    using TrafficHistorySnapshot::Build;
    using TrafficHistorySnapshot::ParseWindow;
    using TrafficHistorySnapshot::Select;
    const std::vector<Record> history{
        {2026, 7, 26, 1, 1, false}, // Before the 12 calendar weeks.
        {2026, 7, 27, 0, 0, false}, // A known zero must survive.
        {2026, 10, 11, 0, 123, true}, // A legacy total, counted once.
        {2026, 10, 12, 10, 20, false},
        {2026, 10, 13, 100, 200, false}, // Live today replaces this record.
        {2026, 10, 14, 10, 20, false}, // Future records are omitted.
        {2026, 9, 31, 10, 20, false} // Invalid dates cannot become calendar cells.
    };
    const Record current{2026, 10, 13, 150, 250, false};
    const auto snapshot = Build(today, history, current);
    assert(snapshot.size() == 5 && snapshot.back().date == today);
    const auto legacy = Select(snapshot, today);
    assert(!legacy.window && legacy.days.size() == 4);
    assert(legacy.days[0].date == sys_days{ year{ 2026 } / 7 / 27 } && legacy.days[0].totalKiB == 0);
    assert(legacy.days[1].totalKiB == 123 && legacy.days[2].totalKiB == 30);
    assert(legacy.days[3].date == today && legacy.days[3].totalKiB == 400);
    const auto explicitTwelve = Select(snapshot, today, ParseWindow(12, 0));
    assert(explicitTwelve.window && explicitTwelve.window->weeks == 12 && explicitTwelve.window->weeksBack == 0);
    assert(explicitTwelve.days.size() == legacy.days.size() && explicitTwelve.oldestDate == sys_days{ year{ 2026 } / 7 / 26 });
    assert(TrafficHistorySnapshot::Total(Record{2026, 10, 11, 999, 123, true}) == 123);
    const sys_days sunday{ year{ 2024 } / 3 / 3 };
    const auto leap = Select(Build(sunday, std::vector<Record>{
        {2023, 12, 10, 1, 1, false}, {2023, 12, 11, 1, 1, false}, {2024, 2, 29, 1, 2, false}
    }, Record{2024, 3, 3, 0, 0, false}), sunday);
    assert(leap.days.size() == 3 && leap.days[0].date == sys_days{ year{ 2023 } / 12 / 11 });
    assert(leap.days[1].totalKiB == 3 && leap.days[2].totalKiB == 0);

    const sys_days january{ year{ 2025 } / 1 / 8 };
    const auto sparse = Build(january, std::vector<Record>{
        {2025, 1, 6, 1, 1, false}, {2025, 1, 5, 1, 2, false}, {2025, 1, 1, 999, 3, true},
        {2024, 12, 30, 2, 1, false}, {2024, 12, 29, 1, 1, false}, {2025, 1, 1, 2, 3, false},
        {2024, 12, 15, 0, 0, false}, {2023, 2, 29, 1, 1, false}, {2022, 257, 1, 1, 1, false},
        {2021, 1, 257, 1, 1, false}, {0, 1, 1, 1, 1, false}
    }, Record{2025, 1, 8, 4, 5, false});
    const auto previous = Select(sparse, january, ParseWindow(1, 1));
    assert(previous.window->weeksBack == 1 && previous.days.size() == 3);
    assert(previous.days.front().date == sys_days{ year{ 2024 } / 12 / 30 });
    assert(previous.days[1].date == sys_days{ year{ 2025 } / 1 / 1 } && previous.days[1].totalKiB == 8);
    assert(previous.days.back().date == sys_days{ year{ 2025 } / 1 / 5 });
    const auto gap = Select(sparse, january, ParseWindow(1, 3));
    assert(gap.days.empty() && gap.window->weeksBack == 3);
    const auto earliest = Select(sparse, january, ParseWindow(2, INT_MAX));
    assert(earliest.window->weeksBack == 3 && earliest.oldestDate == sys_days{ year{ 2024 } / 12 / 15 });
    assert(earliest.days.size() == 1 && earliest.days.front().totalKiB == 0);
    const auto wide = Select(sparse, january, ParseWindow(104, 999));
    assert(wide.window->weeksBack == 0 && wide.days.size() == 7);
    const auto empty = Select({}, january, ParseWindow(66, 10));
    assert(empty.days.empty() && empty.window->weeksBack == 0 && empty.oldestDate == january);
    // Reading a snapshot published before a clock correction must never expose a future day.
    const auto monday = january - days{ 2 };
    const auto rollback = Select(sparse, monday, ParseWindow(1, 0));
    assert(rollback.days.size() == 1 && rollback.days.front().date == monday);
    const auto beforeHistory = Select(sparse, january - weeks{ 8 }, ParseWindow(1, 1));
    assert(beforeHistory.days.empty() && beforeHistory.oldestDate == january - weeks{ 8 });

    const auto rejected = [](double count, double back)
    {
        try { ParseWindow(count, back); }
        catch (const std::invalid_argument&) { return true; }
        return false;
    };
    assert(rejected(0, 0) && rejected(105, 0) && rejected(1.5, 0));
    assert(rejected(1, -1) && rejected(1, 0.5) && rejected(1, INT_MAX + 1.0));
}

void TestDisplayItemPolicy()
{
    // Pinned IDs in saved INIs and in native_<id> settings messages.
    const DisplayItem ids[]{ TDI_UP, TDI_DOWN, TDI_CPU, TDI_MEMORY, TDI_GPU_USAGE, TDI_CPU_TEMP,
        TDI_GPU_TEMP, TDI_HDD_TEMP, TDI_MAIN_BOARD_TEMP, TDI_HDD_USAGE, TDI_TOTAL_SPEED, TDI_CPU_FREQ, TDI_TODAY_TRAFFIC };
    for (int id = 0; id < 13; ++id)
    {
        assert(ids[id] == id);
        DisplayItemSet one{ ids[id] };
        assert(one.ToInt() == (1 << id));
        one.Remove(ids[id]);
        assert(one.IsEmpty());
    }

    for (unsigned int hardware = 0; hardware < 16; ++hardware)
    {
        for (unsigned int power = 0; power < 4; ++power)
        {
            const auto mask = HardwareMonitorMask(hardware, (power & 1) != 0, (power & 2) != 0);
            assert(mask == (hardware | power));
            assert((mask == 0) == (!hardware && !power));
            assert(HardwareMonitorMask(hardware | 0x100, (power & 1) != 0, (power & 2) != 0) == mask);
        }
        DisplayItemSet items;
        items.FromInt(-1);
        items.RemoveUnavailable(hardware);
        // Only bits 5..8 depend on sensors. GPU/disk usage and CPU frequency survive.
#ifdef WITHOUT_TEMPERATURE
        const int expected = 0x1e1f;
#else
        const int expected = 0x1e1f | (hardware << 5);
#endif
        assert(items.ToInt() == expected);
        int previous = -1;
        for (auto item : AllDisplayItems)
        {
            assert(item > previous);
            assert(items.Contains(item) == IsDisplayItemAvailable(item, hardware));
            previous = item;
        }
        items.FromInt(3);
        items.RemoveUnavailable(hardware);
        assert(items.ToInt() == 3);
    }
}

int main()
{
    // The adapter and the counter can expose different descriptions. A canonical
    // selection wins even if an earlier adapter advertises the same legacy label.
    struct Connection { std::string description, description_2; };
    const std::vector<Connection> links{{"wireless-1", "counter-a"}, {"Ethernet", "wireless-1"},
        {"Wi-Fi", "counter-wifi"}, {"duplicate", "counter-wifi"}, {"missing", ""}};
    const auto names = NetworkSelection::Names(links);
    assert((names == std::vector<std::string>{"counter-a", "wireless-1", "counter-wifi"}));
    assert(NetworkSelection::Preferred(links, names[1]) == 1);
    assert(NetworkSelection::Preferred(links, "Wi-Fi") == 2);
    assert(NetworkSelection::Preferred(links, names[2]) == 2);
    assert(NetworkSelection::Preferred(links, "absent") == 0);
    assert(NetworkSelection::Preferred(links, "absent", -1) == -1);
    assert(NetworkSelection::Preferred(links, "", -1) == -1);
    auto reordered = links;
    std::swap(reordered[0], reordered[1]);
    assert(NetworkSelection::Preferred(reordered, names[1], -1) == 0);
    assert(NetworkSelection::Names(std::vector<Connection>{}).empty());
    TestDisplayItemPolicy();
    using namespace NativeSettingsValidation;
    assert(Integer(200, 200, 30000) && Integer(30000, 200, 30000));
    assert(!Integer(199, 200, 30000) && !Integer(30001, 200, 30000));
    assert(!Integer(1000.5, 200, 30000));
    assert(!Integer(std::numeric_limits<double>::quiet_NaN(), 0, 100));
    assert(!Integer(std::numeric_limits<double>::infinity(), 0, 100));
    assert(Integer(-800, -800, 800) && !Integer(-801, -800, 800));
    assert(Color(L"#00aBff") && Color(L"#000000") && Color(L"#FFFFFF"));
    assert(!Color(L"#fff") && !Color(L"000000") && !Color(L"#ffgg00") && !Color(L"#ffffff00"));
    assert(Unexpired(1700000012000.0, 1700000000000LL));
    assert(!Unexpired(1700000000000.0, 1700000000000LL));
    assert(!Unexpired(1699999999999.0, 1700000000000LL));
    assert(!Unexpired(std::numeric_limits<double>::quiet_NaN(), 1700000000000LL));
    TestMediaDisplayState();
    TestTrafficHistory();
}
