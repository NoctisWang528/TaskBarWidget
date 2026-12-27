#pragma once

#include <array>
#include <cstdint>
#include <string>
#include <vector>

namespace TaskbarStatusRing
{
    // Stable metric IDs are also used by a saved range override. Rates are KiB/s,
    // temperatures Celsius, frequency MHz, power watts. Missing values stay -1.
    enum Metric { Cpu, Memory, Gpu, CpuTemp, GpuTemp, Disk, DiskTemp, BoardTemp, Download, Upload,
        Traffic, Volume, Wifi, Battery, Frequency, Power, Pressure, Fan, BatteryTemp, Peripheral, MetricCount };
    struct Range
    {
        int min{}, max{100}, warning{75}, critical{90};
        bool operator==(const Range&) const = default;
    };
    Range DefaultRange(int metric);
    struct Design
    {
#define RING_NUMBER(id, value, low, high, label, options) int id{value};
#define RING_FLAG(id, value, label) bool id{value};
#define RING_COLOR(id, label) std::uint32_t id{}; // zero = adaptive, otherwise opaque ARGB
#define RING_TEXT(id, length, label) std::wstring id;
#include "TaskbarRingFields.inc"
#undef RING_NUMBER
#undef RING_FLAG
#undef RING_COLOR
#undef RING_TEXT
        std::array<Range, MetricCount> ranges{};
        Design();
        int FooterStyle() const
        {
            switch (footer)
            {
            case 1: return volumeStyle;
            case 2: return wifiStyle;
            case 3: return batteryStyle;
            case 4: return metricStyle;
            default: return footerStyle;
            }
        }
        bool operator==(const Design&) const = default;
    };
    struct Dashboard
    {
        std::vector<Design> items{Design{}};
        int spacing{2}; // DIP between indicators
        bool operator==(const Dashboard&) const = default;
    };
    struct Device
    {
        std::wstring id, name;
        int percent{-1};
        bool connected{};
        std::wstring kind;
    };
    struct Frame
    {
        std::array<int, MetricCount> values;
        bool charging{}, plugged{}, saver{}, highPower{}, muted{}, bluetoothAudio{}, latinInput{};
        enum Network { Unknown, Offline, Wireless, Wired, Hotspot, AdHoc, Sharing, Connected } network{Unknown};
        std::wstring input, audioName;
        std::vector<Device> devices;
        int phase{}; // 0 = no motion
        Frame() { values.fill(-1); }
    };
    constexpr int PreviewCpu = 37, PreviewMemory = 72;
    constexpr int MaxRings = 20;
    constexpr int MaxConfigChars = 192 * 1024; // room for twenty independent 32px BGRA icons
    bool ParseDashboard(const std::wstring& json, Dashboard& result);
    std::wstring FieldSchema();
    Frame ExampleFrame(int scenario);
}
