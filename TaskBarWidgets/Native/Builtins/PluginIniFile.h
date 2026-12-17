#pragma once
#include "PluginIniOptions.h"
#include <Windows.h>
#include <filesystem>
#include <stdexcept>

// The settings editor compares original bytes before replacing a file. The
// runtime uses the same checked read and tokenization without writing defaults.
namespace PluginIniOptions
{
    inline std::wstring FinalPath(HANDLE handle)
    {
        wchar_t path[32768];
        DWORD count = GetFinalPathNameByHandleW(handle, path, _countof(path), FILE_NAME_NORMALIZED);
        if (!count || count >= _countof(path)) throw std::runtime_error("Could not verify the plugin configuration path.");
        return std::wstring(path, count);
    }
    inline std::string ReadFileBytes(const std::wstring& path)
    {
        HANDLE input = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (input == INVALID_HANDLE_VALUE) throw std::runtime_error("The plugin configuration cannot be read.");
        HANDLE directory = INVALID_HANDLE_VALUE;
        try
        {
            BY_HANDLE_FILE_INFORMATION information{};
            LARGE_INTEGER size{};
            if (!GetFileInformationByHandle(input, &information) || (information.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))
                || !GetFileSizeEx(input, &size) || size.QuadPart < 0 || size.QuadPart > 256 * 1024)
                throw std::runtime_error("The plugin configuration format or size is unsupported.");
            const auto parent = std::filesystem::path(path).parent_path();
            directory = CreateFileW(parent.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
            if (directory == INVALID_HANDLE_VALUE || _wcsicmp(std::filesystem::path(FinalPath(input)).parent_path().c_str(), FinalPath(directory).c_str()) != 0)
                throw std::runtime_error("The plugin configuration is outside its allowed directory.");
            std::string bytes(static_cast<size_t>(size.QuadPart), '\0');
            DWORD read{};
            if (!ReadFile(input, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) || read != bytes.size())
                throw std::runtime_error("The plugin configuration could not be read completely.");
            CloseHandle(directory); CloseHandle(input);
            return bytes;
        }
        catch (...)
        {
            if (directory != INVALID_HANDLE_VALUE) CloseHandle(directory);
            CloseHandle(input); throw;
        }
    }

    inline std::wstring DecodeText(const std::string& value)
    {
        if (value.empty()) return {};
        const auto size = static_cast<int>(value.size());
        const bool utf8 = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), size, nullptr, 0) > 0;
        const UINT page = utf8 ? CP_UTF8 : CP_ACP;
        std::wstring result(value.size(), L'\0');
        const int count = MultiByteToWideChar(page, 0, value.data(), size, result.data(), size);
        result.resize(count);
        return result;
    }

    // A UTF-16 profile from an older Windows installation is readable but is
    // never silently transcoded on disk by the byte-preserving editor.
    inline std::string RuntimeBytes(const std::wstring& path)
    {
        std::string bytes;
        try { bytes = ReadFileBytes(path); }
        catch (const std::runtime_error&) { return {}; }
        if (!bytes.starts_with("\xff\xfe")) return bytes;
        if (bytes.size() % 2 != 0 || bytes.size() == 2) return {};
        std::wstring wide((bytes.size() - 2) / sizeof(wchar_t), L'\0');
        memcpy(wide.data(), bytes.data() + 2, bytes.size() - 2);
        const auto length = static_cast<int>(wide.size());
        std::string result(wide.size() * 3, '\0');
        const int count = WideCharToMultiByte(CP_UTF8, 0, wide.data(), length,
            result.data(), static_cast<int>(result.size()), nullptr, nullptr);
        result.resize(count);
        return result;
    }

    enum class Monitor { Battery, Power };

    // Missing-key compatibility is separate from the factory template. In
    // particular, a legacy battery file does not opt into charging animation.
    inline void CompleteMonitorOptions(std::string& bytes, Monitor monitor)
    {
        const auto ensure = [&](const char* key, const char* value) { EnsureValue(bytes, "config", key, value); };
        if (monitor == Monitor::Battery)
        {
            ensure("battery_type", "2");
            ensure("show_percent", "1");
            ensure("show_charging_animation", "0");
            return;
        }
        ValueToken first;
        const bool initial = !FindValue(bytes, "config", "settings_altered_counter", first) || first.value == "0";
        ensure("enable_cpu_monitor", initial ? "1" : "0");
        ensure("enable_gpu_monitor", initial ? "1" : "0");
        ensure("default_max_adaptive_decimal_places", "2");
        ensure("default_value_unit_space", "1");
        ensure("pwr_unit_str", "W");
        ensure("electric_capacity_unit_str", "Wh");
        ensure("electric_voltage_unit_str", "V");
        ensure("hour_unit_str", "H");
        ensure("minute_unit_str", "M");
        ensure("nan_str", "NaN");
    }

    class MonitorProfile
    {
    public:
        MonitorProfile(const std::wstring& directory, Monitor monitor)
            : bytes(RuntimeBytes((std::filesystem::path(directory) /
                (monitor == Monitor::Battery ? L"battery.ini" : L"power.ini")).wstring()))
        {
            CompleteMonitorOptions(bytes, monitor);
        }

        int Number(const char* key, int invalid = 0) const
        {
            int value{};
            return FindInteger(bytes, "config", key, value) ? value : invalid;
        }

        bool Flag(const char* key, bool missing = false) const
        {
            BooleanToken token;
            return FindBoolean(bytes, "config", key, token) ? token.value : Number(key, missing ? 1 : 0) != 0;
        }

        std::wstring Text(const char* key) const
        {
            ValueToken token;
            return FindValue(bytes, "config", key, token) ? DecodeText(token.value) : std::wstring{};
        }

    private:
        std::string bytes;
    };
}
