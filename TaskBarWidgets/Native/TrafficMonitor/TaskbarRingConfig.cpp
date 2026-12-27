#include "TaskbarRingDesign.h"

#define NOMINMAX
#include <windows.h>
#include <wincrypt.h>

#include <winrt/Windows.Data.Json.h>
#include <winrt/Windows.Foundation.Collections.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <functional>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#pragma comment(lib, "windowsapp.lib")
#pragma comment(lib, "crypt32.lib")

namespace TaskbarStatusRing
{
    using JsonArray = winrt::Windows::Data::Json::JsonArray;
    using JsonObject = winrt::Windows::Data::Json::JsonObject;
    using JsonValue = winrt::Windows::Data::Json::JsonValue;
    using IJsonValue = winrt::Windows::Data::Json::IJsonValue;
    using JsonValueType = winrt::Windows::Data::Json::JsonValueType;

    namespace
    {
        constexpr const wchar_t* kMetricNames[MetricCount] = {
            L"CPU 使用率", L"内存使用率", L"GPU 使用率", L"CPU 温度", L"GPU 温度",
            L"磁盘使用率", L"硬盘温度", L"主板温度", L"下载速度 (KiB/s)", L"上传速度 (KiB/s)",
            L"合计网速 (KiB/s)", L"系统音量", L"无线信号", L"本机电池", L"CPU 频率 (MHz)",
            L"电池功率 (W)", L"内存压力", L"风扇转速 (RPM)", L"电池温度", L"外设电量",
        };

        bool IntegerInRange(double value, int minimum, int maximum)
        {
            return std::isfinite(value) && value >= minimum && value <= maximum && std::floor(value) == value;
        }

        bool HasControl(std::wstring_view text)
        {
            for (wchar_t c : text)
                if (c < 0x20 || c == 0x7f)
                    return true;
            return false;
        }

        bool ParseColor(std::wstring_view text, std::uint32_t& out)
        {
            if (text.empty())
            {
                out = 0;
                return true;
            }
            if (text.size() != 7 || text[0] != L'#')
                return false;
            unsigned rgb = 0;
            for (size_t i = 1; i < 7; ++i)
            {
                const wchar_t c = text[i];
                unsigned digit;
                if (c >= L'0' && c <= L'9')
                    digit = static_cast<unsigned>(c - L'0');
                else if (c >= L'a' && c <= L'f')
                    digit = static_cast<unsigned>(c - L'a') + 10u;
                else if (c >= L'A' && c <= L'F')
                    digit = static_cast<unsigned>(c - L'A') + 10u;
                else
                    return false;
                rgb = rgb * 16u + digit;
            }
            out = 0xff000000u | rgb;
            return true;
        }

        bool IsBase64(wchar_t c)
        {
            return (c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z') ||
                (c >= L'0' && c <= L'9') || c == L'+' || c == L'/';
        }

        bool ValidateBitmap(const std::wstring& text)
        {
            if (text.empty())
                return true;
            if (text.size() != 5464)
                return false;
            for (size_t i = 0; i < 5462; ++i)
                if (!IsBase64(text[i]))
                    return false;
            if (text[5462] != L'=' || text[5463] != L'=')
                return false;
            std::uint8_t bytes[4096];
            DWORD length = sizeof(bytes);
            if (!CryptStringToBinaryW(text.c_str(), 5464, CRYPT_STRING_BASE64, bytes, &length, nullptr, nullptr))
                return false;
            if (length != 4096) return false;
            for (size_t p = 0; p < length; p += 4)
                if (bytes[p] > bytes[p + 3] || bytes[p + 1] > bytes[p + 3] || bytes[p + 2] > bytes[p + 3])
                    return false;
            return true;
        }

        enum class Kind { Number, Flag, Color, Text };

        const wchar_t* KindName(Kind kind)
        {
            switch (kind)
            {
            case Kind::Number: return L"number";
            case Kind::Flag: return L"flag";
            case Kind::Color: return L"color";
            case Kind::Text: return L"text";
            }
            return L"";
        }

        struct FieldMeta
        {
            std::wstring id;
            Kind kind;
            std::wstring label;
            int numberDefault{};
            int low{};
            int high{};
            bool flagDefault{};
            int textLength{};
            std::vector<std::wstring> options;
            std::function<bool(Design&, const IJsonValue&)> apply;
        };

        std::vector<std::wstring> SplitOptions(const wchar_t* spec)
        {
            std::vector<std::wstring> result;
            if (spec == nullptr || *spec == L'\0')
                return result;
            const std::wstring_view view(spec);
            if (view == L"@metrics")
            {
                result.reserve(MetricCount);
                for (int i = 0; i < MetricCount; ++i)
                    result.emplace_back(kMetricNames[i]);
                return result;
            }
            size_t start = 0;
            while (start <= view.size())
            {
                const size_t end = view.find(L'|', start);
                if (end == std::wstring_view::npos)
                {
                    result.emplace_back(view.substr(start));
                    break;
                }
                result.emplace_back(view.substr(start, end - start));
                start = end + 1;
            }
            return result;
        }

        const std::vector<FieldMeta>& Fields()
        {
            static const std::vector<FieldMeta> fields = [] {
                std::vector<FieldMeta> result;
#define RING_NUMBER(id, value, low, high, label, options) \
                result.push_back({ L#id, Kind::Number, L##label, value, low, high, false, 0, SplitOptions(L##options), \
                    [](Design& d, const IJsonValue& v) { \
                        if (v.ValueType() != JsonValueType::Number) return false; \
                        const double number = v.GetNumber(); \
                        if (!IntegerInRange(number, low, high)) return false; \
                        d.id = static_cast<int>(number); \
                        return true; \
                    } });
#define RING_FLAG(id, value, label) \
                result.push_back({ L#id, Kind::Flag, L##label, 0, 0, 0, value, 0, {}, \
                    [](Design& d, const IJsonValue& v) { \
                        if (v.ValueType() != JsonValueType::Boolean) return false; \
                        d.id = v.GetBoolean(); \
                        return true; \
                    } });
#define RING_COLOR(id, label) \
                result.push_back({ L#id, Kind::Color, L##label, 0, 0, 0, false, 0, {}, \
                    [](Design& d, const IJsonValue& v) { \
                        if (v.ValueType() != JsonValueType::String) return false; \
                        std::uint32_t color = 0; \
                        if (!ParseColor(std::wstring_view(v.GetString()), color)) return false; \
                        d.id = color; \
                        return true; \
                    } });
#define RING_TEXT(id, length, label) \
                result.push_back({ L#id, Kind::Text, L##label, 0, 0, 0, false, length, {}, \
                    [](Design& d, const IJsonValue& v) { \
                        if (v.ValueType() != JsonValueType::String) return false; \
                        const auto raw = v.GetString(); std::wstring text(raw.data(), raw.size()); \
                        if (text.size() > static_cast<size_t>(length) || HasControl(text)) return false; \
                        if (std::wstring_view(L#id) == L"bitmap" && !ValidateBitmap(text)) return false; \
                        d.id = std::move(text); \
                        return true; \
                    } });
#include "TaskbarRingFields.inc"
#undef RING_NUMBER
#undef RING_FLAG
#undef RING_COLOR
#undef RING_TEXT
                return result;
            }();
            return fields;
        }

        JsonArray OptionsArray(const std::vector<std::wstring>& options)
        {
            JsonArray array;
            for (const std::wstring& option : options)
                array.Append(JsonValue::CreateStringValue(option));
            return array;
        }

        int MetricIndex(const std::wstring& key)
        {
            if (key.empty() || (key.size() > 1 && key[0] == L'0'))
                return -1;
            int value = 0;
            for (wchar_t c : key)
            {
                if (c < L'0' || c > L'9')
                    return -1;
                value = value * 10 + static_cast<int>(c - L'0');
                if (value >= MetricCount)
                    return -1;
            }
            return value;
        }

        bool ParseRanges(const IJsonValue& input, std::array<Range, MetricCount>& ranges)
        {
            if (input.ValueType() != JsonValueType::Object)
                return false;
            const JsonObject object = input.GetObject();
            for (const auto& pair : object)
            {
                const auto keyText = pair.Key();
                const std::wstring key(keyText.data(), keyText.size());
                const int index = MetricIndex(key);
                if (index < 0)
                    return false;
                const IJsonValue value = pair.Value();
                if (value.ValueType() != JsonValueType::Array)
                    return false;
                const JsonArray array = value.GetArray();
                if (array.Size() != 4)
                    return false;
                int numbers[4];
                for (std::uint32_t i = 0; i < 4; ++i)
                {
                    const IJsonValue entry = array.GetAt(i);
                    if (entry.ValueType() != JsonValueType::Number)
                        return false;
                    const double number = entry.GetNumber();
                    if (!IntegerInRange(number, 0, 10000000))
                        return false;
                    numbers[i] = static_cast<int>(number);
                }
                const int minimum = numbers[0], maximum = numbers[1], warning = numbers[2], critical = numbers[3];
                if (!(minimum < maximum && minimum <= warning && warning <= critical && critical <= maximum))
                    return false;
                ranges[static_cast<size_t>(index)] = Range{ minimum, maximum, warning, critical };
            }
            return true;
        }

        bool HasContent(const Design& d)
        {
            return d.outer != 3 || d.center != 10 || d.footer != 5;
        }

        bool ParseItem(const JsonObject& object, Design& item)
        {
            const auto& fields = Fields();
            for (const auto& pair : object)
            {
                const auto keyText = pair.Key();
                const std::wstring key(keyText.data(), keyText.size());
                if (key == L"ranges")
                {
                    if (!ParseRanges(pair.Value(), item.ranges))
                        return false;
                    continue;
                }
                const auto found = std::find_if(fields.begin(), fields.end(),
                    [&key](const FieldMeta& meta) { return meta.id == key; });
                if (found == fields.end())
                    return false;
                if (!found->apply(item, pair.Value()))
                    return false;
            }
            return item.low < item.full;
        }
    }

    Range DefaultRange(int metric)
    {
        switch (static_cast<Metric>(metric))
        {
        case Memory: case Gpu: return { 0, 100, 80, 95 };
        case CpuTemp: case DiskTemp: case BoardTemp: return { 30, 100, 75, 90 };
        case GpuTemp: return { 30, 100, 85, 95 };
        case BatteryTemp: return { 20, 60, 45, 55 };
        case Download: case Traffic: return { 0, 122070, 97656, 115966 };
        case Upload: return { 0, 12207, 9766, 11597 };
        case Metric::Frequency:
            return { 0, 6000, 5000, 5800 };
        case Metric::Power:
            return { 0, 500, 400, 450 };
        case Metric::Fan:
            return { 0, 6000, 3000, 5000 };
        default:
            return {};
        }
    }

    Design::Design()
    {
        for (int i = 0; i < MetricCount; ++i)
            ranges[static_cast<size_t>(i)] = DefaultRange(i);
    }

    bool ParseDashboard(const std::wstring& json, Dashboard& result)
    {
        if (json.empty())
        {
            result = Dashboard{};
            return true;
        }
        if (json.size() > MaxConfigChars)
            return false;
        // Leave room for the INI-safe encoding of literal brackets in strings.
        if (HasControl(json) || json.size() + std::count(json.begin(), json.end(), L'[') * 5 > MaxConfigChars)
            return false;

        JsonObject root;
        if (!JsonObject::TryParse(json.c_str(), root))
            return false;

        for (const auto& pair : root)
        {
            const auto keyText = pair.Key();
            const std::wstring key(keyText.data(), keyText.size());
            if (key != L"v" && key != L"spacing" && key != L"items")
                return false;
        }

        if (!root.HasKey(L"items") || !root.HasKey(L"v")) return false;
        const auto version = root.GetNamedValue(L"v");
        if (version.ValueType() != JsonValueType::Number || version.GetNumber() != 1) return false;
        Dashboard out;

        if (root.HasKey(L"spacing"))
        {
            const IJsonValue value = root.GetNamedValue(L"spacing");
            if (value.ValueType() != JsonValueType::Number || !IntegerInRange(value.GetNumber(), 0, 16))
                return false;
            out.spacing = static_cast<int>(value.GetNumber());
        }

        const IJsonValue value = root.GetNamedValue(L"items");
        if (value.ValueType() != JsonValueType::Array)
            return false;
        const JsonArray array = value.GetArray();
        const std::uint32_t count = array.Size();
        if (count < 1 || count > MaxRings)
            return false;
        out.items.clear();
        out.items.reserve(count);
        for (std::uint32_t i = 0; i < count; ++i)
        {
            const IJsonValue entry = array.GetAt(i);
            if (entry.ValueType() != JsonValueType::Object)
                return false;
            Design item;
            if (!ParseItem(entry.GetObject(), item))
                return false;
            out.items.push_back(std::move(item));
        }

        bool anyEnabled = false;
        for (const Design& item : out.items)
        {
            if (!HasContent(item)) return false;
            anyEnabled |= item.enabled;
        }
        if (!anyEnabled)
            return false;

        result = std::move(out);
        return true;
    }

    std::wstring FieldSchema()
    {
        JsonObject fields;
        for (const FieldMeta& meta : Fields())
        {
            JsonObject field;
            field.SetNamedValue(L"label", JsonValue::CreateStringValue(meta.label));
            field.SetNamedValue(L"type", JsonValue::CreateStringValue(KindName(meta.kind)));
            switch (meta.kind)
            {
            case Kind::Number:
                field.SetNamedValue(L"default", JsonValue::CreateNumberValue(meta.numberDefault));
                field.SetNamedValue(L"min", JsonValue::CreateNumberValue(meta.low));
                field.SetNamedValue(L"max", JsonValue::CreateNumberValue(meta.high));
                field.SetNamedValue(L"options", OptionsArray(meta.options));
                break;
            case Kind::Flag:
                field.SetNamedValue(L"default", JsonValue::CreateBooleanValue(meta.flagDefault));
                break;
            case Kind::Color:
                field.SetNamedValue(L"default", JsonValue::CreateStringValue(std::wstring()));
                break;
            case Kind::Text:
                field.SetNamedValue(L"default", JsonValue::CreateStringValue(std::wstring()));
                field.SetNamedValue(L"max", JsonValue::CreateNumberValue(meta.textLength));
                break;
            }
            fields.SetNamedValue(meta.id, field);
        }

        JsonArray ranges;
        for (int i = 0; i < MetricCount; ++i)
        {
            const Range range = DefaultRange(i);
            JsonArray entry;
            entry.Append(JsonValue::CreateNumberValue(range.min));
            entry.Append(JsonValue::CreateNumberValue(range.max));
            entry.Append(JsonValue::CreateNumberValue(range.warning));
            entry.Append(JsonValue::CreateNumberValue(range.critical));
            ranges.Append(entry);
        }

        JsonArray metrics;
        for (int i = 0; i < MetricCount; ++i)
            metrics.Append(JsonValue::CreateStringValue(kMetricNames[i]));

        JsonObject root;
        root.SetNamedValue(L"fields", fields);
        root.SetNamedValue(L"ranges", ranges);
        root.SetNamedValue(L"metrics", metrics);
        return root.Stringify().c_str();
    }

    Frame ExampleFrame(int scenario)
    {
        Frame frame;
        if (scenario == 3) return frame;
        frame.values = { PreviewCpu, PreviewMemory, 23, 56, 63, 28, 40, 41, 1536, 512, 2048,
            40, 80, 86, 2600, 18, PreviewMemory, 2100, 33, -1 };
        frame.network = Frame::Wireless;
        frame.input = L"zh";
        frame.audioName = L"Speakers";
        if (scenario == 1)
        {
            frame.charging = frame.plugged = true;
            frame.phase = 42;
            frame.values[Battery] = 64;
            frame.values[Power] = 28;
            frame.values[Cpu] = 12;
        }
        else if (scenario == 2)
        {
            frame.network = Frame::Offline;
            frame.values[Battery] = 12;
            frame.values[Cpu] = 93;
            frame.values[Download] = frame.values[Upload] = frame.values[Traffic] = 0;
            frame.values[Wifi] = -1;
            frame.saver = true;
        }
        else if (scenario == 5)
        {
            frame.network = Frame::Wired;
            frame.values[Wifi] = -1;
        }
        else if (scenario == 4)
        {
            frame.bluetoothAudio = true;
            frame.values[Volume] = 58;
            frame.audioName = L"Headphones";
            frame.devices = { { L"example:left", L"Headphones", 72, true, L"earbuds" },
                { L"example:right", L"Headphones", 86, true, L"earbuds" }, { L"example:case", L"Case", 46, true, L"earbuds" } };
        }
        return frame;
    }
}
