#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <setupapi.h>
#include <hidsdi.h>
#include <hidpi.h>
#include <devpkey.h>
#include <cfgmgr32.h>
#include <tlhelp32.h>
#include <bcrypt.h>
#include <fcntl.h>
#include <io.h>
#include <algorithm>
#include <atomic>
#include <charconv>
#include <string_view>
#include <condition_variable>
#include <deque>
#include <iostream>
#include <memory>
#include <mutex>
#include <thread>
#include "hidapi.h"
#include "tests/HidTrace.h"
#include "Protocol.h"
#include "Special.h"
#include "ExtraKeyboard.h"
#include "KeyboardAdvanced.h"
#include "HeadsetController.h"
#include "ExtraMouse.h"
#include "../Builtins/utilities/yyjson/yyjson.h"
#include "tests/SelfTests.h"

using namespace peripheral;
namespace
{
constexpr size_t MaxLine = 1024 * 1024;
constexpr size_t MaxDevices = 256;
struct Handle
{
    HANDLE value = INVALID_HANDLE_VALUE;
    explicit Handle(HANDLE h = INVALID_HANDLE_VALUE) : value(h) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
};
struct HidHandle
{
    hid_device* value = nullptr;
    explicit HidHandle(const std::string& path) : value(hid_open_path(path.c_str())) {}
    ~HidHandle() { if (value) hid_close(value); }
};
std::string Utf8(const std::wstring& text)
{
    if (text.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), int(text.size()), nullptr, 0, nullptr, nullptr);
    if (!n) return {};
    std::string result(n, 0);
    WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), int(text.size()), result.data(), n, nullptr, nullptr);
    return result;
}
std::wstring Wide(const std::string& text)
{
    int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), int(text.size()), nullptr, 0);
    if (!n) return {};
    std::wstring result(n, 0);
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), int(text.size()), result.data(), n);
    return result;
}
std::string Now()
{
    SYSTEMTIME t{}; GetSystemTime(&t);
    char value[40]{};
    std::snprintf(value, sizeof(value), "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds);
    return value;
}
using Json = std::unique_ptr<yyjson_doc, decltype(&yyjson_doc_free)>;
struct Response
{
    yyjson_mut_doc* doc = yyjson_mut_doc_new(nullptr);
    yyjson_mut_val* root = yyjson_mut_obj(doc);
    explicit Response(yyjson_val* requestId)
    {
        yyjson_mut_doc_set_root(doc, root);
        yyjson_mut_obj_add_int(doc, root, "version", 1);
        yyjson_mut_obj_add_val(doc, root, "requestId", requestId ? yyjson_val_mut_copy(doc, requestId) : yyjson_mut_null(doc));
    }
    ~Response() { yyjson_mut_doc_free(doc); }
    void String(yyjson_mut_val* object, const char* key, const std::string& value)
    { yyjson_mut_obj_add_strcpy(doc, object, key, value.c_str()); }
    bool Send()
    {
        size_t length = 0;
        char* json = yyjson_mut_write(doc, 0, &length);
        if (!json || length + 1 > MaxLine) { free(json); return false; }
        std::cout.write(json, std::streamsize(length)); std::cout.put('\n'); std::cout.flush(); free(json);
        return bool(std::cout);
    }
};
void Event(yyjson_val* id, const char* event, const std::string& identity)
{
    Response response(id); response.String(response.root, "event", event); response.String(response.root, "identity", identity);
    if (!response.Send()) ExitProcess(3);
}
struct Channel
{
    Candidate c;
    std::vector<StandardBattery> batteries;
    bool hasBattery = false;
};
std::vector<HIDP_VALUE_CAPS> Values(PHIDP_PREPARSED_DATA data, const HIDP_CAPS& caps, HIDP_REPORT_TYPE type)
{
    USHORT count = type == HidP_Feature ? caps.NumberFeatureValueCaps : caps.NumberInputValueCaps;
    if (!count || count > 1024) return {};
    std::vector<HIDP_VALUE_CAPS> values(count);
    if (HidP_GetValueCaps(type, values.data(), &count, data) != HIDP_STATUS_SUCCESS) return {};
    values.resize(count); return values;
}
bool IsBattery(const HIDP_VALUE_CAPS& f, LONG maximum = 100)
{
    USAGE usage = f.UsagePage == 6 ? 0x20 : f.UsagePage == 0x85 ? 0x64 : 0;
    return usage && !f.IsAlias && f.IsAbsolute && f.ReportCount == 1 && f.BitSize >= 7 && f.BitSize <= 32 &&
        !(f.BitField & 1) && (f.BitField & 2) && !f.Units && !f.UnitsExp &&
        f.LogicalMin == 0 && f.LogicalMax == maximum &&
        (f.IsRange ? f.Range.UsageMin <= usage && f.Range.UsageMax >= usage : f.NotRange.Usage == usage);
}
bool BatteryFlags04(const HIDP_VALUE_CAPS& f)
{
    // A 255 maximum is not a standard percentage. Only a specific
    // protocol that also verifies this field can interpret its bits.
    return f.ReportID == 4 && f.UsagePage == 6 && !f.IsRange && f.BitSize == 8 && IsBattery(f, 255);
}
std::string UsbParentSerial(const Candidate& c)
{
    // Use only a USB bus instance explicitly marked unique within its VID/PID.
    // HID serial strings can contain changing trailing bytes; never guess a prefix.
    HDEVINFO list = SetupDiCreateDeviceInfoList(nullptr, nullptr);
    if (list == INVALID_HANDLE_VALUE) return {};
    SP_DEVICE_INTERFACE_DATA iface{}; iface.cbSize = sizeof(iface);
    SP_DEVINFO_DATA info{}; info.cbSize = sizeof(info);
    DWORD required = 0; auto path = Wide(c.path);
    bool opened = SetupDiOpenDeviceInterfaceW(list, path.c_str(), 0, &iface) != FALSE;
    if (opened)
    {
        SetupDiGetDeviceInterfaceDetailW(list, &iface, nullptr, 0, &required, nullptr);
        if (required < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || required > 32768) opened = false;
        else
        {
            Bytes buffer(required); auto detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buffer.data());
            detail->cbSize = sizeof(*detail);
            opened = SetupDiGetDeviceInterfaceDetailW(list, &iface, detail, required, nullptr, &info) != FALSE;
        }
    }
    SetupDiDestroyDeviceInfoList(list);
    if (!opened || !info.DevInst) return {};
    char prefix[40]{};
    std::snprintf(prefix, sizeof(prefix), "usb\\vid_%04x&pid_%04x\\", c.vid, c.pid);
    DEVINST node = info.DevInst;
    for (unsigned depth = 0; depth < 8; ++depth)
    {
        wchar_t instance[MAX_DEVICE_ID_LEN]{};
        if (CM_Get_Device_IDW(node, instance, MAX_DEVICE_ID_LEN, 0) != CR_SUCCESS) return {};
        auto id = Utf8(instance);
        if (LowerAscii(id).rfind(prefix, 0) == 0)
        {
            DWORD caps = 0, size = sizeof(caps), type = 0;
            if (CM_Get_DevNode_Registry_PropertyW(node, CM_DRP_CAPABILITIES, &type, &caps, &size, 0) != CR_SUCCESS ||
                !(caps & CM_DEVCAP_UNIQUEID)) return {};
            auto serial = id.substr(strlen(prefix));
            if (serial.size() < 4 || serial.size() > 128 ||
                std::any_of(serial.begin(), serial.end(), [](unsigned char ch) { return ch <= 0x20 || ch >= 0x7f; })) return {};
            return serial;
        }
        DEVINST parent = 0;
        if (CM_Get_Parent(&parent, node, 0) != CR_SUCCESS) return {};
        node = parent;
    }
    return {};
}
bool Metadata(Channel& ch)
{
    auto path = Wide(ch.c.path);
    if (path.empty()) return false;
    Handle handle(CreateFileW(path.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr));
    if (handle.value == INVALID_HANDLE_VALUE) return false;
    HIDD_ATTRIBUTES attributes{}; attributes.Size = sizeof(attributes);
    if (!HidD_GetAttributes(handle.value, &attributes)) return false;
    if ((ch.c.vid && ch.c.vid != attributes.VendorID) || (ch.c.pid && ch.c.pid != attributes.ProductID)) return false;
    ch.c.vid = attributes.VendorID; ch.c.pid = attributes.ProductID; ch.c.revision = attributes.VersionNumber;
    PHIDP_PREPARSED_DATA data = nullptr;
    if (!HidD_GetPreparsedData(handle.value, &data)) return false;
    HIDP_CAPS caps{};
    bool valid = HidP_GetCaps(data, &caps) == HIDP_STATUS_SUCCESS;
    if (valid)
    {
        ch.c.page = caps.UsagePage; ch.c.usage = caps.Usage;
        ch.c.input = caps.InputReportByteLength; ch.c.output = caps.OutputReportByteLength; ch.c.feature = caps.FeatureReportByteLength;
        ch.c.pointer = ch.c.page == 1 && ch.c.usage == 2;
        ch.c.keyboard = ch.c.page == 1 && ch.c.usage == 6;
        ch.c.kind = StandardKind(ch.c.page, ch.c.usage);
        ch.batteries.clear();
        ch.c.batteryFlags04 = false;
        for (auto type : {HidP_Feature, HidP_Input})
        {
            unsigned length = type == HidP_Feature ? ch.c.feature : ch.c.input;
            if (!length || length > 4096) continue;
            for (const auto& f : Values(data, caps, type))
            {
                if (type == HidP_Input && BatteryFlags04(f)) ch.c.batteryFlags04 = true;
                if (!IsBattery(f)) continue;
                AddStandardBattery(ch.batteries, type == HidP_Feature ? Report::Feature : Report::Input,
                    f.UsagePage, f.LinkCollection, f.ReportID, f.BitSize);
            }
        }
        ch.hasBattery = !ch.batteries.empty() && ch.batteries.size() <= 8;
        ch.c.standard = ch.hasBattery && ch.c.kind != "unknown";
    }
    HidD_FreePreparsedData(data);
    if (!valid) return false;
    ch.c.serial.clear();
    ch.c.hidSerial.clear();
    ch.c.usbProduct.clear();
    wchar_t product[256]{};
    if (HidD_GetProductString(handle.value, product, sizeof(product))) ch.c.usbProduct = Utf8(product);
    wchar_t serial[256]{};
    if (HidD_GetSerialNumberString(handle.value, serial, sizeof(serial)))
    {
        auto value = Utf8(serial);
        bool meaningful = value.size() >= 4 && value.size() < 256 &&
            std::any_of(value.begin(), value.end(), [](char ch) { return ch != '0' && ch != ' ' && ch != '-'; });
        if (meaningful) ch.c.serial = value;
    }
    ch.c.uniqueSerial = ch.c.bluetoothVendor == BluetoothVendor::None ? UsbParentSerial(ch.c) : std::string{};
    if (ch.c.vid == 0x0b05 && (ch.c.pid == 0x1a83 || ch.c.pid == 0x1a85) && ch.c.bluetoothVendor == BluetoothVendor::None)
    { ch.c.hidSerial = ch.c.serial; ch.c.serial = ch.c.uniqueSerial; }
    // Discovery and validation must inspect the same layout, including
    // known devices that fall back to a standard battery collection.
    if (ch.c.bluetoothVendor == BluetoothVendor::None ? NeedsDescriptor(ch.c.vid, ch.c.pid) : headset_controller::KnownBluetoothInput(ch.c))
    {
        ch.c.layout = {};
        HidHandle hid(ch.c.path);
        if (hid.value)
        {
            Bytes bytes(HID_API_MAX_REPORT_DESCRIPTOR_SIZE);
            int count = hid_get_report_descriptor(hid.value, bytes.data(), bytes.size());
            if (count > 0) { bytes.resize(count); ch.c.layout = ParseDescriptor(bytes); }
        }
    }
    return true;
}
std::wstring Property(HDEVINFO list, SP_DEVINFO_DATA& info, DWORD key)
{
    wchar_t text[2048]{}; DWORD type = 0, required = 0;
    if (!SetupDiGetDeviceRegistryPropertyW(list, &info, key, &type, reinterpret_cast<PBYTE>(text), sizeof(text) - sizeof(wchar_t), &required)) return {};
    if (type == REG_MULTI_SZ)
        for (size_t i = 0; i + 1 < required / sizeof(wchar_t); ++i) if (!text[i]) text[i] = ' ';
    return text;
}
std::string Container(HDEVINFO list, SP_DEVINFO_DATA& info)
{
    GUID id{}; DEVPROPTYPE type = 0; DWORD required = 0;
    if (!SetupDiGetDevicePropertyW(list, &info, &DEVPKEY_Device_ContainerId, &type, reinterpret_cast<PBYTE>(&id), sizeof(id), &required, 0) ||
        type != DEVPROP_TYPE_GUID || IsEqualGUID(id, GUID_NULL)) return {};
    wchar_t value[40]{};
    if (!StringFromGUID2(id, value, int(std::size(value)))) return {};
    return LowerAscii(Utf8(value));
}
bool ParsePath(Candidate& c)
{
    const std::string_view path = c.path;
    const auto hex = [](std::string_view text, unsigned digits, unsigned& value) {
        if (text.size() < digits) return false;
        const auto end = text.data() + digits;
        auto parsed = std::from_chars(text.data(), end, value, 16);
        return parsed.ec == std::errc{} && parsed.ptr == end;
    };
    c.mi = -1;
    c.bluetoothVendor = BluetoothVendor::None;
    // BTHENUM uses a 16-bit source and BTHLEDEVICE uses 8 bits. The
    // following four digits are the vendor ID, not the source prefix.
    constexpr std::string_view classic = R"(\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&)";
    constexpr std::string_view energy = R"(\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&)";
    const bool le = path.find(energy) == 0;
    if (le || path.find(classic) == 0)
    {
        auto fields = path.substr(le ? energy.size() : classic.size());
        fields = fields.substr(0, fields.find('#'));
        const auto length = le ? 2u : 4u;
        unsigned source = 0;
        if (!hex(fields, length, source) || (source != 1 && source != 2)) return false;
        fields.remove_prefix(length);
        if (!hex(fields, 4, c.vid) || fields.substr(4, 5) != "_pid&" || !hex(fields.substr(9), 4, c.pid) ||
            (fields.size() > 13 && fields[13] != '_' && fields[13] != '&') ||
            fields.find("&mi_") != fields.npos || !c.vid) return false;
        c.bluetoothVendor = source == 1 ? BluetoothVendor::Sig : BluetoothVendor::Usb;
        return true;
    }
    const auto field = [&](std::string_view token, unsigned digits, unsigned& value) {
        auto at = path.find(token);
        return at != path.npos && hex(path.substr(at + token.size()), digits, value);
    };
    unsigned mi = 0;
    if (!field("vid_", 4, c.vid) || !field("pid_", 4, c.pid)) return false;
    if (field("&mi_", 2, mi)) c.mi = int(mi);
    return true;
}
bool Excluded(const std::set<std::string>& excluded, const Candidate& c)
{
    if (excluded.count(c.identity) || excluded.count(c.path) || excluded.count("hid-path:v1|" + c.path) ||
        excluded.count("pnp-path:v1|" + c.path)) return true;
    if (!c.transportPath.empty() && (excluded.count(c.transportPath) ||
        excluded.count("hid-path:v1|" + c.transportPath) || excluded.count("pnp-path:v1|" + c.transportPath))) return true;
    for (const auto& identity : excluded)
    {
        auto at = identity.find("|channel=");
        if (at != std::string::npos && identity.substr(at + 9) == c.path) return true;
    }
    return false;
}
std::vector<Channel> Discover(yyjson_val* requestId, const std::set<std::string>& excluded, const std::vector<Channel>& previous,
    std::set<std::string>* retired = nullptr)
{
    Event(requestId, "progress", "pnp:hid-enumeration");
    GUID hidGuid{}; HidD_GetHidGuid(&hidGuid);
    HDEVINFO list = SetupDiGetClassDevsW(&hidGuid, nullptr, nullptr, DIGCF_DEVICEINTERFACE | DIGCF_PRESENT);
    if (list == INVALID_HANDLE_VALUE) throw std::runtime_error("hid-enumeration-failed");
    std::vector<Channel> channels;
    for (DWORD index = 0; index < 4096; ++index)
    {
        SP_DEVICE_INTERFACE_DATA iface{}; iface.cbSize = sizeof(iface);
        if (!SetupDiEnumDeviceInterfaces(list, nullptr, &hidGuid, index, &iface))
        {
            if (GetLastError() != ERROR_NO_MORE_ITEMS) { SetupDiDestroyDeviceInfoList(list); throw std::runtime_error("hid-enumeration-incomplete"); }
            break;
        }
        DWORD size = 0;
        SetupDiGetDeviceInterfaceDetailW(list, &iface, nullptr, 0, &size, nullptr);
        if (size < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || size > 32768) continue;
        std::vector<unsigned char> buffer(size);
        auto detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buffer.data()); detail->cbSize = sizeof(*detail);
        SP_DEVINFO_DATA info{}; info.cbSize = sizeof(info);
        if (!SetupDiGetDeviceInterfaceDetailW(list, &iface, detail, size, nullptr, &info)) continue;
        Channel ch;
        ch.c.path = LowerAscii(Utf8(detail->DevicePath));
        if (!ParsePath(ch.c)) continue;
        if (Excluded(excluded, ch.c)) continue;
        Event(requestId, "progress", "hid-path:v1|" + ch.c.path);
        // HIDClass publishes collection usages as hardware IDs. Some drivers
        // also expose a system alias in compatible IDs. Neither grants a vendor query.
        const bool known = ch.c.bluetoothVendor == BluetoothVendor::None ? KnownIdentity(ch.c.vid, ch.c.pid)
            : headset_controller::KnownBluetoothInput(ch.c);
        if (!known && !StandardCandidate(LowerAscii(Utf8(Property(list, info, SPDRP_HARDWAREID)))) &&
            !StandardCandidate(LowerAscii(Utf8(Property(list, info, SPDRP_COMPATIBLEIDS))))) continue;
        ch.c.physical = Container(list, info);
        if (ch.c.physical.empty()) continue; // No name/index identity fallback.
        ch.c.name = Utf8(Property(list, info, SPDRP_FRIENDLYNAME));
        if (ch.c.name.empty()) ch.c.name = Utf8(Property(list, info, SPDRP_DEVICEDESC));
        ch.c.identity = CanonicalIdentity(ch.c);
        if (!Metadata(ch))
        {
            auto old = std::find_if(previous.begin(), previous.end(), [&](const auto& cached) {
                return cached.c.path == ch.c.path && cached.c.physical == ch.c.physical;
            });
            if (old != previous.end()) ch.c = old->c;
            ch.c.presentUnreadable = true;
        }
        // Generic interfaces without a declared battery are not inventory rows.
        if (!known && !ch.c.standard) continue;
        channels.push_back(std::move(ch));
        if (channels.size() > MaxDevices) { SetupDiDestroyDeviceInfoList(list); throw std::runtime_error("too-many-hid-candidates"); }
    }
    SetupDiDestroyDeviceInfoList(list);
    for (auto& main : channels)
    {
        auto& c = main.c;
        if (c.presentUnreadable || c.vid != 0x0b05 || (c.pid != 0x1ace && c.pid != 0x1ad0) || c.mi != 2 ||
            c.page != 0xff00 || c.usage != 1 || c.input != 64 || c.output != 64 ||
            !c.layout.Has(Report::Input, 2, 64) || !c.layout.Has(Report::Output, 2, 64)) continue;
        c.transportPath.clear();
        unsigned count = 0;
        for (const auto& peer : channels)
        {
            const auto& p = peer.c;
            if (p.presentUnreadable || p.physical != c.physical || p.vid != c.vid || p.pid != c.pid || p.revision != c.revision ||
                p.mi != 2 || p.page != 0xff02 || p.usage != 1 || p.input != 64 || p.output != 64 || p.path == c.path ||
                !p.layout.Has(Report::Input, 1, 64) || !p.layout.Has(Report::Output, 1, 64) ||
                (c.pid == 0x1ace && (p.path.find("mi_02&col01") == std::string::npos || c.path.find("mi_02&col02") == std::string::npos))) continue;
            c.transportPath = p.path; ++count;
        }
        if (count != 1) c.transportPath.clear();
    }
    std::vector<Candidate> candidates;
    for (auto& ch : channels)
    {
        if (ch.c.presentUnreadable) { candidates.push_back(ch.c); continue; }
        // This shared receiver endpoint used to be advertised as a mouse without
        // a paired mouse identity. Retire only its exact, re-enumerated old key.
        if (retired && ch.c.vid == 0x0b05 && ch.c.pid == 0x1ace && ch.c.mi == 2 &&
            ch.c.page == 0xff01 && ch.c.usage == 1 && ch.c.input == 64 && ch.c.output == 64 &&
            ch.c.path.find("mi_02&col03") != std::string::npos &&
            ch.c.layout.Has(Report::Input, 3, 64) && ch.c.layout.Has(Report::Output, 3, 64))
        {
            auto legacy = ch.c; legacy.protocol = Protocol::Rog; legacy.adapter.clear(); legacy.unit.clear();
            retired->insert(CanonicalIdentity(legacy));
        }
        bool mouse = ch.c.pointer, keyboard = ch.c.keyboard;
        for (const auto& peer : channels) if (peer.c.physical == ch.c.physical)
        { mouse |= peer.c.pointer; keyboard |= peer.c.keyboard; }
        ch.c.pointer = mouse; ch.c.keyboard = keyboard;
        Event(requestId, "progress", "hid-path:v1|" + ch.c.path);
        AttachSerialTransport(ch.c);
        Classify(ch.c); candidates.push_back(ch.c);
    }
    SelectUnique(candidates);
    for (size_t i = 0; i < channels.size(); ++i)
    {
        if (!channels[i].c.presentUnreadable) channels[i].c = std::move(candidates[i]);
    }
    Event(requestId, "progress", "pnp:special-enumeration");
    for (auto& candidate : DiscoverSpecial(excluded, [&](const std::string& path) { Event(requestId, "progress", path); }))
    {
        if (channels.size() >= MaxDevices) throw std::runtime_error("too-many-hid-candidates");
        if (!Excluded(excluded, candidate)) { Channel ch; ch.c = std::move(candidate); channels.push_back(std::move(ch)); }
    }
    // Composite keyboard/mouse/audio input collections are not battery devices.
    // Explicit saved identities can still receive an unavailable read response.
    channels.erase(std::remove_if(channels.begin(), channels.end(), [&](const auto& ch) {
        return ch.c.protocol == Protocol::None || Excluded(excluded, ch.c);
    }), channels.end());
    for (auto& channel : channels) if (channel.c.adapter == "rog_omni_keyboard")
    {
        const auto old = std::find_if(previous.begin(), previous.end(), [&](const auto& cached) {
            return cached.c.identity == channel.c.identity && cached.c.adapter == channel.c.adapter;
        });
        if (old != previous.end() && !old->c.name.empty() && old->c.name != "ROG Omni keyboard")
            channel.c.name = old->c.name;
    }
    return channels;
}
bool Revalidate(const Channel& channel, decltype(&Metadata) inspect = Metadata)
{
    Channel fresh; fresh.c = channel.c; fresh.c.layout = {}; fresh.c.standard = false;
    if (!inspect(fresh)) return false;
    fresh.c.pointer |= channel.c.pointer; fresh.c.keyboard |= channel.c.keyboard;
    Classify(fresh.c);
    return fresh.c.protocol == channel.c.protocol && fresh.c.adapter == channel.c.adapter && fresh.c.mi == channel.c.mi && fresh.c.page == channel.c.page &&
        fresh.c.usage == channel.c.usage && fresh.c.serial == channel.c.serial && fresh.c.revision == channel.c.revision && fresh.c.input == channel.c.input &&
        fresh.c.output == channel.c.output && fresh.c.feature == channel.c.feature && fresh.c.layout.bytes == channel.c.layout.bytes &&
        (channel.c.protocol != Protocol::Standard || (fresh.hasBattery && fresh.batteries == channel.batteries));
}
std::optional<Reading> ReadStandard(const Channel& channel)
{
    auto path = Wide(channel.c.path);
    Handle handle(CreateFileW(path.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr));
    if (handle.value == INVALID_HANDLE_VALUE) return {};
    PHIDP_PREPARSED_DATA data = nullptr;
    if (!HidD_GetPreparsedData(handle.value, &data)) return {};
    const std::unique_ptr<_HIDP_PREPARSED_DATA, decltype(&HidD_FreePreparsedData)> descriptors(data, HidD_FreePreparsedData);
    return StandardSample(channel.batteries, [&](Report type, unsigned reportId)
    {
        Bytes bytes(type == Report::Feature ? channel.c.feature : channel.c.input, 0);
        if (bytes.empty()) return bytes;
        bytes[0] = static_cast<unsigned char>(reportId);
        const auto received = type == Report::Feature ? HidD_GetFeature(handle.value, bytes.data(), ULONG(bytes.size())) :
            HidD_GetInputReport(handle.value, bytes.data(), ULONG(bytes.size()));
        if (!received) bytes.clear();
        return bytes;
    }, [&](Report type, unsigned page, unsigned link, Bytes& bytes) -> std::optional<unsigned>
    {
        ULONG value = 0;
        const auto view = type == Report::Feature ? HidP_Feature : HidP_Input;
        if (HidP_GetUsageValue(view, USAGE(page), USHORT(link), page == 6 ? 0x20 : 0x64, &value,
            descriptors.get(), reinterpret_cast<PCHAR>(bytes.data()), ULONG(bytes.size())) != HIDP_STATUS_SUCCESS) return {};
        return value;
    });
}
bool Drain(hid_device* handle, unsigned length)
{
    Bytes bytes(std::max(length, 65u));
    for (unsigned i = 0; i < 32; ++i)
    {
        int count = hid_read_timeout(handle, bytes.data(), bytes.size(), 1);
        if (count < 0) return false;
        if (!count) return true;
    }
    return false;
}
std::optional<Reading> Exchange(hid_device* hid, const Candidate& c, unsigned field, bool send)
{
    Query q = BatteryQuery(c, field);
    if (q.packet.empty() && q.transport != Transport::Passive) return {};
    Bytes previous;
    bool dock = c.protocol == Protocol::Razer && c.vid == 0x1532 && c.pid == 0x00a4;
    bool freshnessObserved = false;
    if (dock)
    {
        previous.assign(91, 0);
        if (hid_get_feature_report(hid, previous.data(), previous.size()) != 91) return {};
    }
    if (send && !q.packet.empty())
    {
        int count = -1;
        if (q.transport == Transport::Feature) count = hid_send_feature_report(hid, q.packet.data(), q.packet.size());
        else if (q.transport == Transport::ControlOutput)
        {
            auto path = Wide(c.path);
            Handle h(CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr));
            if (h.value != INVALID_HANDLE_VALUE && HidD_SetOutputReport(h.value, q.packet.data(), ULONG(q.packet.size()))) count = int(q.packet.size());
        }
        else count = hid_write(hid, q.packet.data(), q.packet.size());
        if (count != int(q.packet.size())) return {};
    }
    ULONGLONG end = GetTickCount64() + q.waitMs;
    unsigned featureAttempts = 0;
    const bool fastFeature = c.protocol == Protocol::Razer && c.vid == 0x1532 && c.pid == 0x00e6 && !c.input;
    do
    {
        Bytes bytes(std::max(q.replyLength, 65u), 0);
        int count = 0;
        if (q.transport == Transport::Feature)
        {
            if (++featureAttempts > (fastFeature ? 40u : 4u)) break;
            if (fastFeature && featureAttempts == 21 &&
                hid_send_feature_report(hid, q.packet.data(), q.packet.size()) != int(q.packet.size())) return {};
            Sleep(fastFeature ? 5 : c.protocol == Protocol::Razer ? 100 : 30);
            bytes.resize(q.replyLength); bytes[0] = q.packet[0];
            count = hid_get_feature_report(hid, bytes.data(), bytes.size());
        }
        else count = hid_read_timeout(hid, bytes.data(), bytes.size(), 40);
        if (count < 0) return {};
        if (!count) continue;
        bytes.resize(count);
        if (dock && bytes.size() == 91)
        {
            unsigned crc = 0; for (unsigned i = 3; i < 89; ++i) crc ^= bytes[i];
            bool related = bytes[0] == 0 && bytes[2] == q.packet[2] && bytes[9] == 0 && crc == bytes[89] &&
                std::equal(bytes.begin() + 3, bytes.begin() + 9, q.packet.begin() + 3);
            freshnessObserved |= related && (bytes != previous || bytes[1] == 0 || bytes[1] == 1);
            if (!freshnessObserved) continue;
        }
        if (auto reading = Decode(c, bytes, field)) return reading;
    } while (GetTickCount64() < end);
    return {};
}
class Hidpp
{
    hid_device* hid;
    ULONGLONG deadline = GetTickCount64() + 18000;
    unsigned tag = 0;
    std::function<void()> progress;
    bool longOnly = false;
public:
    explicit Hidpp(hid_device* handle, std::function<void()> update = {}) : hid(handle), progress(std::move(update)) {}
#ifdef PERIPHERAL_HID_TRACE
    Bytes DiagnoseC547Ping() { longOnly = true; return Call(1, 0, 1, {0, 0, 0x35}); }
#endif
    Bytes Call(unsigned target, unsigned feature, unsigned function, Bytes params = {})
    {
        if (GetTickCount64() >= deadline || !Drain(hid, 20)) return {};
        if (progress) progress();
        const bool firstCall = tag == 0;
        tag = tag % 15 + 1;
        unsigned address = (function << 4) | tag;
        Bytes request{0x10, static_cast<unsigned char>(target), static_cast<unsigned char>(feature), static_cast<unsigned char>(address)};
        params.resize(3); request.insert(request.end(), params.begin(), params.end());
        if (longOnly) { request[0] = 0x11; request.resize(20); }
        if (hid_write(hid, request.data(), request.size()) != int(request.size())) return {};
        // C547's cold first ping took 1585 ms. Give it 2.5 seconds without
        // lengthening every empty-slot probe or changing reply correlation.
        unsigned wait = firstCall && feature == 0 && function == 1 ? 2500 : 350;
        ULONGLONG end = std::min(deadline, GetTickCount64() + wait);
        while (GetTickCount64() < end)
        {
            Bytes bytes(64); int count = hid_read_timeout(hid, bytes.data(), bytes.size(), 20);
            if (count < 0) return {}; bytes.resize(std::max(count, 0));
            if (HidppReplyMatches(bytes, target, feature, address)) return Bytes(bytes.begin() + 4, bytes.end());
            if (bytes.size() >= 6 && bytes[1] == target && (bytes[2] == 0x8f || bytes[2] == 0xff) &&
                bytes[3] == feature && bytes[4] == address) return {};
        }
        return {};
    }
    unsigned FeatureIndex(unsigned target, unsigned feature)
    {
        Bytes body = Call(target, 0, 0, {static_cast<unsigned char>(feature >> 8), static_cast<unsigned char>(feature)});
        return body.empty() ? 0 : body[0];
    }
    std::vector<std::pair<Candidate, std::optional<Reading>>> Read(const Candidate& receiver, bool readBattery = true)
    {
        // One worker thread owns this process-local cache. Only names confirmed
        // against the hardware unit/model key enter it; receiver PID is not a model.
        static std::map<std::string, std::string> names;
        longOnly = !receiver.layout.Has(Report::Output, 0x10, 7);
        auto results = ReadHidppUnits(receiver, [&](unsigned target, unsigned feature, unsigned function, Bytes params) {
            return Call(target, feature, function, std::move(params));
        }, readBattery, &names);
        if (results.empty() && !receiver.unit.empty())
        {
            auto cached = names.find(receiver.unit);
            if (cached != names.end())
            { auto device = receiver; device.name = cached->second; results.push_back({std::move(device), std::nullopt}); }
        }
        return results;
    }
};
std::vector<std::pair<Candidate, std::optional<Reading>>> ReadRazerDock(
    hid_device* handle, const Candidate& receiver, bool readBattery, const std::function<void()>& progress)
{
    const ULONGLONG deadline = GetTickCount64() + 12000;
    // A local high-resolution wait avoids missing the short control-response
    // window while another installed application streams RGB updates. It does
    // not change the system timer resolution or the device's lighting settings.
    Handle pollTimer(CreateWaitableTimerExW(nullptr, nullptr, 0x00000002, TIMER_ALL_ACCESS));
    const auto pause = [&] {
        LARGE_INTEGER due{}; due.QuadPart = -20000;
        if (pollTimer.value && SetWaitableTimer(pollTimer.value, &due, 0, nullptr, nullptr, FALSE))
            WaitForSingleObject(pollTimer.value, 25);
        else Sleep(1);
    };
    return ReadRazerDockUnits(receiver, [&](unsigned transaction, unsigned commandClass, unsigned command, unsigned size) {
        Bytes request(91); request[2] = static_cast<unsigned char>(transaction);
        request[6] = static_cast<unsigned char>(size); request[7] = static_cast<unsigned char>(commandClass);
        request[8] = static_cast<unsigned char>(command);
        for (unsigned i = 3; i < 89; ++i) request[89] ^= request[i];
        for (unsigned attempt = 0; attempt < 3 && GetTickCount64() < deadline; ++attempt)
        {
            if (progress) progress();
            if (hid_send_feature_report(handle, request.data(), request.size()) != 91) return Bytes{};
            const ULONGLONG end = std::min(deadline, GetTickCount64() + 200);
            while (GetTickCount64() < end)
            {
                Bytes reply(91);
                if (hid_get_feature_report(handle, reply.data(), reply.size()) != 91) return Bytes{};
                // The protocol validator checks the known response fields and
                // their checksum; RGB traffic can reuse the unused tail bytes.
                if (RazerDockPayload(reply, command)) return reply;
                pause();
            }
        }
        return Bytes{};
    }, readBattery);
}
std::optional<Reading> Read(Channel& channel, yyjson_val* id, std::set<std::string>& initialized, std::string& failure)
{
    auto& c = channel.c;
    auto fail = [&](const char* reason) -> std::optional<Reading> { failure = reason; return {}; };
    failure = "no-valid-battery-reply";
    if (c.presentUnreadable) return fail("metadata-unavailable");
    if (c.protocol == Protocol::None || c.identityOnly) return fail("identity-only");
    Event(id, "progress", c.identity);
    if (c.protocol == Protocol::OHub || c.protocol == Protocol::Gaia)
        return ReadSpecial(c, [&] { Event(id, "progress", c.identity); });
    Event(id, "progress", "hid-path:v1|" + c.path);
    if (!Revalidate(channel)) return fail("endpoint-revalidation-failed");
    if (IsSpecial(c.protocol)) return ReadSpecial(c, [&] { Event(id, "progress", "hid-path:v1|" + c.path); });
    if (c.protocol == Protocol::ExtraKeyboard)
        return extra_keyboard::Read(c, [&] { Event(id, "progress", "hid-path:v1|" + c.path); });
    if (c.protocol == Protocol::KeyboardAdvanced)
        return keyboard_advanced::Read(c, [&] { Event(id, "progress", "hid-path:v1|" + c.path); });
    if (c.protocol == Protocol::HeadsetController)
        return headset_controller::Read(c, [&] { Event(id, "progress", "hid-path:v1|" + c.path); }, [&] {
            return BeginInitialization(initialized, c.identity, [&] { Event(id, "initialized", c.identity); });
        });
    if (c.protocol == Protocol::ExtraMouse)
        return extra_mouse::Read(c, [&] { Event(id, "progress", "hid-path:v1|" + c.path); });
    if (c.protocol == Protocol::Standard) return ReadStandard(channel);
    HidHandle hid(c.path); if (!hid.value) return fail("endpoint-open-failed");
    if (c.protocol == Protocol::Hidpp) return {}; // Routed separately: one receiver can return multiple units.
    bool once = OnceOnly(c.protocol), send = true;
    if (once)
    {
        if (!initialized.count(c.identity) && initialized.size() >= 4096) return fail("initialization-limit");
        send = BeginInitialization(initialized, c.identity, [&] { Event(id, "initialized", c.identity); });
    }
    auto query = BatteryQuery(c);
    // Feature reports use a control transfer and need no interrupt-input queue.
    // Feature-only collections can reject ReadFile even though GetFeature works.
    if (RequiresInputDrain(query.transport) && !Drain(hid.value, c.input)) return fail("input-drain-failed");
    return CollectSamples(query, failure, [&](unsigned field, unsigned round)
    {
        Event(id, "progress", "hid-path:v1|" + c.path);
        return Exchange(hid.value, c, field, send && (!once || !round));
    });
}
bool IsHeadsetOrControllerReceiver(const Candidate& c)
{
    // Admit already checks the exact IDs and report layout. These USB HID
    // routes can report a disconnected peer while the receiver remains readable.
    if (c.protocol != Protocol::HeadsetController || c.path.rfind(R"(\\?\hid#vid_)", 0) != 0) return false;
    const auto& a = c.adapter;
    return a == "sony_b0" || a == "atk_n9v2" || a == "mchose_v9turbo" || a == "vgn_siren" || a == "aula_g9" ||
        a == "hecate_g5max" || a == "hecate_gx03" || a == "moondrop_gm" || a == "cloud_flight2" ||
        a == "blackshark2020" || (a == "blackshark_v3_pro" && c.pid == 0x101b) ||
        (a == "sony_ds4" && c.pid == 0x0ba0 && c.input == 64);
}
void Device(Response& response, yyjson_mut_val* devices, const Candidate& c, const std::optional<Reading>& reading, bool discovery, bool extensions = false)
{
    auto d = response.doc; auto item = yyjson_mut_obj(d); yyjson_mut_arr_append(devices, item);
    response.String(item, "identity", c.identity);
    const bool genericName = c.name.empty() || c.name == "Razer mouse" || c.name == "HID peripheral";
    const auto name = genericName && !c.usbProduct.empty() ? c.usbProduct : c.name.empty() ? "HID peripheral" : c.name;
    response.String(item, "name", name);
    yyjson_mut_obj_add_int(d, item, "nameQuality", (c.protocol == Protocol::Hidpp || c.protocol == Protocol::RazerDock) && !c.unit.empty() ? 50 :
        c.adapter == "rog_omni_keyboard" ? (name == "ROG Omni keyboard" ? 10 : 50) : genericName ? (c.usbProduct.empty() ? 0 : 40) : 30);
    yyjson_mut_obj_add_int(d, item, "kindQuality", c.protocol == Protocol::Standard ? 10 : 40);
    auto evidence = yyjson_mut_obj(d); yyjson_mut_obj_add_val(d, item, "identityEvidence", evidence);
    response.String(evidence, "endpointPath", c.path);
    response.String(evidence, "containerId", c.protocol == Protocol::Gaia ? "" : c.physical);
    response.String(evidence, "bluetoothAddress", c.protocol == Protocol::Gaia ? c.physical : "");
    // Receiver identities never become target serials. HID++ has a separately
    // queried hardware unit/model identity, stable across receiver slots.
    response.String(evidence, "unitId", c.unit);
    response.String(evidence, "unitScope", c.unit.empty() ? "" : c.protocol == Protocol::RazerDock ? "razer:paired-pid-serial" : "logitech:hidpp-unit-model");
    const bool targetContainer = c.protocol != Protocol::Hidpp && c.protocol != Protocol::RazerDock && c.adapter != "rog_omni_keyboard";
    yyjson_mut_obj_add_bool(d, evidence, "containerIsDevice", targetContainer);
    const bool targetSerial = targetContainer && c.unit.empty() && !c.uniqueSerial.empty();
    response.String(evidence, "uniqueSerial", targetSerial ? c.uniqueSerial : "");
    response.String(evidence, "serialScope", targetSerial ? SerialScope(c) : "");
    auto legacy = LegacyIdentities(c);
    if (!legacy.empty())
    {
        auto aliases = yyjson_mut_arr(d); yyjson_mut_obj_add_val(d, item, "legacyIdentities", aliases);
        for (const auto& alias : legacy) yyjson_mut_arr_add_strcpy(d, aliases, alias.c_str());
    }
    if (c.protocol == Protocol::Hidpp || c.protocol == Protocol::RazerDock)
    {
        yyjson_mut_obj_add_bool(d, item, "receiverProbe", c.unit.empty());
        if (!c.unit.empty())
        {
            Candidate parent = c; parent.unit.clear();
            response.String(item, "discoveryParentIdentity", CanonicalIdentity(parent));
        }
    }
    bool wireless = (c.protocol == Protocol::Hidpp && c.pid == 0xc547) || c.protocol == Protocol::RazerDock ||
        (c.protocol == Protocol::Razer && c.vid == 0x1532 && c.pid == 0x00e6) || c.adapter == "blackshark_v2_hs" ||
        IsHeadsetOrControllerReceiver(c) || c.adapter == "rog_omni_keyboard" ||
        (c.adapter == "rog_azoth_x" && (c.pid == 0x1a85 || c.pid == 0x1c25));
    response.String(item, "kind", c.kind);
    response.String(item, "connection", c.bluetoothVendor != BluetoothVendor::None ? "bluetooth" :
        c.wired ? "usb" : wireless ? "wireless" : "unknown");
    response.String(item, "state", reading ? reading->state : c.presentUnreadable ? "unavailable" : c.protocol == Protocol::None || c.identityOnly ? "unsupported" : "unavailable");
    response.String(item, "source", c.adapter.empty() ? ProtocolName(c.protocol) : c.adapter);
    if (c.adapter == "rog_omni_keyboard")
    {
        yyjson_mut_obj_add_bool(d, item, "modelIdentityConfirmed", reading && !reading->peer.empty());
        if (reading && !reading->peer.empty()) response.String(item, "modelIdentity", reading->peer);
    }
    response.String(item, "compatibility", c.protocol == Protocol::None || c.identityOnly ||
        ((c.protocol == Protocol::Hidpp || c.protocol == Protocol::RazerDock) && c.unit.empty()) ? "identityOnly" : c.protocol == Protocol::OHub ? "extension" : "implemented");
    yyjson_mut_obj_add_bool(d, item, "canRead", c.protocol != Protocol::None && !c.identityOnly && !c.presentUnreadable && (c.protocol != Protocol::OHub || extensions));
    auto batteries = yyjson_mut_arr(d); yyjson_mut_obj_add_val(d, item, "batteries", batteries);
    // Standard HID returns one complete set. Keep missing slots so the next
    // successful field cannot be mistaken for a different battery.
    const bool completeSet = c.protocol == Protocol::Standard && reading && reading->components.size() > 1 &&
        std::any_of(reading->components.begin(), reading->components.end(),
            [](const Reading& part) { return part.percentage.has_value(); });
    auto battery = [&](const Reading& value) {
        if (!completeSet && !value.percentage && value.levelText.empty() && !value.charging) return;
        auto b = yyjson_mut_obj(d); yyjson_mut_arr_append(batteries, b);
        response.String(b, "role", value.role);
        yyjson_mut_obj_add_val(d, b, "percentage", value.percentage ? yyjson_mut_int(d, *value.percentage) : yyjson_mut_null(d));
        yyjson_mut_obj_add_val(d, b, "levelText", value.levelText.empty() ? yyjson_mut_null(d) : yyjson_mut_strcpy(d, value.levelText.c_str()));
        yyjson_mut_obj_add_bool(d, b, "estimated", value.estimated);
        yyjson_mut_obj_add_val(d, b, "charging", value.charging ? yyjson_mut_bool(d, *value.charging) : yyjson_mut_null(d));
    };
    if (!discovery && reading)
    {
        if (reading->components.empty()) battery(*reading);
        else for (const auto& component : reading->components) battery(component);
    }
    if (yyjson_mut_arr_size(batteries)) response.String(item, "updatedAt", Now());
    else yyjson_mut_obj_add_val(d, item, "updatedAt", yyjson_mut_null(d));
}
bool StandardFallbackTest()
{
    // The earlier Ultimate 2 input report has no vendor battery byte. A standard
    // battery on this same collection is still readable and must be revalidated.
    const auto describe = [](Channel& ch) {
        ch.c.input = 12; ch.c.feature = 2;
        ch.c.page = 1; ch.c.usage = 5;
        ch.c.layout.valid = true;
        ch.c.layout.bytes = {{{Report::Input, 1}, 12}, {{Report::Feature, 2}, 2}};
        AddStandardBattery(ch.batteries, Report::Feature, 6, 0, 2, 8);
        ch.hasBattery = ch.c.standard = true;
        return true;
    };
    Channel ch;
    ch.c.path = R"(\\?\hid#vid_2dc8&pid_6011&mi_01#fixture)";
    ch.c.physical = "fixture";
    if (!ParsePath(ch.c) || !NeedsDescriptor(ch.c.vid, ch.c.pid) || !describe(ch) ||
        Classify(ch.c) != Protocol::Standard || !Revalidate(ch, describe)) return false;
    // A valid second field must not move into the first battery's slot on the wire.
    Response response(nullptr);
    auto devices = yyjson_mut_arr(response.doc);
    Reading partial;
    partial.components.resize(2);
    partial.components[0].role = "battery 1";
    partial.components[1].role = "battery 2";
    partial.components[1].percentage = 0;
    Device(response, devices, ch.c, partial, false);
    auto parts = yyjson_mut_obj_get(yyjson_mut_arr_get_first(devices), "batteries");
    if (yyjson_mut_arr_size(parts) != 2 ||
        !yyjson_mut_equals_str(yyjson_mut_obj_get(yyjson_mut_arr_get_first(parts), "role"), "battery 1") ||
        !yyjson_mut_is_null(yyjson_mut_obj_get(yyjson_mut_arr_get_first(parts), "percentage")) ||
        !yyjson_mut_equals_str(yyjson_mut_obj_get(yyjson_mut_arr_get_last(parts), "role"), "battery 2") ||
        !yyjson_mut_is_int(yyjson_mut_obj_get(yyjson_mut_arr_get_last(parts), "percentage")) ||
        yyjson_mut_get_int(yyjson_mut_obj_get(yyjson_mut_arr_get_last(parts), "percentage")) != 0) return false;
    partial.components[1].percentage.reset();
    Device(response, devices, ch.c, partial, false);
    auto invalid = yyjson_mut_arr_get_last(devices);
    if (yyjson_mut_arr_size(yyjson_mut_obj_get(invalid, "batteries")) != 0 ||
        !yyjson_mut_is_null(yyjson_mut_obj_get(invalid, "updatedAt"))) return false;
    ch.c.layout.bytes[{Report::Feature, 2}] = 3;
    if (Revalidate(ch, describe)) return false;
    ch.c.layout.bytes[{Report::Feature, 2}] = 2;
    ch.batteries.clear();
    return !Revalidate(ch, describe);
}
bool ReceiverConnectionTests()
{
    auto check = [](const Candidate& c, const char* expected) {
        Response response(nullptr);
        auto devices = yyjson_mut_arr(response.doc);
        Reading offline; offline.state = "disconnected";
        Device(response, devices, c, offline, false);
        auto item = yyjson_mut_arr_get_first(devices);
        return yyjson_mut_equals_str(yyjson_mut_obj_get(item, "connection"), expected) &&
            yyjson_mut_equals_str(yyjson_mut_obj_get(item, "state"), "disconnected") &&
            yyjson_mut_get_bool(yyjson_mut_obj_get(item, "canRead")) &&
            yyjson_mut_arr_size(yyjson_mut_obj_get(item, "batteries")) == 0;
    };
    Candidate c;
    c.physical = "fixture"; c.page = 0xff90; c.usage = 1;
    c.input = c.output = 64; c.layout.valid = true;
    c.layout.bytes = {{{Report::Input, 0x55}, 64}, {{Report::Output, 0x55}, 64}};
    for (auto path : {R"(\\?\hid#vid_373b&pid_1262&mi_00#fixture)", R"(\\?\hid#vid_373b&pid_12d6&mi_00#fixture)",
        R"(\\?\hid#vid_3837&pid_600a&mi_00#fixture)"})
    {
        c.path = path;
        if (!ParsePath(c) || Classify(c) != Protocol::HeadsetController || !check(c, "wireless")) return false;
    }
    c.wired = true;
    if (!check(c, "usb")) return false;
    c.wired = false;
    c.path = R"(\\?\hid#vid_291d&pid_385d&mi_00#fixture)";
    c.usbProduct = "V9 PRO"; c.revision = 3;
    if (!ParsePath(c) || Classify(c) != Protocol::HeadsetController || !check(c, "unknown")) return false;

    const std::string classic = R"(\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&)";
    const std::string energy = R"(\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&)";
    for (const auto& path : {classic + "00010171_pid&0419#node", classic + "00021949_pid&0419&col02#node",
            energy + "010171_pid&0419_rev&0101&col01#node", energy + "021949_pid&0419#node"})
    {
        Candidate luna;
        luna.path = path;
        if (!ParsePath(luna) || luna.pid != 0x0419 || luna.mi != -1 || !headset_controller::KnownBluetoothInput(luna)) return false;
        luna.physical = "fixture"; luna.page = 1; luna.usage = 5; luna.input = 64;
        luna.layout.valid = true; luna.layout.bytes = {{{Report::Input, 4}, 2}};
        if (Classify(luna) != Protocol::HeadsetController || luna.adapter != "amazon_luna" || !check(luna, "bluetooth")) return false;
        luna.layout.bytes.clear();
        if (Classify(luna) != Protocol::None) return false;
    }
    for (const auto& path : {classic + "00030171_pid&0419#node", classic + "010171_pid&0419#node",
            energy + "00010171_pid&0419#node", energy + "020171_pid&0419f#node", energy + "02zzzz_pid&0419#node",
            energy + "021949&mi_02_pid&0419#node", energy + "021949_pid&0419&mi_01#node"})
    {
        Candidate invalid; invalid.path = path;
        if (ParsePath(invalid)) return false;
    }
    Candidate xbox;
    xbox.path = classic + "0002045e_pid&02fd&col01#controller";
    if (!ParsePath(xbox) || !headset_controller::KnownBluetoothInput(xbox)) return false;
    HIDP_VALUE_CAPS strength{};
    strength.ReportID = 4; strength.UsagePage = 6; strength.NotRange.Usage = 0x20;
    strength.ReportCount = 1; strength.BitSize = 8; strength.BitField = 2;
    strength.LogicalMax = 255; strength.IsAbsolute = TRUE;
    xbox.physical = "fixture"; xbox.page = 1; xbox.usage = 5; xbox.input = 16;
    xbox.layout.valid = true; xbox.layout.bytes = {{{Report::Input, 1}, 16}, {{Report::Input, 4}, 2}};
    xbox.batteryFlags04 = BatteryFlags04(strength);
    if (IsBattery(strength) || Classify(xbox) != Protocol::HeadsetController ||
        xbox.adapter != "xbox_bt" || !check(xbox, "bluetooth")) return false;
    strength.LogicalMax = 100;
    xbox.batteryFlags04 = BatteryFlags04(strength);
    if (!IsBattery(strength) || Classify(xbox) != Protocol::None) return false;
    xbox.standard = true;
    if (Classify(xbox) != Protocol::Standard) return false;
    strength.LogicalMax = 255; strength.NotRange.Usage = 0x21;
    if (BatteryFlags04(strength)) return false;
    auto controller = [&](const std::string& path, unsigned report, unsigned bytes, const char* adapter) {
        Candidate pad; pad.path = path; pad.physical = "fixture";
        pad.page = 1; pad.usage = 5; pad.input = bytes;
        pad.layout.valid = true; pad.layout.bytes = {{{Report::Input, report}, bytes}};
        return ParsePath(pad) && headset_controller::KnownBluetoothInput(pad) && Classify(pad) == Protocol::HeadsetController &&
            pad.adapter == adapter && check(pad, "bluetooth");
    };
    if (!controller(classic + "0002054c_pid&0ce6#node", 0x31, 78, "sony_dualsense") ||
        !controller(classic + "0002054c_pid&05c4#node", 0x11, 78, "sony_ds4") ||
        !controller(energy + "022dc8_pid&6011#node", 1, 34, "eightbitdo_input") ||
        !controller(classic + "00020f0d_pid&0196#node", 0, 25, "hori_steam") ||
        !controller(classic + "0002057e_pid&2009#node", 0x30, 49, "nintendo_bt")) return false;
    Candidate wrongBus;
    wrongBus.physical = "fixture"; wrongBus.page = 1; wrongBus.usage = 5; wrongBus.input = 64;
    wrongBus.layout.valid = true; wrongBus.layout.bytes = {{{Report::Input, 4}, 2}};
    for (const auto& path : {classic + "00020171_pid&0419#node", energy + "011949_pid&0419#node",
            std::string(R"(\\?\hid#vid_1949&pid_0419#node)")})
    {
        wrongBus.path = path;
        if (!ParsePath(wrongBus) || headset_controller::KnownBluetoothInput(wrongBus) || Classify(wrongBus) != Protocol::None) return false;
    }
    // A USB vendor route cannot opt in just because a Bluetooth HID shares the IDs.
    c.path = energy + "02373b_pid&1262#node";
    if (!ParsePath(c) || Classify(c) != Protocol::None) return false;
    c.standard = true; c.page = 1; c.usage = 2;
    if (Classify(c) != Protocol::Standard || !check(c, "bluetooth")) return false;

    Candidate sony;
    sony.physical = "fixture"; sony.page = 0xff01; sony.usage = 0x20; sony.input = 8;
    sony.layout.valid = true; sony.layout.bytes = {{{Report::Input, 0xb0}, 8}};
    for (auto path : {R"(\\?\hid#vid_054c&pid_0d5e&mi_03#fixture)", R"(\\?\hid#vid_12ba&pid_0035&mi_01#fixture)",
        R"(\\?\hid#vid_12ba&pid_0050&mi_01#fixture)"})
    {
        sony.path = path;
        if (!ParsePath(sony) || Classify(sony) != Protocol::HeadsetController || !check(sony, "wireless")) return false;
    }

    Candidate shark;
    shark.physical = "fixture"; shark.page = 0xff14; shark.usage = 1;
    shark.input = shark.output = 64; shark.layout.valid = true;
    shark.layout.bytes = {{{Report::Input, 2}, 64}, {{Report::Output, 2}, 64}};
    shark.path = R"(\\?\hid#vid_1532&pid_101b&mi_05#fixture)";
    if (!ParsePath(shark) || Classify(shark) != Protocol::HeadsetController || !check(shark, "wireless")) return false;
    shark.path = R"(\\?\hid#vid_1532&pid_0577&mi_05#fixture)";
    if (!ParsePath(shark) || Classify(shark) != Protocol::HeadsetController || !check(shark, "unknown")) return false;

    Candidate pad;
    pad.physical = "fixture"; pad.page = 1; pad.usage = 5; pad.input = 64;
    pad.layout.valid = true; pad.layout.bytes = {{{Report::Input, 1}, 64}};
    pad.path = R"(\\?\hid#vid_054c&pid_0ba0#fixture)";
    if (!ParsePath(pad) || Classify(pad) != Protocol::HeadsetController || !check(pad, "wireless")) return false;
    pad.path = R"(\\?\hid#vid_054c&pid_05c4#fixture)";
    if (!ParsePath(pad) || Classify(pad) != Protocol::HeadsetController || !check(pad, "unknown")) return false;
    pad.path = R"(\\?\hid#bth&vid_054c&pid_0ba0#fixture)";
    pad.input = 78; pad.layout.bytes = {{{Report::Input, 0x11}, 78}};
    return ParsePath(pad) && Classify(pad) == Protocol::HeadsetController && check(pad, "unknown");
}
void Diagnostic(Response& response, yyjson_mut_val* diagnostics, const Candidate& c, const char* state, const std::string& reason)
{
    auto entry = yyjson_mut_obj(response.doc); yyjson_mut_arr_append(diagnostics, entry);
    response.String(entry, "identity", c.identity);
    response.String(entry, "path", c.path);
    response.String(entry, "protocol", c.adapter.empty() ? ProtocolName(c.protocol) : c.adapter);
    response.String(entry, "state", state); response.String(entry, "reason", reason);
    yyjson_mut_obj_add_uint(response.doc, entry, "vid", c.vid); yyjson_mut_obj_add_uint(response.doc, entry, "pid", c.pid);
    yyjson_mut_obj_add_uint(response.doc, entry, "usagePage", c.page); yyjson_mut_obj_add_uint(response.doc, entry, "usage", c.usage);
    yyjson_mut_obj_add_uint(response.doc, entry, "input", c.input); yyjson_mut_obj_add_uint(response.doc, entry, "output", c.output);
    yyjson_mut_obj_add_uint(response.doc, entry, "feature", c.feature);
}
bool StringArray(yyjson_val* value, std::set<std::string>& result, size_t maximum)
{
    if (!value) return true;
    if (!yyjson_is_arr(value) || yyjson_arr_size(value) > maximum) return false;
    size_t index, count; yyjson_val* item;
    yyjson_arr_foreach(value, index, count, item)
    {
        if (!yyjson_is_str(item) || !yyjson_get_len(item) || yyjson_get_len(item) > 8192 ||
            strlen(yyjson_get_str(item)) != yyjson_get_len(item)) return false;
        result.emplace(yyjson_get_str(item));
    }
    return true;
}
bool ValidId(yyjson_val* id)
{
    return id && (yyjson_is_int(id) || (yyjson_is_str(id) && yyjson_get_len(id) > 0 && yyjson_get_len(id) <= 128 &&
        strlen(yyjson_get_str(id)) == yyjson_get_len(id)));
}
void Process(const std::string& line, std::vector<Channel>& channels, std::set<std::string>& initialized)
{
    Json document(yyjson_read(line.data(), line.size(), 0), yyjson_doc_free);
    auto root = document ? yyjson_doc_get_root(document.get()) : nullptr;
    auto id = yyjson_obj_get(root, "requestId");
    Response response(ValidId(id) ? id : nullptr);
    auto devices = yyjson_mut_arr(response.doc); yyjson_mut_obj_add_val(response.doc, response.root, "devices", devices);
    auto diagnostics = yyjson_mut_arr(response.doc); yyjson_mut_obj_add_val(response.doc, response.root, "diagnostics", diagnostics);
    std::string error;
    try
    {
        auto version = yyjson_obj_get(root, "version"), operation = yyjson_obj_get(root, "operation");
        auto extensions = yyjson_obj_get(root, "vendorExtensionsEnabled");
        std::set<std::string> keys, ids, attempts, excluded;
        size_t index, count; yyjson_val *key, *value;
        bool duplicates = false;
        if (yyjson_is_obj(root)) yyjson_obj_foreach(root, index, count, key, value)
            if (!keys.insert(yyjson_get_str(key)).second) duplicates = true;
        if (!yyjson_is_obj(root) || duplicates || !yyjson_is_int(version) || yyjson_get_int(version) != 1 || !ValidId(id) ||
            !yyjson_is_str(operation) || (extensions && !yyjson_is_bool(extensions)) ||
            !StringArray(yyjson_obj_get(root, "deviceIds"), ids, MaxDevices) ||
            !StringArray(yyjson_obj_get(root, "excludedIdentities"), excluded, 4096) ||
            !StringArray(yyjson_obj_get(root, "attemptedInitializations"), attempts, 4096)) throw std::runtime_error("invalid-request");
        std::string op(yyjson_get_str(operation), yyjson_get_len(operation));
        // The extension flag never permits unknown IDs or configuration/firmware commands.
        if (op == "discover")
        {
            std::set<std::string> retired;
            channels = Discover(id, excluded, channels, &retired);
            auto removed = yyjson_mut_arr(response.doc);
            yyjson_mut_obj_add_val(response.doc, response.root, "retiredIdentities", removed);
            for (const auto& identity : retired) yyjson_mut_arr_add_strcpy(response.doc, removed, identity.c_str());
            for (const auto& ch : channels)
            {
                Device(response, devices, ch.c, {}, true, extensions && yyjson_get_bool(extensions));
                Diagnostic(response, diagnostics, ch.c, ch.c.presentUnreadable ? "unavailable" : "matched",
                    ch.c.presentUnreadable ? "metadata-unavailable" : "descriptor-match");
            }
        }
        else if (op == "read" || op == "identify")
        {
            bool identifying = op == "identify";
            if (identifying) for (const auto& identity : ids)
            {
                auto rootChannel = std::find_if(channels.begin(), channels.end(), [&](const auto& ch) { return ch.c.identity == identity; });
                if (rootChannel == channels.end() ||
                    (rootChannel->c.protocol != Protocol::Hidpp && rootChannel->c.protocol != Protocol::RazerDock) || !rootChannel->c.unit.empty())
                    throw std::runtime_error("invalid-identify-target");
            }
            for (const auto& attempt : attempts) if (initialized.size() < 4096) initialized.insert(attempt);
            std::set<std::string> emitted;
            for (const auto& identity : ids)
            {
                if (excluded.count(identity)) continue;
                auto found = std::find_if(channels.begin(), channels.end(), [&](const auto& ch) { return ch.c.identity == identity; });
                std::optional<Channel> routed;
                if (found == channels.end())
                {
                    for (const auto& rootChannel : channels)
                    {
                        if ((rootChannel.c.protocol != Protocol::Hidpp && rootChannel.c.protocol != Protocol::RazerDock) || rootChannel.c.presentUnreadable) continue;
                        std::string prefix = rootChannel.c.identity + "|unit=";
                        if (identity.rfind(prefix, 0) != 0) continue;
                        std::string unit = identity.substr(prefix.size());
                        if (rootChannel.c.protocol == Protocol::Hidpp ? !ValidHidppUnitIdentity(unit) : !ValidRazerDockUnitIdentity(unit)) continue;
                        routed = rootChannel; routed->c.unit = unit; routed->c.identity = identity;
                        routed->c.name = rootChannel.c.protocol == Protocol::Hidpp ? "Logitech HID++ device" : "Razer Basilisk V4 Pro";
                        if (rootChannel.c.protocol == Protocol::RazerDock) routed->c.kind = "mouse";
                        break;
                    }
                }
                if (found == channels.end())
                {
                    if (!routed)
                    {
                        Candidate unknown; unknown.identity = identity; Device(response, devices, unknown, {}, false);
                        Diagnostic(response, diagnostics, unknown, "unavailable", "endpoint-not-found"); continue;
                    }
                }
                Channel active = routed ? *routed : *found;
                if (Excluded(excluded, active.c)) continue;
                if ((active.c.protocol == Protocol::Hidpp || active.c.protocol == Protocol::RazerDock) && !active.c.presentUnreadable)
                {
                    Event(id, "progress", "hid-path:v1|" + active.c.path);
                    std::vector<std::pair<Candidate, std::optional<Reading>>> results;
                    std::string failure = "endpoint-revalidation-failed";
                    if (Revalidate(active))
                    {
                        HidHandle handle(active.c.path);
                        failure = "endpoint-open-failed";
                        if (handle.value)
                        {
                            const auto progress = [&] { Event(id, "progress", "hid-path:v1|" + active.c.path); };
                            results = active.c.protocol == Protocol::Hidpp ? Hidpp(handle.value, progress).Read(active.c, !identifying) :
                                ReadRazerDock(handle.value, active.c, !identifying, progress);
                            failure = active.c.protocol == Protocol::Hidpp ? "hidpp-unit-unconfirmed" : "razer-dock-unit-unconfirmed";
                        }
                    }
                    if (results.empty())
                    {
                        Device(response, devices, active.c, {}, false);
                        Diagnostic(response, diagnostics, active.c, "unavailable", failure);
                    }
                    for (const auto& result : results)
                        if (!Excluded(excluded, result.first) && emitted.insert(result.first.identity).second)
                        {
                            Device(response, devices, result.first, result.second, false);
                            if (!identifying && !result.second)
                                Diagnostic(response, diagnostics, result.first, "unavailable", active.c.protocol == Protocol::Hidpp ? "hidpp-battery-unconfirmed" : "razer-dock-battery-unconfirmed");
                        }
                    continue;
                }
                if (active.c.protocol == Protocol::OHub && (!extensions || !yyjson_get_bool(extensions)))
                {
                    Device(response, devices, active.c, {}, false);
                    Diagnostic(response, diagnostics, active.c, "unavailable", "vendor-extension-disabled"); continue;
                }
                std::string failure;
                auto reading = Read(active, id, initialized, failure);
                if (reading)
                {
                    auto name = keyboard_advanced::ConfirmedModelName(active.c, *reading);
                    if (name.empty() && active.c.adapter == "rog_omni_keyboard" && !reading->peer.empty())
                        name = "ROG Omni keyboard";
                    if (!name.empty())
                    {
                        active.c.name = name;
                        if (found != channels.end()) found->c.name = name;
                    }
                }
                Device(response, devices, active.c, reading, false, extensions && yyjson_get_bool(extensions));
                if (!reading) Diagnostic(response, diagnostics, active.c, "unavailable", failure);
            }
        }
        else throw std::runtime_error("unknown-operation");
    }
    catch (const std::exception& exception) { error = exception.what(); }
    response.String(response.root, "error", error);
    auto attempts = yyjson_mut_arr(response.doc); yyjson_mut_obj_add_val(response.doc, response.root, "initialized", attempts);
    for (const auto& identity : initialized) yyjson_mut_arr_add_strcpy(response.doc, attempts, identity.c_str());
    if (!response.Send()) ExitProcess(3);
}
int InspectHid()
{
    auto all = hid_enumerate(0, 0);
    for (auto item = all; item; item = item->next)
    {
        if (item->vendor_id != 0x0b05 && !(item->vendor_id == 0x046d && item->product_id == 0xc547) &&
            item->vendor_id != 0x1532) continue;
        Channel ch; ch.c.path = LowerAscii(item->path); ParsePath(ch.c);
        bool metadata = Metadata(ch);
        Response r(nullptr); auto d = r.doc; auto o = r.root;
        r.String(o, "path", ch.c.path); r.String(o, "product", ch.c.usbProduct); r.String(o, "serial", ch.c.serial);
        yyjson_mut_obj_add_bool(d, o, "metadata", metadata);
        yyjson_mut_obj_add_uint(d, o, "vid", ch.c.vid); yyjson_mut_obj_add_uint(d, o, "pid", ch.c.pid);
        yyjson_mut_obj_add_int(d, o, "mi", ch.c.mi); yyjson_mut_obj_add_uint(d, o, "page", ch.c.page);
        yyjson_mut_obj_add_uint(d, o, "usage", ch.c.usage); yyjson_mut_obj_add_uint(d, o, "revision", ch.c.revision);
        yyjson_mut_obj_add_uint(d, o, "input", ch.c.input); yyjson_mut_obj_add_uint(d, o, "output", ch.c.output);
        yyjson_mut_obj_add_uint(d, o, "feature", ch.c.feature);
        HidHandle h(ch.c.path);
        if (h.value)
        {
            Bytes descriptor(HID_API_MAX_REPORT_DESCRIPTOR_SIZE);
            int n = hid_get_report_descriptor(h.value, descriptor.data(), descriptor.size());
            if (n > 0)
            {
                descriptor.resize(n); ch.c.layout = ParseDescriptor(descriptor);
                std::string hex; const char* digits = "0123456789abcdef";
                for (auto b : descriptor) { hex += digits[b >> 4]; hex += digits[b & 15]; }
                r.String(o, "descriptor", hex);
            }
        }
        auto reports = yyjson_mut_arr(d); yyjson_mut_obj_add_val(d, o, "reports", reports);
        for (const auto& [key, length] : ch.c.layout.bytes)
        {
            auto report = yyjson_mut_obj(d); yyjson_mut_arr_append(reports, report);
            r.String(report, "type", key.first == Report::Input ? "input" : key.first == Report::Output ? "output" : "feature");
            yyjson_mut_obj_add_uint(d, report, "id", key.second); yyjson_mut_obj_add_uint(d, report, "length", length);
        }
        r.Send();
    }
    hid_free_enumeration(all); return 0;
}
bool ActualParent(DWORD pid)
{
    if (!pid || pid == GetCurrentProcessId()) return false;
    Handle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
    PROCESSENTRY32W entry{}; entry.dwSize = sizeof(entry);
    if (!Process32FirstW(snapshot.value, &entry)) return false;
    do { if (entry.th32ProcessID == GetCurrentProcessId()) return entry.th32ParentProcessID == pid; }
    while (Process32NextW(snapshot.value, &entry));
    return false;
}
#ifdef PERIPHERAL_HID_TRACE
int DiagnoseC547Ping()
{
    hid_trace::enabled = true;
    for (const auto& channel : Discover(nullptr, {}, {}))
    {
        const auto& c = channel.c;
        if (c.protocol != Protocol::Hidpp || c.vid != 0x046d || c.pid != 0xc547 || !Revalidate(channel)) continue;
        HidHandle handle(c.path); if (!handle.value) return 1;
        auto start = GetTickCount64();
        auto body = Hidpp(handle.value).DiagnoseC547Ping();
        Response response(nullptr);
        yyjson_mut_obj_add_uint(response.doc, response.root, "elapsedMs", GetTickCount64() - start);
        bool valid = body.size() >= 3 && body[0] >= 2 && body[2] == 0x35;
        yyjson_mut_obj_add_bool(response.doc, response.root, "validPing", valid);
        if (valid) yyjson_mut_obj_add_uint(response.doc, response.root, "protocolMajor", body[0]);
        response.Send(); return valid ? 0 : 1;
    }
    return 1;
}
#endif
}

int wmain(int argc, wchar_t** argv)
{
    if (argc == 2 && std::wstring(argv[1]) == L"--self-test")
    {
        if (!StandardFallbackTest()) { std::cerr << "Peripheral probe selftest failed: standard fallback\n"; return 1; }
        if (!ReceiverConnectionTests()) { std::cerr << "Peripheral probe selftest failed: receiver connection\n"; return 1; }
        return RunPeripheralSelfTests();
    }
    if (argc == 2 && std::wstring(argv[1]) == L"--inspect-hid") return InspectHid();
#ifdef PERIPHERAL_HID_TRACE
    hid_trace::ConfigureFile();
    if (argc == 2 && std::wstring(argv[1]) == L"--diagnose-c547-ping") return DiagnoseC547Ping();
    if (argc == 4 && std::wstring(argv[3]) == L"--trace-hid") { hid_trace::enabled = true; --argc; }
#endif
    if (argc != 3 || std::wstring(argv[1]) != L"--parent-pid") return 2;
    wchar_t* end = nullptr; unsigned long parentPid = wcstoul(argv[2], &end, 10);
    if (!end || *end || !ActualParent(parentPid) || GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE ||
        GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    Handle parent(OpenProcess(SYNCHRONIZE, FALSE, parentPid));
    if (!parent.value) return 2;
    _setmode(_fileno(stdin), _O_BINARY); _setmode(_fileno(stdout), _O_BINARY);
    Handle eof(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!eof.value) return 2;
    std::thread([pidHandle = parent.value, eofHandle = eof.value] {
        HANDLE handles[] = {pidHandle, eofHandle};
        WaitForMultipleObjects(2, handles, FALSE, INFINITE); ExitProcess(0);
    }).detach();
    std::mutex mutex; std::condition_variable ready; std::deque<std::string> lines;
    std::thread([&] {
        std::string line; char buffer[4096]; DWORD count = 0;
        while (ReadFile(GetStdHandle(STD_INPUT_HANDLE), buffer, sizeof(buffer), &count, nullptr) && count)
            for (DWORD i = 0; i < count; ++i)
            {
                if (buffer[i] == '\n')
                {
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    { std::lock_guard<std::mutex> lock(mutex); if (lines.size() >= 1) ExitProcess(4); lines.push_back(std::move(line)); line.clear(); }
                    ready.notify_one();
                }
                else { if (line.size() + 2 > MaxLine) ExitProcess(4); line.push_back(buffer[i]); }
            }
        SetEvent(eof.value); // Also terminates a blocked metadata/driver call.
    }).detach();
    std::vector<Channel> channels; std::set<std::string> initialized;
    for (;;)
    {
        std::string line;
        { std::unique_lock<std::mutex> lock(mutex); ready.wait(lock, [&] { return !lines.empty(); }); line = std::move(lines.front()); lines.pop_front(); }
#ifdef PERIPHERAL_HID_TRACE
        hid_trace::Request(line.c_str());
#endif
        Process(line, channels, initialized);
#ifdef PERIPHERAL_HID_TRACE
        hid_trace::Flush();
#endif
    }
}
