#include "TaskbarStatusRing.h"
#include "../Ipc/PeripheralGlyphs.h"

#include <algorithm>
#include <cwchar>
#include <cwctype>
#include <cmath>

namespace TaskbarStatusRing
{
namespace
{
    // Center / fallback content ids. They mirror the ordinal order in
    // TaskbarRingFields.inc and are never persisted independently.
    enum CenterOption
    {
        CoMetricValue = 0,
        CoNetwork = 1,
        CoAudio = 2,
        CoInput = 3,
        CoBatteryPercent = 4,
        CoCharging = 5,
        CoPower = 6,
        CoPeripheral = 7,
        CoCustom = 8,
        CoMetricIcon = 9,
        CoHidden = 10,
    };

    // Outer ring sources.
    enum OuterSource
    {
        OuterHardware = 0,
        OuterBattery = 1,
        OuterPeripheral = 2,
        OuterHidden = 3,
    };

    // Top marker modes.
    enum TopMode
    {
        TopHidden = 0,
        TopAutomatic = 1,
        TopMetricIcon = 2,
        TopMetricValue = 3,
        TopBatteryPercent = 4,
        TopCharging = 5,
        TopPressure = 6,
    };

    // Footer sources.
    enum FooterSource
    {
        FooterTraffic = 0,
        FooterVolume = 1,
        FooterWifi = 2,
        FooterBattery = 3,
        FooterMetric = 4,
        FooterHidden = 5,
    };

    // Battery / power marker kinds (per-state ordinal in TaskbarRingFields.inc).
    enum BatteryMarker
    {
        BmHidden = 0,
        BmPercent = 1,
        BmBolt = 2,
        BmPlug = 3,
        BmBattery = 4,
    };

    // Segoe Fluent Icons / Segoe MDL2 Assets private-use glyphs. Established
    // Windows icon code points; where the product already pins a glyph the same
    // code point is reused so the ring agrees with the rest of the UI.
    constexpr std::uint32_t G_Wifi = 0xE701;
    constexpr std::uint32_t G_Bluetooth = 0xE702;
    constexpr std::uint32_t G_InternetSharing = 0xE704;
    constexpr std::uint32_t G_Volume = 0xE767;
    constexpr std::uint32_t G_Headset = 0xE7F6;
    constexpr std::uint32_t G_Monitor = 0xE7F4;
    constexpr std::uint32_t G_PowerButton = 0xE7E8;
    constexpr std::uint32_t G_Ethernet = 0xE839;
    constexpr std::uint32_t G_Download = 0xE896;
    constexpr std::uint32_t G_Upload = 0xE898;
    constexpr std::uint32_t G_Lightning = 0xE945;
    constexpr std::uint32_t G_Battery = 0xE83F;
    constexpr std::uint32_t G_Music = 0xEC4F;
    constexpr std::uint32_t G_Network = 0xE968;

    // System semantic colour baselines (opaque ARGB), used only when a Design
    // colour field is left at zero (adaptive). Mirrors the Status Trio
    // reference so upgrades keep the historical green/orange/red look.
    constexpr std::uint32_t C_Warning = 0xfff5a524;
    constexpr std::uint32_t C_Critical = 0xffe45454;
    constexpr std::uint32_t C_NormalPressure = 0xff34c759;
    constexpr std::uint32_t C_WarnPressure = 0xfff5a524;
    constexpr std::uint32_t C_HighPressure = 0xffe45454;
    constexpr std::uint32_t C_Charging = 0xff34c759;
    constexpr std::uint32_t C_Plug = 0xff34c759;
    constexpr std::uint32_t C_Saver = 0xffffcc00;
    constexpr std::uint32_t C_Performance = 0xff0a84ff;
    constexpr std::uint32_t C_Low = 0xffe45454;

    constexpr const wchar_t* Dash = L"\u2014";

    std::wstring Glyph(std::uint32_t codePoint)
    {
        std::wstring out;
        if (codePoint == 0) return out;
        if (codePoint <= 0xFFFF)
        {
            out.push_back(static_cast<wchar_t>(codePoint));
            return out;
        }
        codePoint -= 0x10000;
        out.push_back(static_cast<wchar_t>(0xD800 + (codePoint >> 10)));
        out.push_back(static_cast<wchar_t>(0xDC00 + (codePoint & 0x3FF)));
        return out;
    }

    // The live value for a metric. Memory pressure has no dedicated sensor, so
    // it is proxied by the memory-usage percentage.
    int MetricValue(const Frame& frame, Metric metric)
    {
        int value = frame.values[metric];
        if (metric == Pressure && value < 0) value = frame.values[Memory];
        return value;
    }

    bool BatteryPresent(const Frame& frame)
    {
        return frame.values[Battery] >= 0;
    }

    // Adaptive colour resolution: an explicit Design colour wins, otherwise the
    // fallback baseline is used. High contrast collapses the baseline to the
    // system foreground so the ring stays legible.
    std::uint32_t Adaptive(std::uint32_t color, std::uint32_t fallback, const Palette& palette)
    {
        return palette.highContrast ? palette.text : (color ? color : fallback);
    }

    std::uint32_t MetricDefaultColor(Metric metric, const Palette& palette)
    {
        switch (metric)
        {
        case Cpu: return palette.cpu;
        case Memory: return palette.memory;
        default: return palette.text;
        }
    }

    int ThresholdLevel(int value, const Range& range)
    {
        if (value < 0) return 0;
        if (value >= range.critical) return 2;
        if (value >= range.warning) return 1;
        return 0;
    }

    // 0..100 percentage -> 0..1000 fill, -1 when unknown.
    int FillFromPercent(int value)
    {
        if (value < 0) return -1;
        return (std::clamp)(value, 0, 100) * 10;
    }

    int FillFromRange(int value, const Range& range)
    {
        if (value < 0 || range.max <= range.min) return -1;
        const int clamped = (std::clamp)(value, range.min, range.max);
        return static_cast<int>(static_cast<std::int64_t>(clamped - range.min) * 1000 / (range.max - range.min));
    }

    // The battery arc progress. While on power the level is scaled against the
    // configured "full" threshold; on battery it stays a plain 0..100 share.
    int BatteryFill(const Design& design, const Frame& frame)
    {
        const int level = frame.values[Battery];
        if (level < 0) return -1;
        int percent = level;
        if (frame.charging || frame.plugged)
        {
            const int full = (std::clamp)(design.full, 1, 100);
            percent = (std::min)(100, level * 100 / full);
        }
        return (std::clamp)(percent, 0, 100) * 10;
    }

    int ArcFill(Metric metric, const Design& design, const Frame& frame)
    {
        const int value = MetricValue(frame, metric);
        if (value < 0) return -1;
        return FillFromRange(value, design.ranges[metric]);
    }

    std::uint32_t PressureColor(const Design& design, const Frame& frame, const Palette& palette)
    {
        const int value = MetricValue(frame, Pressure);
        switch (ThresholdLevel(value, design.ranges[Pressure]))
        {
        case 2: return Adaptive(design.highPressure, C_HighPressure, palette);
        case 1: return Adaptive(design.warnPressure, C_WarnPressure, palette);
        default: return Adaptive(design.normalPressure, C_NormalPressure, palette);
        }
    }

    std::uint32_t BatteryStatusColor(const Design& design, const Frame& frame, const Palette& palette)
    {
        if (!design.batteryColors) return palette.text;
        const int level = frame.values[Battery];
        if (level >= 0 && level < design.low) return Adaptive(design.lowColor, C_Low, palette);
        if (frame.saver) return Adaptive(design.saverColor, C_Saver, palette);
        if (frame.highPower) return Adaptive(design.performanceColor, C_Performance, palette);
        if (frame.charging) return design.chargeMono ? palette.text : Adaptive(design.chargingColor, C_Charging, palette);
        if (frame.plugged) return design.chargeMono ? palette.text : Adaptive(design.plugColor, C_Plug, palette);
        return Adaptive(design.dischargeColor, palette.text, palette);
    }

    // Colour of a hardware-metric arc, honouring the colour mode (zone /
    // threshold / monochrome) plus the dedicated battery and pressure roles.
    std::uint32_t MetricArcColor(Metric metric, const Design& design, const Frame& frame,
                                 const Palette& palette, std::uint32_t zoneColor)
    {
        const bool monochrome = design.colorMode == 2;
        if (metric == Pressure) return monochrome ? palette.text : PressureColor(design, frame, palette);
        if (monochrome) return palette.text;
        if (design.colorMode == 1)
        {
            const int value = MetricValue(frame, metric);
            switch (ThresholdLevel(value, design.ranges[metric]))
            {
            case 2: return Adaptive(design.criticalColor, C_Critical, palette);
            case 1: return Adaptive(design.warningColor, C_Warning, palette);
            default: return zoneColor;
            }
        }
        return zoneColor;
    }

    // Selects the order-th (1-based) connected device. An empty id auto-selects
    // the order-th connected device; a specified id must match a connected
    // device, otherwise the caller applies the configured fallback.
    const Device* SelectDevice(const Frame& frame, const std::wstring& id, int order)
    {
        if (id.empty())
        {
            int seen = 0;
            for (const Device& device : frame.devices)
            {
                if (!device.connected || device.percent < 0) continue;
                if (++seen == order) return &device;
            }
            return nullptr;
        }
        for (const Device& device : frame.devices)
        {
            if (device.connected && device.id == id) return &device;
        }
        return nullptr;
    }

    // An automatic left arc should not occupy the explicitly chosen right
    // battery when another reading is available. Use the same choice for the
    // value, metric and device glyphs, even if enumeration order changes.
    const Device* PrimaryDevice(const Frame& frame, const Design& design)
    {
        const auto* first = SelectDevice(frame, design.device, 1);
        if (first && design.outer == OuterPeripheral && design.deviceLayout == 1 &&
            design.device.empty() && !design.deviceRight.empty() && first->id == design.deviceRight)
            if (const auto* alternate = SelectDevice(frame, L"", 2)) return alternate;
        return first;
    }

    std::uint32_t NetworkGlyph(const Frame& frame, const Design& design)
    {
        switch (frame.network)
        {
        case Frame::Wireless:
            if (frame.values[Wifi] < 0 || frame.values[Wifi] > 75) return G_Wifi;
            return 0xE872 + (std::min)(2, frame.values[Wifi] / 26);
        case Frame::Wired: return design.wiredWifi ? G_Wifi : G_Ethernet;
        case Frame::Hotspot: return design.hotspotWifi ? G_Wifi : 0xE88A;
        case Frame::AdHoc: return design.adhocWifi ? G_Wifi : G_Network;
        case Frame::Sharing: return design.sharingWifi ? G_Wifi : G_InternetSharing;
        case Frame::Offline: return 0xF476;
        case Frame::Connected: return G_Network;
        case Frame::Unknown: return 0;
        }
        return 0;
    }

    std::uint32_t AudioGlyph(const Design& design, const Frame& frame)
    {
        switch (design.audioIcon)
        {
        case 0: return frame.bluetoothAudio ? G_Bluetooth : G_Volume;
        case 1: return 0xF4C0;
        case 2: return G_Headset;
        case 3: return 0xE95B;
        case 4: return G_Volume;
        case 5: return G_Bluetooth;
        case 6: return G_Music;
        default: return 0;
        }
    }

    std::uint32_t MetricGlyph(Metric metric, const Frame& frame, const Design& design)
    {
        switch (metric)
        {
        case Download: return G_Download;
        case Upload: return G_Upload;
        case Traffic: return G_Network;
        case Volume: return G_Volume;
        case Wifi: return G_Wifi;
        case Battery: return G_Battery;
        case Peripheral:
            if (const auto* device = PrimaryDevice(frame, design))
                return PeripheralTaskbar::GlyphFor(device->kind);
            return PeripheralTaskbar::GlyphFor(L"");
        case Cpu: case CpuTemp: return 0xEEA1;
        case Memory: case Pressure: return 0xEC49;
        case Frequency: return 0xEC4A;
        case BatteryTemp: return G_Battery;
        case Power: return G_Lightning;
        case Fan: return 0xE9F5;
        case Gpu: case GpuTemp: case BoardTemp: case Disk: case DiskTemp: return G_Monitor;
        default: return 0;
        }
    }

    std::wstring FormatMetricValue(Metric metric, int value, const Design& design, bool showUnit)
    {
        if (value < 0) return std::wstring(Dash);
        switch (metric)
        {
        case Cpu: case Memory: case Gpu: case Disk: case Volume: case Wifi:
        case Battery: case Pressure: case Peripheral:
        {
            std::wstring out = std::to_wstring(value);
            if (showUnit) out += L"%";
            return out;
        }
        case CpuTemp: case GpuTemp: case DiskTemp: case BoardTemp: case BatteryTemp:
        {
            const int display = design.tempUnit == 2 ? static_cast<int>(std::lround(value * 1.8)) + 32 : value;
            std::wstring out = std::to_wstring(display);
            if (showUnit)
            {
                switch (design.tempUnit)
                {
                case 0: out += L"\u00b0"; break;
                case 1: out += L"\u2103"; break;
                case 2: out += L"\u2109"; break;
                default: break;
                }
            }
            return out;
        }
        case Frequency:
        {
            if (value < 1000) return std::to_wstring(value) + (showUnit ? L"M" : L"");
            return std::to_wstring(value / 1000) + L"." + std::to_wstring(value / 100 % 10) + (showUnit ? L"G" : L"");
        }
        case Power:
        {
            std::wstring out = std::to_wstring(value);
            if (showUnit) out += L"W";
            return out;
        }
        case Download: case Upload: case Traffic:
        {
            const int divisor = value >= 1024 * 1024 ? 1024 * 1024 : (value >= 1024 ? 1024 : 1);
            std::wstring out = std::to_wstring(value / divisor);
            if (divisor > 1 && value / divisor < 10)
            {
                const auto digit = value % divisor * 10 / divisor;
                if (digit) out += L"." + std::to_wstring(digit);
            }
            if (divisor > 1 || showUnit) out += divisor == 1 ? L"K" : (divisor == 1024 ? L"M" : L"G");
            return out;
        }
        case Fan:
        {
            std::wstring out = std::to_wstring(value);
            if (showUnit) out += L"RPM";
            return out;
        }
        default:
            return std::to_wstring(value);
        }
    }

    std::wstring ApplyCase(std::wstring text, int inputCase)
    {
        if (inputCase == 1)
        {
            for (wchar_t& ch : text) ch = static_cast<wchar_t>(std::towupper(ch));
        }
        else if (inputCase == 2)
        {
            for (wchar_t& ch : text) ch = static_cast<wchar_t>(std::towlower(ch));
        }
        return text;
    }

    bool StartsWith(const std::wstring& text, const wchar_t* prefix)
    {
        return text.rfind(prefix, 0) == 0;
    }

    std::wstring InputLabel(const Frame& frame, const Design& design)
    {
        const std::wstring code = frame.input;
        if (code.empty()) return std::wstring();
        if (design.inputStyle == 2)
        {
            if (StartsWith(code, L"zh")) return frame.latinInput ? L"\u82f1" : L"\u4e2d";
            if (StartsWith(code, L"en")) return L"\u82f1";
            return code;
        }
        if (design.inputStyle == 1) return ApplyCase(code, design.inputCase);
        // Language text: a compact native-script label for the common cases,
        // otherwise the raw code so an unknown language is never fabricated.
        if (StartsWith(code, L"zh")) return L"\u4e2d";
        if (StartsWith(code, L"en")) return L"EN";
        if (StartsWith(code, L"ja")) return L"\u65e5";
        if (StartsWith(code, L"ko")) return L"\ud55c";
        return code;
    }

    // The battery / power marker (bolt / plug / battery / percentage / hidden)
    // selected by the current power state.
    int CurrentBatteryMarker(const Design& design, const Frame& frame)
    {
        if (!BatteryPresent(frame)) return design.noBattery;
        if (frame.charging) return design.onCharge;
        if (frame.plugged) return design.onAC;
        return design.onBattery;
    }

    Mark BatteryStateMark(const Design& design, const Frame& frame, int scale, std::uint32_t color)
    {
        Mark mark;
        mark.scale = scale;
        mark.color = color;
        switch (CurrentBatteryMarker(design, frame))
        {
        case BmPercent:
            mark.text = BatteryPresent(frame) ? std::to_wstring(frame.values[Battery]) : Dash;
            break;
        case BmBolt:
            mark.text = Glyph(G_Lightning);
            break;
        case BmPlug:
            mark.text = Glyph(G_PowerButton);
            break;
        case BmBattery:
            mark.text = Glyph(G_Battery);
            break;
        case BmHidden:
        default:
            break;
        }
        return mark;
    }

    bool NetworkAvailable(const Frame& frame)
    {
        return frame.network != Frame::Unknown;
    }

    bool AudioAvailable(const Frame& frame)
    {
        return frame.bluetoothAudio || !frame.audioName.empty();
    }

    // Resolve the outer source first so a fallback carries its own markers,
    // charge animation and colours instead of retaining the absent device.
    int ResolveOuter(const Design& d, const Frame& frame, const Palette& palette, Scene& scene)
    {
        int source = d.outer;
        if (source == OuterPeripheral)
        {
            if (const auto* first = PrimaryDevice(frame, d))
            {
                scene.dual = d.deviceLayout == 1;
                scene.left = {FillFromPercent(first->percent), Adaptive(
                    scene.dual ? d.deviceLeftColor : d.deviceSingleColor, scene.dual ? palette.cpu : palette.text, palette)};
                if (scene.dual)
                {
                    const auto* second = SelectDevice(frame, d.deviceRight, 2);
                    if (second == first && d.deviceRight.empty()) second = SelectDevice(frame, L"", 1);
                    if (second && second != first)
                        scene.right = { FillFromPercent(second->percent), Adaptive(d.deviceRightColor, palette.text, palette) };
                }
                return source;
            }
            source = d.deviceFallback == 0 ? OuterBattery : d.deviceFallback == 1 ? OuterHardware : OuterHidden;
        }
        scene.outer = source != OuterHidden;
        if (source == OuterHardware)
        {
            const auto arc = [&](int id, std::uint32_t color) {
                const auto metric = static_cast<Metric>(id);
                const auto zone = Adaptive(color, MetricDefaultColor(metric, palette), palette);
                return Arc{ArcFill(metric, d, frame), MetricArcColor(metric, d, frame, palette, zone)};
            };
            scene.dual = d.layout == 1;
            scene.left = arc(d.left, d.leftColor);
            if (scene.dual) scene.right = arc(d.right, d.rightColor);
        }
        else if (source == OuterBattery)
        {
            scene.dual = d.split;
            scene.left = {BatteryFill(d, frame), BatteryStatusColor(d, frame, palette)};
            if (scene.dual) scene.right = scene.left;
        }
        return source;
    }

    struct CenterChoice
    {
        bool available = false;
        bool isNetwork = false;
        bool bitmap = false;
        Mark mark{};
    };

    CenterChoice CenterContent(const Design& design, const Frame& frame, const Palette& palette, int option)
    {
        CenterChoice choice;
        switch (option)
        {
        case CoMetricValue:
        {
            const Metric metric = static_cast<Metric>(design.centerMetric);
            const int value = MetricValue(frame, metric);
            if (value < 0) break;
            choice.available = true;
            choice.mark.text = FormatMetricValue(metric, value, design, design.showUnit);
            choice.mark.color = Adaptive(design.centerColor,
                metric == Pressure ? PressureColor(design, frame, palette) : palette.text, palette);
            choice.mark.scale = design.centerScale;
            break;
        }
        case CoNetwork:
            if (!NetworkAvailable(frame)) break;
            choice.available = true;
            choice.isNetwork = true;
            choice.mark.text = Glyph(NetworkGlyph(frame, design));
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.wifiScale * design.centerScale / 100;
            break;
        case CoAudio:
            if (!AudioAvailable(frame)) break;
            choice.available = true;
            choice.mark.text = Glyph(AudioGlyph(design, frame));
            choice.mark.color = Adaptive(design.audioColor,
                Adaptive(design.centerColor, palette.text, palette), palette);
            choice.mark.scale = design.audioScale * design.centerScale / 100;
            break;
        case CoInput:
            if (frame.input.empty()) break;
            choice.available = true;
            choice.mark.text = InputLabel(frame, design);
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.centerScale;
            break;
        case CoBatteryPercent:
            if (!BatteryPresent(frame)) break;
            choice.available = true;
            choice.mark.text = std::to_wstring(frame.values[Battery]);
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.centerScale;
            break;
        case CoCharging:
            if (!BatteryPresent(frame) && !frame.plugged) break;
            choice.available = true;
            choice.mark = BatteryStateMark(design, frame, design.centerScale,
                Adaptive(design.centerColor, palette.text, palette));
            break;
        case CoPower:
        {
            const int watts = MetricValue(frame, Power);
            if (watts < 0) break;
            choice.available = true;
            choice.mark.text = std::to_wstring(watts);
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.centerScale;
            break;
        }
        case CoPeripheral:
        {
            const Device* device = PrimaryDevice(frame, design);
            if (!device) break;
            choice.available = true;
            choice.mark.text = device->percent >= 0 ? std::to_wstring(device->percent) : std::wstring(Dash);
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.centerScale;
            break;
        }
        case CoCustom:
            if (!design.bitmap.empty())
            {
                choice.available = true;
                choice.bitmap = true;
                choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
                choice.mark.scale = design.centerScale;
            }
            else if (!design.symbol.empty())
            {
                choice.available = true;
                choice.mark.text = design.symbol;
                choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
                choice.mark.scale = design.centerScale;
            }
            break;
        case CoMetricIcon:
        {
            const Metric metric = static_cast<Metric>(design.centerMetric);
            const std::uint32_t glyph = MetricGlyph(metric, frame, design);
            if (glyph == 0) break;
            choice.available = true;
            choice.mark.text = Glyph(glyph);
            choice.mark.color = Adaptive(design.centerColor, MetricDefaultColor(metric, palette), palette);
            choice.mark.scale = design.centerScale;
            break;
        }
        case CoHidden:
        default:
            break;
        }
        return choice;
    }

    Mark ResolveCenter(const Design& design, const Frame& frame, const Palette& palette, bool& bitmap)
    {
        if (design.center == CoHidden) { bitmap = false; return {}; }
        if (design.networkPriority && frame.network == Frame::Offline)
        {
            Mark mark;
            mark.text = Glyph(NetworkGlyph(frame, design));
            mark.color = Adaptive(design.centerColor, palette.text, palette);
            mark.scale = design.wifiScale * design.centerScale / 100;
            bitmap = false;
            return mark;
        }

        CenterChoice choice = CenterContent(design, frame, palette, design.center);
        int used = design.center;
        if (!choice.available)
        {
            choice = CenterContent(design, frame, palette, design.fallback);
            used = design.fallback;
        }
        if (!choice.available)
        {
            choice.mark.text = std::wstring(Dash);
            choice.mark.color = Adaptive(design.centerColor, palette.text, palette);
            choice.mark.scale = design.centerScale;
            choice.isNetwork = false;
            choice.bitmap = false;
        }

        if (design.audioOverride && frame.bluetoothAudio && (used == CoNetwork || choice.isNetwork))
        {
            choice.mark.text = Glyph(AudioGlyph(design, frame));
            choice.mark.color = Adaptive(design.audioColor,
                Adaptive(design.centerColor, palette.text, palette), palette);
            choice.mark.scale = design.audioScale * design.centerScale / 100;
            choice.isNetwork = false;
            choice.bitmap = false;
        }

        bitmap = choice.bitmap;
        return choice.mark;
    }

    Mark ResolveTop(const Design& design, const Frame& frame, const Palette& palette, int source)
    {
        Mark mark;
        mark.scale = design.topScale;
        if (source == OuterHidden) return {};
        if (source == OuterBattery) return BatteryStateMark(design, frame, design.topScale,
            Adaptive(design.topColor, palette.text, palette));
        if (source == OuterPeripheral) return design.deviceTop ?
            Mark{Glyph(MetricGlyph(Peripheral, frame, design)), Adaptive(design.topColor, palette.text, palette), design.topScale} : Mark{};
        switch (design.top)
        {
        case TopHidden:
            return mark;
        case TopAutomatic:
            mark.text = Glyph(MetricGlyph(static_cast<Metric>(design.left), frame, design));
            mark.color = Adaptive(design.topColor, palette.text, palette);
            return mark;
        case TopMetricIcon:
        {
            const Metric metric = static_cast<Metric>(design.topMetric);
            mark.text = Glyph(MetricGlyph(metric, frame, design));
            mark.color = Adaptive(design.topColor, MetricDefaultColor(metric, palette), palette);
            return mark;
        }
        case TopMetricValue:
        {
            const Metric metric = static_cast<Metric>(design.topMetric);
            mark.text = FormatMetricValue(metric, MetricValue(frame, metric), design, design.showUnit);
            mark.color = Adaptive(design.topColor,
                metric == Pressure ? PressureColor(design, frame, palette) : MetricDefaultColor(metric, palette),
                palette);
            return mark;
        }
        case TopBatteryPercent:
            if (!BatteryPresent(frame)) return mark;
            mark.text = std::to_wstring(frame.values[Battery]);
            mark.color = Adaptive(design.topColor, palette.text, palette);
            return mark;
        case TopCharging:
            return BatteryStateMark(design, frame, design.topScale,
                Adaptive(design.topColor, palette.text, palette));
        case TopPressure:
        {
            const int value = MetricValue(frame, Pressure);
            if (value < 0)
            {
                mark.text = std::wstring(Dash);
                mark.color = Adaptive(design.topColor, palette.text, palette);
            }
            else
            {
                mark.text = std::to_wstring(value);
                mark.color = PressureColor(design, frame, palette);
            }
            return mark;
        }
        default:
            return mark;
        }
    }

    Arc ResolveBottom(const Design& design, const Frame& frame, const Palette& palette)
    {
        Arc arc;
        if (design.footer == FooterHidden) return arc;

        const Metric metric = design.footer == FooterTraffic ? Traffic
            : design.footer == FooterVolume ? Volume
            : design.footer == FooterWifi ? Wifi
            : design.footer == FooterBattery ? Battery
            : static_cast<Metric>(design.footerMetric);

        // The original traffic footer keeps the historical activity thresholds:
        // 1 / 100 / 1024 / 10240 KiB/s light the four dots in order.
        if (design.footer == FooterTraffic && design.FooterStyle() == 0)
        {
            const int value = MetricValue(frame, Traffic);
            if (value < 0) return arc;
            int dots = 0;
            if (value >= 1) ++dots;
            if (value >= 100) ++dots;
            if (value >= 1024) ++dots;
            if (value >= 10240) ++dots;
            arc.fill = dots * 250;
            arc.color = Adaptive(design.footerColor, palette.text, palette);
            return arc;
        }

        int value = MetricValue(frame, metric);
        if (metric == Volume && frame.muted) value = 0;
        if (value < 0) return arc;

        const int fill = design.footer == FooterBattery ? BatteryFill(design, frame)
            : FillFromRange(value, design.ranges[metric]);
        if (design.FooterStyle() == 0)
        {
            const int dots = (fill * 4 + 500) / 1000;
            arc.fill = dots * 250;
        }
        else
        {
            arc.fill = fill;
        }

        if (metric == Battery)
            arc.color = Adaptive(design.footerColor, BatteryStatusColor(design, frame, palette), palette);
        else if (metric == Volume && frame.bluetoothAudio && design.audioVolumeColor)
            arc.color = Adaptive(design.audioColor, palette.cpu, palette);
        else
            arc.color = Adaptive(design.footerColor, MetricArcColor(metric, design, frame, palette,
                MetricDefaultColor(metric, palette)), palette);
        return arc;
    }
}

Scene Resolve(const Design& design, const Frame& sample, Palette palette)
{
    Scene scene;
    scene.footer = design.footer != FooterHidden;
    // Hardware slots may also bind to the selected peripheral. This is per
    // instance, never a mutation of the shared sample.
    const auto* chosen = PrimaryDevice(sample, design);
    const bool needsDevice = design.left == Peripheral || design.right == Peripheral ||
        design.centerMetric == Peripheral || design.footerMetric == Peripheral || design.topMetric == Peripheral;
    Frame selected;
    if (needsDevice)
    {
        selected = sample;
        selected.values[Peripheral] = chosen ? chosen->percent : -1;
    }
    const auto& frame = needsDevice ? selected : sample;
    const int source = ResolveOuter(design, frame, palette, scene);
    scene.center = ResolveCenter(design, frame, palette, scene.bitmap);
    scene.top = ResolveTop(design, frame, palette, source);
    scene.bottom = ResolveBottom(design, frame, palette);

    if (source == OuterBattery && frame.charging && design.chargeEffect && frame.phase > 0 && !palette.highContrast)
    {
        scene.animating = (scene.left.fill > 0 && scene.left.fill < 1000) ||
            (design.heartbeat && design.onCharge == BmBolt);
        const double pulse = .5 - .5 * std::cos(frame.phase * .0628318530718);
        scene.glow = static_cast<int>(pulse * 100);
        if (design.heartbeat && design.onCharge == BmBolt)
            scene.top.scale = static_cast<int>(scene.top.scale * (.93 + .17 * pulse));
    }
    return scene;
}
}
