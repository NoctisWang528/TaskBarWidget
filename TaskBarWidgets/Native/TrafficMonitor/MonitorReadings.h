#pragma once

#include "NetworkSelection.h"
#include "TaskbarRingSources.h"
#include "TaskbarRingSignals.h"
#include <algorithm>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <utility>

// The window thread owns the displayed frame. The sampler publishes all
// readings together, including the exact daily bytes used by history.
struct MonitorReadings
{
    uint64_t downBytesPerSecond{}, upBytesPerSecond{}, uploadedToday{}, downloadedToday{};
    int cpuUsage{ -1 }, memoryUsage{ -1 }, gpuUsage{ -1 }, diskUsage{ -1 };
    int usedMemoryKiB{}, totalMemoryKiB{};
    float cpuTemperature{ -1 }, gpuTemperature{ -1 }, diskTemperature{ -1 }, boardTemperature{ -1 };
    float cpuFrequency{ -1 }, fanRpm{ -1 }, batteryTemperature{ -1 };
    TaskbarStatusRing::Signals ringSignals;
};

struct MonitorInputs
{
    int intervalMs{ 1000 };
    bool cpuTime{}, gpuSensor{}, diskSensor{};
    std::wstring core, disk;
    std::shared_ptr<const NetworkSelection::Plan> network;
    TaskbarStatusRing::Demand ring;

    unsigned int Ticks(int seconds) const
    {
        return (std::max)(1, seconds * 1000 / (std::max)(1, intervalMs));
    }
};

class MonitorExchange
{
public:
    struct Sample
    {
        MonitorInputs requested;
        std::wstring core = requested.core, disk = requested.disk;
        MonitorReadings values;
        NetworkSelection::Action networkAction{};
    };

    void Request(MonitorInputs input)
    {
        std::lock_guard lock(mutex);
        requested = std::move(input);
    }

    Sample Begin() const
    {
        std::lock_guard lock(mutex);
        return { requested };
    }

    void Publish(Sample sample)
    {
        std::lock_guard lock(mutex);
        latest = std::move(sample);
    }

    // Notifications can queue behind the UI. Consume the latest complete frame
    // once. Sensor fallback must never replace a newer user selection.
    std::optional<NetworkSelection::Action> Consume(MonitorReadings& displayed, std::wstring& core,
        std::wstring& disk, const std::shared_ptr<const NetworkSelection::Plan>& network = {})
    {
        std::lock_guard lock(mutex);
        if (!latest) return std::nullopt;
        const auto current = network == latest->requested.network;
        const auto action = current ? latest->networkAction : NetworkSelection::Action::None;
        displayed = latest->values;
        if (!current) displayed.downBytesPerSecond = displayed.upBytesPerSecond = 0;
        if (core == latest->requested.core) core = std::move(latest->core);
        if (disk == latest->requested.disk) disk = std::move(latest->disk);
        latest.reset();
        return action;
    }

private:
    mutable std::mutex mutex;
    MonitorInputs requested;
    std::optional<Sample> latest;
};
