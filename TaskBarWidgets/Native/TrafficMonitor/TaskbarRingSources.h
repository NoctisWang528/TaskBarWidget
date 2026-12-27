#pragma once
#include "TaskbarRingDesign.h"
#include "DisplayItemSet.h"

namespace TaskbarStatusRing
{
    constexpr unsigned BatteryHardware = 1u << 4;

    // Collapse all visible indicators into a single request for the monitor worker.
    struct Demand
    {
        bool network{}, audio{}, power{}, input{}, devices{}, fan{}, batteryTemperature{};
        unsigned hardware{};
        bool operator==(const Demand&) const = default;

        void MetricSource(int id)
        {
            switch (id)
            {
            case CpuTemp: hardware |= HI_CPU; break;
            case GpuTemp: hardware |= HI_GPU; break;
            case DiskTemp: hardware |= HI_HDD; break;
            case BoardTemp: case Fan: hardware |= HI_MBD; break;
            case BatteryTemp: hardware |= BatteryHardware; break;
            }
            network |= id == Wifi;
            audio |= id == Volume;
            power |= id == Battery || id == Power;
            devices |= id == Peripheral;
            fan |= id == Fan;
            batteryTemperature |= id == BatteryTemp;
        }

        void Include(const Design& d)
        {
            if (!d.enabled) return;
            if (d.outer == 0 || (d.outer == 2 && d.deviceFallback == 1))
            {
                MetricSource(d.left);
                if (d.layout) MetricSource(d.right);
                // Only the peripheral metric glyph depends on a live device kind.
                devices |= d.top == 2 && d.topMetric == Peripheral;
                if (d.top == 3) MetricSource(d.topMetric);
                power |= d.top == 4 || d.top == 5;
            }
            devices |= d.outer == 2;
            power |= d.outer == 1 || (d.outer == 2 && d.deviceFallback == 0) || d.footer == 3;
            audio |= d.footer == 1;
            network |= d.footer == 2;
            if (d.footer == 4) MetricSource(d.footerMetric);
            if (d.center == 10) return;
            network |= d.networkPriority;
            for (int source : { d.center, d.fallback })
            {
                if (source == 0) MetricSource(d.centerMetric);
                network |= source == 1;
                audio |= source == 2 || (source == 1 && d.audioOverride);
                input |= source == 3;
                power |= source >= 4 && source <= 6;
                devices |= source == 7 || (source == 9 && d.centerMetric == Peripheral);
            }
        }
    };

    inline Demand RequiredSources(const Dashboard& layout)
    {
        Demand result;
        for (const auto& item : layout.items) result.Include(item);
        return result;
    }
}
