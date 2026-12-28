#pragma once
#include "MonitorReadings.h"
#include "TaskbarStatusRing.h"
#include "../Builtins/Peripherals/PeripheralTaskbar.h"
#include "../Builtins/BatteryReadings.h"
#include <cmath>

namespace TaskbarStatusRing
{
    // Keep the saved ID until the incoming snapshot's alias changes are applied.
    inline std::wstring PinnedId(const std::wstring& key)
    {
        const auto id = key.substr(0, key.find(L':'));
        return PeripheralTaskbar::ValidId(id) ? id : std::wstring{};
    }

    // Resolve retired identities at the point of use, retaining an ear/case
    // suffix. The saved selection is never rewritten by a sampling tick.
    inline Scene ResolveLive(const Design& design, const Frame& frame, Palette palette)
    {
        const auto& aliases = PeripheralTaskbar::Provider::Instance().Aliases();
        if (aliases.empty() || (design.device.empty() && design.deviceRight.empty()))
            return Resolve(design, frame, palette);
        const auto canonical = [&](const std::wstring& id) {
            const auto found = aliases.find(id.substr(0, 32));
            return found == aliases.end() ? id : found->second + id.substr(32);
        };
        auto left = canonical(design.device), right = canonical(design.deviceRight);
        if (left == design.device && right == design.deviceRight) return Resolve(design, frame, palette);
        auto current = design;
        current.device = std::move(left);
        current.deviceRight = std::move(right);
        return Resolve(current, frame, palette);
    }

    // A composite headset contributes separate left/right/charging-case readings.
    // Never average them or reuse an old percentage after a disconnect.
    inline std::vector<Device> Devices()
    {
        std::vector<Device> devices;
        for (const auto* item : PeripheralTaskbar::Provider::Instance().OrderedItems())
        {
            const auto& raw = item->Current();
            const auto id = PeripheralTaskbar::DeviceId(item->GetItemId());
            // An arc cannot label a last reading. Keep the configured disconnect
            // fallback for pinned sources and skip cached values in automatic mode.
            const bool live = PeripheralTaskbar::IsLive(raw);
            if (raw.batteries.empty()) devices.push_back({id, raw.name, -1, live, raw.kind});
            for (const auto& cell : raw.batteries)
            {
                const bool multiple = cell.role != L"main" && cell.role != L"primary" && !cell.role.empty();
                const int percent = cell.percentage.value_or(-1);
                devices.push_back({multiple ? id + L":" + cell.role : id, raw.name,
                    live && percent >= 0 && percent <= 100 ? percent : -1, live, raw.kind});
            }
        }
        return devices;
    }

    inline Frame SampleFrame(const MonitorReadings& data, const Demand& want)
    {
        Frame frame;
        auto& values = frame.values;
        const auto measured = [](float v) {
            return std::isfinite(v) && v >= 0 && v < 10000000 ? static_cast<int>(std::lround(v)) : -1;
        };
        values[Cpu] = data.cpuUsage;
        values[Gpu] = data.gpuUsage;
        values[Memory] = values[Pressure] = data.memoryUsage; // physical load, not macOS pressure
        values[Disk] = data.diskUsage;
        values[CpuTemp] = measured(data.cpuTemperature);
        values[GpuTemp] = measured(data.gpuTemperature);
        values[DiskTemp] = measured(data.diskTemperature);
        values[BoardTemp] = measured(data.boardTemperature);
        values[Frequency] = measured(data.cpuFrequency * 1000);
        values[Fan] = measured(data.fanRpm);
        values[BatteryTemp] = measured(data.batteryTemperature);
        constexpr std::uint64_t limit = 10000000ull * 1024;
        const auto up = (std::min)(limit, data.upBytesPerSecond);
        const auto down = (std::min)(limit, data.downBytesPerSecond);
        values[Download] = static_cast<int>(down / 1024);
        values[Upload] = static_cast<int>(up / 1024);
        values[Traffic] = static_cast<int>((up + down) / 1024);
        if (want.power)
        {
            const auto sample = BatteryReadings::Latest();
            const auto& status = sample.system;
            if (BatteryReadings::HasPercent(status)) values[Battery] = status.BatteryLifePercent;
            frame.charging = BatteryReadings::Present(status) && (status.BatteryFlag & BATTERY_FLAG_CHARGING);
            frame.plugged = status.ACLineStatus == AC_LINE_ONLINE;
            frame.saver = status.SystemStatusFlag == 1;
            frame.highPower = data.ringSignals.highPower;
            if (sample.rateMilliwatts) values[Power] = measured(std::abs(static_cast<float>(*sample.rateMilliwatts)) / 1000);
        }
        if (want.devices) frame.devices = Devices();
        frame.input = data.ringSignals.input;
        frame.latinInput = data.ringSignals.latinInput;
        frame.network = data.ringSignals.network;
        frame.audioName = data.ringSignals.audioName;
        frame.muted = data.ringSignals.muted;
        frame.bluetoothAudio = data.ringSignals.bluetoothAudio;
        values[Volume] = data.ringSignals.volume;
        values[Wifi] = data.ringSignals.wifi;
        return frame;
    }
}
