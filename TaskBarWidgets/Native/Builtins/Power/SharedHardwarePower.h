#pragma once
#include "../../include/OpenHardwareMonitor/PowerSensorTotals.h"
#include <atomic>
#include <limits>

// The host is the only owner of the hardware monitor. Smart totals can use
// platform power and exclude integrated GPUs already counted in the CPU.
double BuiltinHardwarePower(bool gpu, bool smart);

class SharedHardwarePower
{
public:
    enum class Meter { Cpu, Gpu, Smart };
    void Refresh(bool cpuEnabled, bool gpuEnabled)
    {
        const double cpu = cpuEnabled ? BuiltinHardwarePower(false, false) : Missing;
        const double gpu = gpuEnabled ? BuiltinHardwarePower(true, false) : Missing;
        const double total = PowerSensorTotals::Combine(
            cpuEnabled ? BuiltinHardwarePower(false, true) : Missing,
            gpuEnabled ? BuiltinHardwarePower(true, true) : Missing);
        cpuWatts.store(cpu);
        gpuWatts.store(gpu);
        smartWatts.store(total);
    }

    double Watts(Meter meter) const
    {
        switch (meter)
        {
        case Meter::Cpu: return cpuWatts.load();
        case Meter::Gpu: return gpuWatts.load();
        case Meter::Smart: return smartWatts.load();
        }
        return Missing;
    }

private:
    static constexpr double Missing = std::numeric_limits<double>::quiet_NaN();
    std::atomic<double> cpuWatts{ Missing }, gpuWatts{ Missing }, smartWatts{ Missing };
};
