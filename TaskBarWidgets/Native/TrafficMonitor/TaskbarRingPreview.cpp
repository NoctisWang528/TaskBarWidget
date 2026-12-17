// TaskBarWidgets.RingPreview.dll
// In-process bridge that shares the native ring brush and field schema with the
// WinUI settings page. UI/Settings/RingPreview.cs loads this DLL only from the
// application directory; no separate process or live sampling is involved.
//
// The exported C ABI is noexcept. Width/length/index are validated before any
// allocation or GDI+ work, the GDI+ session is started once and shut down by the
// exported RingPreview_Shutdown entry point, and no GDI+ or WinRT object outlives
// a call.
#include "TaskbarStatusRing.h"
#include <windows.h>
#include <objbase.h>
#include <gdiplus.h>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <new>
#include <string>

#pragma comment(lib, "gdiplus.lib")
#pragma comment(lib, "ole32.lib")

namespace
{
    // GDI+ is started once and shut down by RingPreview_Shutdown, which the UI
    // calls from AppDomain.CurrentDomain.ProcessExit. Shutdown must not run from
    // DllMain or a static destructor, so no static object owns GdiplusShutdown.
    // TaskbarStatusRing::Image creates and destroys its GDI+ objects inside each
    // Update call, so no GDI+ object survives a call.
    ULONG_PTR g_gdiplusToken = 0;
    bool g_gdiplusStarted = false;

    // GDI+ objects are not thread-safe. The settings page is the only consumer,
    // so a single lock keeps lifetime and ordering simple. All GDI+ access below
    // happens while this lock is held.
    std::mutex& RenderLock()
    {
        static std::mutex lock;
        return lock;
    }

    // Caller must hold RenderLock.
    bool EnsureGdiPlus() noexcept
    {
        if (g_gdiplusStarted) return true;
        Gdiplus::GdiplusStartupInput input{};
        const Gdiplus::Status status = Gdiplus::GdiplusStartup(&g_gdiplusToken, &input, nullptr);
        g_gdiplusStarted = (status == Gdiplus::Ok);
        return g_gdiplusStarted;
    }

    // HRESULT-style results. Zero means success.
    constexpr int OkResult = 0;                       // S_OK
    constexpr int InvalidArgumentResult = 0x80070057; // E_INVALIDARG
    constexpr int InvalidDataResult = 0x8007000D;     // HRESULT_FROM_WIN32(ERROR_INVALID_DATA)
    constexpr int OutOfMemoryResult = 0x8007000E;     // E_OUTOFMEMORY
    constexpr int PointerResult = 0x80004003;         // E_POINTER
    constexpr int RenderFailedResult = 0x80004005;    // E_FAIL
    constexpr int UnexpectedResult = 0x8000FFFF;      // E_UNEXPECTED

    bool CopyWideString(const std::wstring& text, wchar_t** outValue) noexcept
    {
        if (outValue == nullptr) return false;
        const std::size_t chars = text.size() + 1;
        if (chars == 0) return false;
        const std::size_t bytes = chars * sizeof(wchar_t);
        if (bytes / sizeof(wchar_t) != chars) return false;
        void* buffer = CoTaskMemAlloc(bytes);
        if (buffer == nullptr) return false;
        std::memcpy(buffer, text.c_str(), bytes);
        *outValue = static_cast<wchar_t*>(buffer);
        return true;
    }
}

// Returns the FieldSchema JSON as a NUL-terminated UTF-16 string allocated with
// CoTaskMemAlloc. The caller frees it with CoTaskMemFree.
extern "C" __declspec(dllexport) int WINAPI RingPreview_GetSchema(wchar_t** outJson) noexcept
{
    if (outJson == nullptr) return PointerResult;
    *outJson = nullptr;
    std::lock_guard<std::mutex> guard(RenderLock());
    try
    {
        const std::wstring schema = TaskbarStatusRing::FieldSchema();
        if (schema.empty()) return UnexpectedResult;
        return CopyWideString(schema, outJson) ? OkResult : OutOfMemoryResult;
    }
    catch (const std::bad_alloc&)
    {
        return OutOfMemoryResult;
    }
    catch (...)
    {
        return UnexpectedResult;
    }
}

// Returns 1 when the dashboard configuration parses, otherwise 0.
extern "C" __declspec(dllexport) int WINAPI RingPreview_IsValid(const wchar_t* config, int configLength) noexcept
{
    if (config == nullptr || configLength < 0 || configLength > TaskbarStatusRing::MaxConfigChars) return 0;
    std::lock_guard<std::mutex> guard(RenderLock());
    try
    {
        TaskbarStatusRing::Dashboard dashboard;
        const std::wstring text(config, static_cast<std::size_t>(configLength));
        return TaskbarStatusRing::ParseDashboard(text, dashboard) ? 1 : 0;
    }
    catch (...)
    {
        return 0;
    }
}

// Renders Dashboard.items[index] into outPixels as premultiplied BGRA. The
// caller already scaled `pixels` by Design::size; a disabled item still renders.
extern "C" __declspec(dllexport) int WINAPI RingPreview_Paint(
    const wchar_t* config, int configLength,
    int index, int pixels, int light, int scenario, int highContrast,
    std::uint32_t* outPixels, int outCount) noexcept
{
    if (config == nullptr || outPixels == nullptr) return PointerResult;
    if (configLength < 0 || configLength > TaskbarStatusRing::MaxConfigChars) return InvalidArgumentResult;
    if (pixels <= 0 || pixels > 512) return InvalidArgumentResult;
    const std::size_t required = static_cast<std::size_t>(pixels) * static_cast<std::size_t>(pixels);
    if (outCount < 0 || static_cast<std::size_t>(outCount) < required) return InvalidArgumentResult;

    std::lock_guard<std::mutex> guard(RenderLock());
    if (!EnsureGdiPlus()) return RenderFailedResult;
    try
    {
        TaskbarStatusRing::Dashboard dashboard;
        const std::wstring text(config, static_cast<std::size_t>(configLength));
        if (!TaskbarStatusRing::ParseDashboard(text, dashboard)) return InvalidDataResult;
        if (index < 0 || static_cast<std::size_t>(index) >= dashboard.items.size()) return InvalidArgumentResult;

        const TaskbarStatusRing::Design& design = dashboard.items[static_cast<std::size_t>(index)];
        TaskbarStatusRing::Palette palette = TaskbarStatusRing::Colors(light != 0);
        if (highContrast != 0) palette.highContrast = true;
        auto frame = TaskbarStatusRing::ExampleFrame(scenario);
        // Preview a saved choice without opening the user's hardware. An
        // unavailable scenario must still exercise the configured fallback.
        if (scenario == 0 && (design.outer == 2 || design.center == 7))
            frame.devices = TaskbarStatusRing::ExampleFrame(4).devices;
        if (frame.devices.size() >= 2)
        {
            if (!design.device.empty()) frame.devices[0].id = design.device;
            if (!design.deviceRight.empty()) frame.devices[1].id = design.deviceRight;
        }
        const TaskbarStatusRing::Scene scene = TaskbarStatusRing::Resolve(design, frame, palette);

        TaskbarStatusRing::Image image;
        if (!image.Update(pixels, design, scene, palette)) return RenderFailedResult;
        if (image.Side() != pixels) return RenderFailedResult;
        const std::uint32_t* source = image.Pixels();
        if (source == nullptr) return RenderFailedResult;
        std::memcpy(outPixels, source, required * sizeof(std::uint32_t));
        return OkResult;
    }
    catch (const std::bad_alloc&)
    {
        return OutOfMemoryResult;
    }
    catch (...)
    {
        return RenderFailedResult;
    }
}

// The UI calls this from AppDomain.CurrentDomain.ProcessExit, on a normal thread
// while the CLR and this DLL are still fully loaded. GdiplusShutdown must not be
// invoked from DllMain or a static destructor.
extern "C" __declspec(dllexport) void WINAPI RingPreview_Shutdown() noexcept
{
    std::lock_guard<std::mutex> guard(RenderLock());
    if (g_gdiplusStarted)
    {
        Gdiplus::GdiplusShutdown(g_gdiplusToken);
        g_gdiplusStarted = false;
        g_gdiplusToken = 0;
    }
}
