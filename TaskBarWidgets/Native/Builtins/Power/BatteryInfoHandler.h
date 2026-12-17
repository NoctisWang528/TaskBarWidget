#pragma once
#include "pch.h"
#include "../BatteryReadings.h"
#include <memory>
#include <mutex>

// The monitor thread owns the device. The taskbar reads a complete sample
// without waiting for SetupAPI enumeration or driver calls.
class BatteryInfoHandler
{
public:
    bool Refresh(const SYSTEM_POWER_STATUS& status);
    BatteryReadings::Sample Snapshot() const;

private:
    bool OpenSystemBattery();
    bool ReadDetails(BATTERY_STATUS& detail);

    std::unique_ptr<void, decltype(&CloseHandle)> battery{ nullptr, CloseHandle };
    BATTERY_WAIT_STATUS request{};
    bool relative{};
    mutable std::mutex sampleMutex;
    BatteryReadings::Sample sample;
};
