#include "../TrafficMonitor/NetworkCounters.h"
#include "../TrafficMonitor/MonitorReadings.h"
#include <cassert>
#include <iostream>

using namespace NetworkSelection;

struct Adapter
{
    int index;
    unsigned interfaceIndex;
    std::string description_2;
};

static MIB_IFROW Row(DWORD id, const char* name, DWORD received, DWORD sent)
{
    MIB_IFROW row{};
    row.dwIndex = id;
    row.dwDescrLen = static_cast<DWORD>(strlen(name));
    memcpy(row.bDescr, name, row.dwDescrLen);
    row.dwInOctets = received;
    row.dwOutOctets = sent;
    return row;
}

int main()
{
    NetworkTable table;
    const auto load = [&](std::initializer_list<MIB_IFROW> rows) {
        return table.Read([&](MIB_IFTABLE* value, ULONG* bytes, BOOL) -> ULONG {
            const auto needed = static_cast<ULONG>(offsetof(MIB_IFTABLE, table) + rows.size() * sizeof(MIB_IFROW));
            const auto supplied = *bytes;
            *bytes = needed;
            if (supplied < needed) return ERROR_INSUFFICIENT_BUFFER;
            value->dwNumEntries = static_cast<DWORD>(rows.size());
            std::copy(rows.begin(), rows.end(), value->table);
            return NO_ERROR;
        });
    };
    const std::vector<Adapter> adapters{ { 0, 41, "wired" }, { 1, 85, "radio" } };
    const auto wired = Select(adapters, 2, 0, false, true);
    const auto radio = Select(adapters, 2, 1, false, false);
    const auto both = Select(adapters, 2, 0, true, false);
    NetworkCounters counters;
    assert(load({Row(41, "wired", 500, 600), Row(85, "radio", 4000, 8000)}));
    assert(table.Slot(41, "localized adapter") == 0 && table.Slot(85, "wired") == 1);
    assert(table.Slot(0, "radio") == 1 && table.Slot(99, "radio") == -1 && table.Slot(0, "radi") == -1);
    auto repeated = adapters;
    repeated.push_back(adapters.front());
    assert(Select(repeated, 2, 0, true, false)->sources.size() == 2);
    assert(counters.Measure(table, wired, 1000, 3).downloaded == 0);
    assert(load({Row(85, "radio", 8000, 12000), Row(41, "wired", 700, 900)}));
    const auto moved = counters.Measure(table, wired, 2000, 3);
    assert(moved.downloaded == 200 && moved.uploaded == 300 && moved.elapsedMs == 1000);
    assert(!table.Read([](auto*, auto*, BOOL) { return ERROR_GEN_FAILURE; }));
    assert(table.Rows().empty() && !table.Find(0, 41, "wired"));
    assert(load({Row(41, "wired", 750, 910), Row(85, "radio", 9000, 15000)}));
    const auto recovered = counters.Measure(table, wired, 4000, 3);
    assert(recovered.downloaded == 50 && recovered.uploaded == 10 && recovered.elapsedMs == 2000);
    assert(counters.Measure(table, radio, 5000, 3).uploaded == 0);
    assert(counters.Measure(table, both, 6000, 3).downloaded == 0);
    assert(load({Row(41, "wired", 950, 950), Row(85, "radio", 9800, 16000)}));
    const auto combined = counters.Measure(table, both, 7000, 3);
    assert(combined.downloaded == 1000 && combined.uploaded == 1040);
    assert(load({Row(41, "other", 95000, 95550), Row(85, "radio", 9900, 17000)}));
    const auto changed = counters.Measure(table, both, 8000, 3);
    assert(changed.action == Action::Reload && !changed.uploaded && !changed.downloaded);
    assert(load({Row(41, "wired", 100, 100)}));
    assert(counters.Measure(table, wired, 9000, 3).action == Action::Reload);
    assert(load({Row(41, "wired", 100, 100), Row(85, "radio", 100, 100)}));
    assert(counters.Measure(table, wired, 10000, 3).action == Action::None);
    assert(counters.Measure(table, wired, 11000, 3).action == Action::Reselect);
    assert(load({Row(41, "wired", 1, 1), Row(85, "radio", 130, 170)}));
    const auto reset = counters.Measure(table, wired, 12000, 3);
    assert(!reset.downloaded && !reset.uploaded);
    const auto empty = Select(std::vector<Adapter>{}, 2, 0, false, false);
    assert(counters.Measure(table, empty, 13000, 2).action == Action::None);
    assert(counters.Measure(table, empty, 14000, 2).action == Action::Reload);
    assert(load({}) && !table.Find(0, 41, "wired"));
    assert(!table.Read([](MIB_IFTABLE* data, auto*, BOOL) {
        data->dwNumEntries = MAXDWORD;
        return NO_ERROR;
    }));

    MonitorExchange exchange;
    MonitorInputs requested;
    requested.network = wired;
    exchange.Request(requested);
    auto pending = exchange.Begin();
    pending.networkAction = Action::Reselect;
    pending.values.upBytesPerSecond = 12;
    exchange.Publish(std::move(pending));
    MonitorReadings displayed;
    std::wstring core, disk;
    assert(exchange.Consume(displayed, core, disk, radio) == Action::None && displayed.upBytesPerSecond == 0);
    std::cout << "Network counter replay passed: growth, reorder, selection, reset, stale action and read failure.\n";
}
