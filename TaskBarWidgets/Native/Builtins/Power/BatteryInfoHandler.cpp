#include "pch.h"
#include "BatteryInfoHandler.h"

namespace
{
    template<class Input, class Output>
    bool Query(HANDLE battery, DWORD operation, Input& input, Output& output)
    {
        DWORD bytes{};
        return DeviceIoControl(battery, operation, &input, sizeof(input), &output,
            sizeof(output), &bytes, nullptr) && bytes == sizeof(output);
    }
}

bool BatteryInfoHandler::OpenSystemBattery()
{
    const auto list = SetupDiGetClassDevsW(&GUID_DEVCLASS_BATTERY, nullptr, nullptr,
        DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (list == INVALID_HANDLE_VALUE) return false;
    std::unique_ptr<void, decltype(&SetupDiDestroyDeviceInfoList)> devices(list, SetupDiDestroyDeviceInfoList);
    for (DWORD index = 0; index < 100; ++index)
    {
        SP_DEVICE_INTERFACE_DATA interfaceData{ sizeof(SP_DEVICE_INTERFACE_DATA) };
        if (!SetupDiEnumDeviceInterfaces(list, nullptr, &GUID_DEVCLASS_BATTERY, index, &interfaceData))
        {
            if (GetLastError() == ERROR_NO_MORE_ITEMS) break;
            continue;
        }

        DWORD bytes{};
        SetupDiGetDeviceInterfaceDetailW(list, &interfaceData, nullptr, 0, &bytes, nullptr);
        if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || bytes < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W))
            continue;
        std::unique_ptr<void, decltype(&LocalFree)> buffer(LocalAlloc(LPTR, bytes), LocalFree);
        if (!buffer) continue;
        auto* path = static_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buffer.get());
        path->cbSize = sizeof(*path);
        if (!SetupDiGetDeviceInterfaceDetailW(list, &interfaceData, path, bytes, nullptr, nullptr)) continue;

        const auto handle = CreateFileW(path->DevicePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (handle == INVALID_HANDLE_VALUE) continue;
        decltype(battery) candidate(handle, CloseHandle);
        ULONG waitMs{};
        BATTERY_QUERY_INFORMATION query{};
        BATTERY_INFORMATION info{};
        query.InformationLevel = BatteryInformation;
        if (!Query(handle, IOCTL_BATTERY_QUERY_TAG, waitMs, query.BatteryTag) || !query.BatteryTag ||
            !Query(handle, IOCTL_BATTERY_QUERY_INFORMATION, query, info) ||
            !(info.Capabilities & BATTERY_SYSTEM_BATTERY) || (info.Capabilities & BATTERY_IS_SHORT_TERM))
            continue;

        battery = std::move(candidate);
        request.BatteryTag = query.BatteryTag;
        relative = (info.Capabilities & BATTERY_CAPACITY_RELATIVE) != 0;
        return true;
    }
    return false;
}

bool BatteryInfoHandler::ReadDetails(BATTERY_STATUS& detail)
{
    if (!battery && !OpenSystemBattery()) return false;
    if (Query(battery.get(), IOCTL_BATTERY_QUERY_STATUS, request, detail)) return true;
    // A changed battery invalidates its tag. Re-enumerate on the next poll.
    battery.reset();
    return false;
}

bool BatteryInfoHandler::Refresh(const SYSTEM_POWER_STATUS& status)
{
    const bool present = BatteryReadings::Present(status);
    if (!present) battery.reset();
    BATTERY_STATUS detail{};
    const bool current = present && ReadDetails(detail);
    const BatteryReadings::Sample next(status, current ? &detail : nullptr, relative);
    std::lock_guard lock(sampleMutex);
    sample = next;
    return current;
}

BatteryReadings::Sample BatteryInfoHandler::Snapshot() const
{
    std::lock_guard lock(sampleMutex);
    return sample;
}
