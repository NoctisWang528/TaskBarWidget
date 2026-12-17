#include "../TrafficMonitor/MonitorReadings.h"
#include <atomic>
#include <cassert>
#include <iostream>
#include <thread>

int main()
{
    MonitorExchange channel;
    MonitorReadings displayed;
    std::wstring core = L"old", disk = L"gone";
    channel.Request({ 500, true, false, true, core, disk });
    auto first = channel.Begin();
    first.core = L"fallback";
    first.disk = L"_Total";
    first.values.cpuUsage = 42;
    first.values.uploadedToday = uint64_t{ 1 } << 42;
    assert(first.requested.Ticks(3) == 6 && first.requested.Ticks(30) == 60);
    assert(!channel.Consume(displayed, core, disk) && displayed.cpuUsage == -1);
    core = L"new";
    channel.Request({ 30000, false, true, false, core, disk });
    channel.Publish(std::move(first));
    assert(channel.Consume(displayed, core, disk) && displayed.cpuUsage == 42);
    assert(displayed.uploadedToday == (uint64_t{ 1 } << 42));
    assert(core == L"new" && disk == L"_Total" && channel.Begin().requested.Ticks(3) == 1);
    assert(!channel.Consume(displayed, core, disk));

    // A consumer skipping older replies must still see one complete generation.
    std::atomic<bool> done{};
    std::thread sampler([&] {
        for (int i = 1; i <= 20000; ++i)
        {
            auto sample = channel.Begin();
            sample.values.cpuUsage = i;
            sample.values.upBytesPerSecond = 10ull * i;
            sample.values.memoryUsage = -i;
            channel.Publish(std::move(sample));
        }
        done = true;
    });
    int previous{};
    const auto check = [&] {
        if (!channel.Consume(displayed, core, disk)) return;
        assert(displayed.cpuUsage > previous && displayed.memoryUsage == -displayed.cpuUsage);
        assert(displayed.upBytesPerSecond == 10ull * displayed.cpuUsage);
        previous = displayed.cpuUsage;
    };
    while (!done) check();
    sampler.join();
    check();
    assert(previous == 20000);
    std::cout << "Monitor exchange passed: one-shot consumption, newer edits and 20000 concurrent publications.\n";
}
