#pragma once
#include <initializer_list>

//硬件监控的项目
enum HardwareItem
{
    HI_CPU = 1 << 0,        //CPU
    HI_GPU = 1 << 1,        //显卡
    HI_HDD = 1 << 2,        //硬盘
    HI_MBD = 1 << 3         //主板
};

// Temperature and power share one monitor, but only the user's sensor bits
// decide which temperature items belong on the taskbar.
constexpr unsigned int HardwareMonitorMask(unsigned int sensors, bool cpuPower, bool gpuPower)
{
    return (sensors & (HI_CPU | HI_GPU | HI_HDD | HI_MBD)) |
        (cpuPower ? HI_CPU : 0u) | (gpuPower ? HI_GPU : 0u);
}

// 这些值同时是 tbar_display_item 的位号和 native_<id> 的编号，不随显示顺序变化。
enum DisplayItem
{
    TDI_UP = 0,
    TDI_DOWN = 1,
    TDI_CPU = 2,
    TDI_MEMORY = 3,
    TDI_GPU_USAGE = 4,
    TDI_CPU_TEMP = 5,
    TDI_GPU_TEMP = 6,
    TDI_HDD_TEMP = 7,
    TDI_MAIN_BOARD_TEMP = 8,
    TDI_HDD_USAGE = 9,
    TDI_TOTAL_SPEED = 10,
    TDI_CPU_FREQ = 11,
    TDI_TODAY_TRAFFIC = 12
};

inline constexpr DisplayItem AllDisplayItems[]
{
    TDI_UP, TDI_DOWN, TDI_CPU, TDI_MEMORY, TDI_GPU_USAGE,
#ifndef WITHOUT_TEMPERATURE
    TDI_CPU_TEMP, TDI_GPU_TEMP, TDI_HDD_TEMP, TDI_MAIN_BOARD_TEMP,
#endif
    TDI_HDD_USAGE, TDI_TOTAL_SPEED, TDI_CPU_FREQ, TDI_TODAY_TRAFFIC
};

// 只有温度项依赖对应的硬件开关。使用率、频率和内置模块另有数据来源。
constexpr bool IsDisplayItemAvailable(DisplayItem item, unsigned int hardware)
{
    switch (item)
    {
    case TDI_CPU_TEMP: return (hardware & HI_CPU) != 0;
    case TDI_GPU_TEMP: return (hardware & HI_GPU) != 0;
    case TDI_HDD_TEMP: return (hardware & HI_HDD) != 0;
    case TDI_MAIN_BOARD_TEMP: return (hardware & HI_MBD) != 0;
    default: return true;
    }
}

class DisplayItemSet
{
public:
    DisplayItemSet() = default;
    DisplayItemSet(std::initializer_list<DisplayItem> items)
    {
        for (auto item : items)
            Add(item);
    }

    void Add(DisplayItem item) { bits |= 1u << item; }
    void Remove(DisplayItem item) { bits &= ~(1u << item); }
    bool Contains(DisplayItem item) const { return (bits & (1u << item)) != 0; }
    bool IsEmpty() const { return bits == 0; }
    int ToInt() const { return static_cast<int>(bits); }

    void FromInt(int value)
    {
        // 忽略旧配置中未知的位和当前版本未编译的项。
        bits = 0;
        for (auto item : AllDisplayItems)
            if (static_cast<unsigned int>(value) & (1u << item))
                Add(item);
    }

    void RemoveUnavailable(unsigned int hardware)
    {
        for (auto item : AllDisplayItems)
            if (!IsDisplayItemAvailable(item, hardware))
                Remove(item);
    }

private:
    unsigned int bits{};
};
