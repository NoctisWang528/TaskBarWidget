#include "CardPch.h"
#include "TrafficCalendarFixture.h"
#include "CardRuntime.h"
#include "../include/Runtime/WinUiDependencyCheck.h"
#include <filesystem>
#include "CardHost.h"
#include "CardWindow.h"
#include "CardMotion.h"
#include "CardDraw.h"
#include "CardProtocol.h"
#include "CardPopup.h"
#include <iostream>
#include <stdexcept>
#include <dbghelp.h>
#include <winrt/Windows.Data.Json.h>
#pragma comment(lib, "dbghelp.lib")

static LONG WINAPI ReportCrash(EXCEPTION_POINTERS* exception)
{
    const HANDLE process = GetCurrentProcess();
    SymSetOptions(SYMOPT_LOAD_LINES | SYMOPT_UNDNAME);
    SymInitialize(process, nullptr, TRUE);
    CONTEXT context = *exception->ContextRecord;
    STACKFRAME64 frame{};
    frame.AddrPC.Offset = context.Rip; frame.AddrPC.Mode = AddrModeFlat;
    frame.AddrStack.Offset = context.Rsp; frame.AddrStack.Mode = AddrModeFlat;
    frame.AddrFrame.Offset = context.Rbp; frame.AddrFrame.Mode = AddrModeFlat;
    std::cerr << "Native probe exception: 0x" << std::hex << exception->ExceptionRecord->ExceptionCode << '\n';
    for (int depth = 0; depth < 20 && frame.AddrPC.Offset; ++depth)
    {
        char storage[sizeof(SYMBOL_INFO) + MAX_SYM_NAME]{};
        auto* symbol = reinterpret_cast<SYMBOL_INFO*>(storage);
        symbol->SizeOfStruct = sizeof(SYMBOL_INFO); symbol->MaxNameLen = MAX_SYM_NAME;
        DWORD64 displacement{};
        if (SymFromAddr(process, frame.AddrPC.Offset, &displacement, symbol))
            std::cerr << symbol->Name << "+0x" << displacement << '\n';
        else std::cerr << "0x" << frame.AddrPC.Offset << '\n';
        IMAGEHLP_LINE64 line{sizeof(line)};
        DWORD lineOffset{};
        if (SymGetLineFromAddr64(process, frame.AddrPC.Offset, &lineOffset, &line))
            std::cerr << line.FileName << ':' << std::dec << line.LineNumber << std::hex << '\n';
        if (!StackWalk64(IMAGE_FILE_MACHINE_AMD64, process, GetCurrentThread(), &frame, &context,
            nullptr, SymFunctionTableAccess64, SymGetModuleBase64, nullptr)) break;
    }
    return EXCEPTION_EXECUTE_HANDLER;
}

static void Require(bool ok, const char* message) { if (!ok) throw std::runtime_error(message); }
static int PumpFor(ULONGLONG milliseconds, HWND watched = nullptr)
{
    int timers = 0;
    const auto deadline = GetTickCount64() + milliseconds;
    while (GetTickCount64() < deadline)
    {
        MSG message{};
        while (GetTickCount64() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
        {
            if (watched && message.hwnd == watched && message.message == WM_TIMER) ++timers;
            TranslateMessage(&message); DispatchMessageW(&message);
        }
        Sleep(5);
    }
    return timers;
}
static int VisibleProbeCards()
{
    int count = 0;
    EnumWindows([](HWND window, LPARAM data) -> BOOL
    {
        DWORD process{};
        GetWindowThreadProcessId(window, &process);
        wchar_t name[80]{};
        GetClassNameW(window, name, ARRAYSIZE(name));
        if (process == GetCurrentProcessId() && wcscmp(name, L"TaskBarWidgetsCardWindow") == 0 && IsWindowVisible(window))
        {
            RECT bounds{}; GetWindowRect(window, &bounds);
            if (bounds.right < GetSystemMetrics(SM_XVIRTUALSCREEN) ||
                bounds.bottom < GetSystemMetrics(SM_YVIRTUALSCREEN)) ++*reinterpret_cast<int*>(data);
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&count));
    return count;
}

std::vector<HWND> ProbeWindows(const wchar_t* className)
{
    struct Query { const wchar_t* name; std::vector<HWND> windows; } query{className};
    EnumWindows([](HWND window, LPARAM data) -> BOOL
    {
        auto& query = *reinterpret_cast<Query*>(data);
        DWORD process{}; GetWindowThreadProcessId(window, &process);
        wchar_t name[80]{}; GetClassNameW(window, name, ARRAYSIZE(name));
        if (process == GetCurrentProcessId() && wcscmp(name, query.name) == 0)
            query.windows.push_back(window);
        return TRUE;
    }, reinterpret_cast<LPARAM>(&query));
    return query.windows;
}

static void WaitForHiddenCards(int count)
{
    const auto deadline = GetTickCount64() + 3000;
    while (GetTickCount64() < deadline)
    {
        // The desktop can change for unrelated reasons. Check ownership on
        // every sample rather than comparing two arbitrary foreground HWNDs.
        DWORD foregroundProcess{};
        GetWindowThreadProcessId(GetForegroundWindow(), &foregroundProcess);
        Require(foregroundProcess != GetCurrentProcessId(), "hidden prewarm activated a probe window");
        const auto windows = ProbeWindows(L"TaskBarWidgetsCardWindow");
        if (windows.size() == count && std::none_of(windows.begin(), windows.end(),
            [](HWND window) { return IsWindowVisible(window) != FALSE; })) return;
        Sleep(10);
    }
    throw std::runtime_error("hidden resource mode did not create/release the expected card windows");
}

static void WaitForCards(Cards::CardHost& host, int count)
{
    const auto deadline = GetTickCount64() + 10000;
    while (GetTickCount64() < deadline)
    {
        if (host.Visible() == (count != 0) && VisibleProbeCards() == count) return;
        Sleep(10);
    }
    throw std::runtime_error("host toggle did not show/hide the expected offscreen windows");
}

// Zero card HWNDs alone cannot distinguish a cold host from an idle D3D device.
static bool ProbeHasDevice(HWND host)
{
    const auto deadline = GetTickCount64() + 3000;
    do
    {
        DWORD_PTR state{};
        Require(SendMessageTimeoutW(host, WM_NULL, Cards::CardHost::ProbeIdleTimer, 0,
            SMTO_BLOCK, 3000, &state) != 0, "query offscreen graphics on the card STA");
        if (state == 1 || state == 2) return state == 2;
        PumpFor(10); // A sent query can arrive before the preceding posted commands.
    } while (GetTickCount64() < deadline);
    throw std::runtime_error("card host did not drain commands before graphics probe");
}

// A process-local fake backend exercises real IPC without starting Media or the product.
static void CheckStartupPreloadData(bool trafficOnly = false)
{
    using namespace winrt::Windows::Data::Json;
    const auto name = L"\\\\.\\pipe\\TaskBarWidgets.Cards." + std::to_wstring(GetCurrentProcessId());
    struct Pipe
    {
        HANDLE handle;
        ~Pipe() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    } pipe{ CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_NOWAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1, 65536, 65536, 0, nullptr) };
    Require(pipe.handle != INVALID_HANDLE_VALUE, "isolated preload pipe");
    ConnectNamedPipe(pipe.handle, nullptr);
    Cards::CardHost host;
    Require(host.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::OffscreenWithPipe), "hidden IPC preload host");
    Cards::Config config;
    Require(Cards::ReadCardConfiguration(JsonObject::Parse(
        LR"({"type":"initialize","quickCards":{"revision":1,"resourceMode":"Resident","enabled":{"weather":true}}})"),
        config), "read startup configuration");
    if (trafficOnly) config.resourceMode = L"OnDemand";
    host.ApplyConfig(config);
    PumpFor(350);
    const auto hosts = ProbeWindows(L"TaskBarWidgetsCardHost");
    Require(hosts.size() == 1, "single hidden IPC host");
    Require(!ProbeHasDevice(hosts.front()), "control configuration alone must not allocate graphics");
    Require(ProbeWindows(L"TaskBarWidgetsCardWindow").empty(), "preload must wait for its first snapshot");
    const auto send = [&](const JsonObject& message)
    {
        const auto bytes = winrt::to_string(message.Stringify()) + "\n";
        DWORD written{};
        Require(WriteFile(pipe.handle, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) &&
            written == bytes.size(), "send fake backend frame");
    };
    auto initial = JsonObject::Parse(LR"({"version":1,"type":"command","action":"cardSnapshot","payload":{"quickCards":{"revision":2,"resourceMode":"OnDemand","enabled":{"weather":true}}}})");
    if (trafficOnly)
        initial.GetNamedObject(L"payload").GetNamedObject(L"quickCards").SetNamedValue(L"enabled",
            JsonObject::Parse(LR"({"traffic":true,"device":false,"weather":false,"media":false,"peripheralBattery":false,"aiUsage":false,"display":false})"));
    send(initial);
    WaitForHiddenCards(trafficOnly ? 1 : 5);
    Require(ProbeHasDevice(hosts.front()), "late initial snapshot must resume graphics warmup");
    std::map<std::wstring, std::wstring> requests;
    bool checkingStartup = true;
    std::vector<bool> subscriptions;
    std::map<std::wstring, int> openRequests;
    std::string incoming;
    const auto drain = [&]
    {
        char bytes[65536]; DWORD read{};
        while (ReadFile(pipe.handle, bytes, sizeof(bytes), &read, nullptr) && read) incoming.append(bytes, read);
        for (auto end = incoming.find('\n'); end != std::string::npos; end = incoming.find('\n'))
        {
            const auto message = JsonObject::Parse(winrt::to_hstring(incoming.substr(0, end)));
            incoming.erase(0, end + 1);
            const auto body = message.GetNamedObject(L"payload");
            const std::wstring action = body.GetNamedString(L"action").c_str();
            if (action == L"cardSnapshot" || action == L"getState")
                Require(body.GetNamedObject(L"payload").GetNamedBoolean(L"sectionDelta") &&
                    body.GetNamedObject(L"payload").GetNamedBoolean(L"artworkDelta"),
                    "initial and reconnect reads negotiate both optional deltas");
            if (action == L"getTrafficHistory")
            {
                const auto range = body.GetNamedObject(L"payload");
                Require(range.GetNamedNumber(L"weeks") == Cards::Layout::TrafficWeeks &&
                    range.GetNamedNumber(L"weeksBack") == 0 && !range.GetNamedBoolean(L"browse"),
                    "preload negotiates the live traffic window");
            }
            if (!checkingStartup)
            {
                ++openRequests[action];
                if (action == L"subscribeCardLyrics")
                    subscriptions.push_back(body.GetNamedObject(L"payload").GetNamedBoolean(L"visible"));
                continue;
            }
            Require(action != L"subscribeCardLyrics", "preload must not subscribe visible lyrics");
            if (action == L"weatherCommand")
                Require(body.GetNamedObject(L"payload").GetNamedString(L"operation") == L"status",
                    "preload reads weather status without forcing refresh");
            Require(!requests.contains(action), "startup data is requested only once");
            requests[action] = message.GetNamedString(L"requestId").c_str();
        }
    };
    const auto deadline = GetTickCount64() + 3000;
    if (trafficOnly)
    {
        while (GetTickCount64() < deadline && !requests.contains(L"getTrafficHistory")) { PumpFor(20); drain(); }
        PumpFor(150);
        drain();
        Require(requests.contains(L"getTrafficHistory") && !requests.contains(L"weatherCommand") && !requests.contains(L"getAudio"),
            "disabled audio and weather were queried during a traffic-only warmup");
        host.Stop();
        return;
    }
    while (GetTickCount64() < deadline &&
        !(requests.contains(L"getAudio") && requests.contains(L"getTrafficHistory") && requests.contains(L"weatherCommand")))
    { PumpFor(20); drain(); }
    Require(requests.contains(L"getAudio") && requests.contains(L"getTrafficHistory") && requests.contains(L"weatherCommand"),
        "on-demand startup prepares audio, history and weather");
    PumpFor(400); // Delayed responses must not activate any card.
    for (const auto* action : { L"getAudio", L"getTrafficHistory", L"weatherCommand" })
    {
        auto reply = JsonObject::Parse(LR"({"version":1,"type":"command","action":"cardReply","success":true,"payload":{}})");
        reply.Insert(L"requestId", JsonValue::CreateStringValue(requests.at(action)));
        if (std::wstring(action) == L"weatherCommand") reply.Insert(L"success", JsonValue::CreateBooleanValue(false));
        send(reply);
    }
    PumpFor(350);
    WaitForHiddenCards(5);
    host.ApplyConfig(config); // Delayed older control message must not restore Resident.
    PostMessageW(hosts.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0);
    WaitForHiddenCards(0);
    send(JsonObject::Parse(LR"({"version":1,"type":"command","action":"cardSnapshot","payload":{"statusText":"late update"}})"));
    PumpFor(400);
    drain();
    WaitForHiddenCards(0);
    Require(!host.Visible(), "late snapshots cannot reopen released on-demand cards");
    Require(!ProbeHasDevice(hosts.front()), "idle release must drop the graphics device");
    auto disabled = config;
    disabled.resourceMode = L"OnDemand";
    disabled.revision = 3;
    for (auto& [id, enabled] : disabled.enabled) enabled = false;
    host.ApplyConfig(disabled);
    host.PrepareOpen();
    host.Toggle({100, 100});
    Require(!ProbeHasDevice(hosts.front()) && !host.Visible(), "disabled click must keep a cold host cold");
    WaitForHiddenCards(0);
    config.revision = 4;
    host.ApplyConfig(config);
    WaitForHiddenCards(5);
    PostMessageW(hosts.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0);
    PumpFor(100);
    WaitForHiddenCards(5);
    // Start with no readings, no other enabled cards and no taskbar selection.
    // The service only discovers a device after a visibility request.
    checkingStartup = false;
    // The preceding Resident transition negotiates a new traffic viewport.
    // Account for that request before measuring the next, peripheral-only open.
    drain();
    Require(subscriptions.empty(), "switching to resident mode started a visible subscription");
    openRequests.clear();
    for (auto& [key, enabled] : config.enabled) enabled = key == L"peripheralBattery";
    config.resourceMode = L"OnDemand";
    config.revision = 5;
    host.ApplyConfig(config);
    Require(PostMessageW(hosts.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0) != FALSE,
        "expire the previous group before peripheral discovery");
    WaitForHiddenCards(0);
    Require(!ProbeHasDevice(hosts.front()), "peripheral discovery must start cold");
    const auto waitSubscription = [&](size_t count, bool value) {
        const auto until = GetTickCount64() + 5000;
        while (GetTickCount64() < until && subscriptions.size() < count) { PumpFor(20); drain(); }
        Require(subscriptions.size() == count && subscriptions.back() == value,
            value ? "peripheral-only open did not start discovery" : "peripheral discovery subscription leaked");
    };
    const auto reading = [&](int revision, bool found) {
        auto message = JsonObject::Parse(LR"({"version":1,"type":"command","action":"cardSnapshot","payload":{"peripheralBattery":{"version":1,"mode":"compact","devices":[]}}})");
        auto state = message.GetNamedObject(L"payload").GetNamedObject(L"peripheralBattery");
        state.SetNamedValue(L"revision", JsonValue::CreateNumberValue(revision));
        if (found) state.GetNamedArray(L"devices").Append(JsonObject::Parse(
            LR"({"id":"mouse","name":"Probe","kind":"mouse","state":"online","canRead":true,"showInCard":true,"batteries":[{"role":"main","percentage":0}]})"));
        send(message);
    };
    host.Show({100, 100});
    waitSubscription(1, true);
    Require(VisibleProbeCards() == 0, "discovery must not invent a placeholder device");
    reading(21, true);
    WaitForCards(host, 1);
    send(JsonObject::Parse(LR"({"version":1,"type":"command","action":"cardSnapshot","payload":{"quickCards":null,"peripheralBattery":null,"traffic":null,"weather":null,"aiUsage":null}})"));
    PumpFor(120);
    Require(host.Visible() && VisibleProbeCards() == 1, "a partial push cleared an unchanged peripheral section");
    drain();
    Require(openRequests.size() == 2 && openRequests[L"getState"] == 1 && openRequests[L"subscribeCardLyrics"] == 1,
        "peripheral-only open must only request the merged state and the visibility subscription");
    host.Toggle({100, 100});
    waitSubscription(2, false);
    WaitForCards(host, 0);
    reading(22, false);
    PumpFor(120);
    host.Show({100, 100});
    waitSubscription(3, true);
    host.Toggle({100, 100});
    waitSubscription(4, false);
    reading(23, true);
    PumpFor(250);
    Require(!host.Visible() && VisibleProbeCards() == 0, "late discovery reopened dismissed cards");
    reading(24, false);
    PumpFor(100);
    host.Show({100, 100});
    waitSubscription(5, true);
    waitSubscription(6, false);
    reading(25, true);
    PumpFor(180);
    Require(!host.Visible() && VisibleProbeCards() == 0, "expired discovery reopened the group");
    host.Stop();
    std::cout << "Startup preload, peripheral-only discovery, cancellation, timeout and disabled request guards passed.\n";
}

using GroupBounds = std::map<HWND, RECT>;
static GroupBounds ReadGroupBounds()
{
    GroupBounds result;
    EnumWindows([](HWND window, LPARAM data) -> BOOL
    {
        DWORD process{};
        GetWindowThreadProcessId(window, &process);
        wchar_t name[80]{};
        GetClassNameW(window, name, ARRAYSIZE(name));
        if (process == GetCurrentProcessId() && wcscmp(name, L"TaskBarWidgetsCardWindow") == 0 && IsWindowVisible(window))
        {
            RECT bounds{};
            GetWindowRect(window, &bounds);
            reinterpret_cast<GroupBounds*>(data)->emplace(window, bounds);
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&result));
    return result;
}
static bool SameBounds(const GroupBounds& a, const GroupBounds& b)
{
    if (a.size() != b.size()) return false;
    for (const auto& [window, bounds] : a)
    {
        const auto item = b.find(window);
        if (item == b.end() || !EqualRect(&bounds, &item->second)) return false;
    }
    return true;
}
static void CheckGroupMotion(Cards::CardHost& host, POINT anchor, const Cards::Config& originalConfig)
{
    // Warm/rest geometry, then exercise the actual host entry path. All HWNDs
    // stay outside the virtual desktop and this host has no global input hook.
    PumpFor(350);
    const auto rest = ReadGroupBounds();
    Require(rest.size() == 5, "group includes the display control window");
    // Enumerate the desktop once; sample only our known HWNDs during motion.
    // Repeated desktop enumeration can outlast an entire animation.
    const auto readBounds = [&rest]
    {
        GroupBounds frame;
        for (const auto& [window, original] : rest)
        {
            RECT bounds{};
            if (IsWindowVisible(window) && GetWindowRect(window, &bounds)) frame.emplace(window, bounds);
        }
        return frame;
    };
    const auto stableFrame = [&](const GroupBounds& frame)
    {
        if (frame.size() != rest.size()) return false;
        // Two back-to-back reads can both land between the same two HWND
        // updates when the card thread is descheduled in EndDeferWindowPos.
        DWORD_PTR ignored{};
        Require(SendMessageTimeoutW(rest.begin()->first, WM_NULL, 0, 0, SMTO_BLOCK, 3000, &ignored) != 0,
            "card STA responds between window samples");
        return SameBounds(frame, readBounds());
    };
    RECT groupBounds{};
    for (const auto& [window, bounds] : rest) UnionRect(&groupBounds, &groupBounds, &bounds);
    BOOL animations = FALSE;
    HIGHCONTRASTW contrast{sizeof(contrast)};
    SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0);
    const bool motionEnabled = SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &animations, 0) &&
        animations && !(contrast.dwFlags & HCF_HIGHCONTRASTON);
    for (auto a = rest.begin(); a != rest.end(); ++a)
    for (auto b = std::next(a); b != rest.end(); ++b)
    {
        RECT overlap{};
        Require(!IntersectRect(&overlap, &a->second, &b->second), "offscreen diagnostic preserves nonoverlapping group layout");
    }
    host.Toggle(anchor);
    LONG exitTravel = 0;
    const auto exitDeadline = GetTickCount64() + 10000;
    while (GetTickCount64() < exitDeadline)
    {
        const auto frame = readBounds();
        if (frame.empty() && !host.Visible()) break;
        if (stableFrame(frame))
        {
            const LONG dy = frame.begin()->second.top - rest.at(frame.begin()->first).top;
            for (const auto& [window, bounds] : frame)
            {
                auto expected = rest.at(window);
                OffsetRect(&expected, 0, dy);
                Require(EqualRect(&expected, &bounds), "exit moves all complete windows together");
            }
            exitTravel = std::max(exitTravel, dy);
        }
        PumpFor(2);
    }
    WaitForCards(host, 0);
    const auto rearmed = [&] {
        return std::all_of(rest.begin(), rest.end(), [](const auto& item) {
            return IsWindowEnabled(item.first) && !IsWindowVisible(item.first) && !Cards::CardAcceptsInput(item.first);
        });
    };
    const auto readyBy = GetTickCount64() + 1000;
    while (!rearmed() && GetTickCount64() < readyBy) PumpFor(5);
    Require(rearmed(), "hidden card windows must be ready for reuse without accepting actions");
    std::cout << "Group exit travel: " << exitTravel << " px; group height: " <<
        groupBounds.bottom - groupBounds.top << " px.\n";
    if (motionEnabled) Require(exitTravel > (groupBounds.bottom - groupBounds.top) / 2,
        "exit must travel toward the screen bottom instead of disappearing after a short slide");
    host.Toggle(anchor);
    LONG entryTravel = 0;
    int samples = 0;
    const auto until = GetTickCount64() + 10000;
    while (GetTickCount64() < until)
    {
        const auto frame = readBounds();
        // Avoid sampling halfway across a window-position transaction.
        if (stableFrame(frame))
        {
            const LONG dy = frame.begin()->second.top - rest.at(frame.begin()->first).top;
            for (const auto& [window, bounds] : frame)
            {
                auto expected = rest.at(window);
                OffsetRect(&expected, 0, dy);
                if (!EqualRect(&expected, &bounds))
                    std::cerr << "Entry expected (" << expected.left << "," << expected.top << "," << expected.right <<
                        "," << expected.bottom << "), observed (" << bounds.left << "," << bounds.top << "," <<
                        bounds.right << "," << bounds.bottom << ")\n";
                Require(EqualRect(&expected, &bounds), "all five full windows move by one common Y offset");
            }
            Require(dy >= 0, "entrance comes from below the final group position");
            entryTravel = std::max(entryTravel, dy);
            ++samples;
            if (samples > 1 && SameBounds(rest, frame)) break;
        }
        PumpFor(2);
    }
    if (motionEnabled) Require(entryTravel > (groupBounds.bottom - groupBounds.top) / 2,
        "entrance must travel from the screen bottom instead of appearing near the final position");
    Require(samples > 1 && SameBounds(rest, readBounds()), "group settles at its original bounds");
    host.Toggle(anchor);
    PumpFor(30);
    host.Toggle(anchor); // Reverse an in-flight exit.
    WaitForCards(host, 5);
    PumpFor(350);
    Require(SameBounds(rest, readBounds()), "reversing exit retains all five windows and final geometry");
    for (const auto& entry : rest)
        Require(Cards::CardAcceptsInput(entry.first), "reversing an exit must restore card input");
    host.Toggle(anchor);
    WaitForCards(host, 0);
    host.Toggle(anchor);
    WaitForCards(host, 5);
    host.Toggle(anchor); // Close during entrance.
    WaitForCards(host, 0);
    host.Toggle(anchor);
    WaitForCards(host, 5);
    if (motionEnabled)
    {
        const auto waitFor = [&](bool shown)
        {
            const auto deadline = GetTickCount64() + 10000;
            while (GetTickCount64() < deadline)
            {
                const auto frame = readBounds();
                if (shown ? host.Visible() && SameBounds(rest, frame) : !host.Visible() && frame.empty()) return;
                PumpFor(1);
            }
            throw std::runtime_error("animation settings probe did not settle");
        };
        const auto measureExit = [&](int speed, int fps)
        {
            host.Hide(L"probe-prepare");
            waitFor(false);
            auto settings = originalConfig;
            settings.SetAnimation(speed, fps);
            host.ApplyConfig(settings);
            host.Show(anchor);
            waitFor(true);
            host.Hide(L"probe-animation-settings");
            const auto deadline = GetTickCount64() + 10000;
            ULONGLONG firstMovement = 0, elapsed = 0;
            LONG previous = 0;
            int changes = 0;
            while (GetTickCount64() < deadline)
            {
                const auto frame = readBounds();
                if (!host.Visible() && frame.empty())
                {
                    if (firstMovement) elapsed = GetTickCount64() - firstMovement;
                    break;
                }
                if (stableFrame(frame))
                {
                    const LONG offset = frame.begin()->second.top - rest.at(frame.begin()->first).top;
                    if (offset > 0 && offset != previous)
                    {
                        if (!firstMovement) firstMovement = GetTickCount64();
                        previous = offset;
                        ++changes;
                    }
                }
                PumpFor(1);
            }
            Require(elapsed > 0 && changes > 0, "configured animation must move before hiding");
            std::cout << "Animation speed=" << speed << "% fps=" << fps << ": " <<
                elapsed << " ms after first movement, " << changes << " observed positions.\n";
            return std::pair{elapsed, changes};
        };
        const auto lowRate = measureExit(50, 30);
        const auto highRate = measureExit(50, 120);
        const auto fast = measureExit(200, 120);
        Require(highRate.second > lowRate.second, "120 FPS produces more movement steps than 30 FPS");
        Require(fast.first * 2 < highRate.first, "higher speed actually shortens the animation");
        host.ApplyConfig(originalConfig);
        host.Show(anchor);
        waitFor(true);
    }
}
struct Services : Cards::CardHostServices
{
    std::wstring action;
    void OnRequest(const std::wstring& value, const std::wstring&) override { action = value; }
    void OnHideCards(const std::wstring&) override {}
    void OnOpenSettings() override {}
    void OnLayoutInvalidated() override {}
};

void WriteTrafficPreviews(Cards::Graphics& graphics, const wchar_t* directory);
void WritePeripheralPreviews(Cards::Graphics& graphics, const wchar_t* directory);
void TestCardRenderingStability(Cards::Graphics& graphics);
void ExportCardGallery(Cards::Graphics& graphics, const wchar_t* outputDirectory);
void TestPeripheralAliasesAndLayout(Cards::Graphics& graphics);
// The same paint code must meet the same pixel limits whichever device D3D supplies.
static void CheckRenderingDrivers(Cards::Graphics& hardware)
{
    using namespace Cards;
    Require(Graphics::DriverFor(MaterialKind::LiquidGlass) == D3D_DRIVER_TYPE_HARDWARE &&
        Graphics::DriverFor(MaterialKind::Mica) == D3D_DRIVER_TYPE_WARP &&
        Graphics::DriverFor(MaterialKind::Solid) == D3D_DRIVER_TYPE_WARP, "card driver preferences");
    TestCardRenderingStability(hardware);
    Graphics content;
    Require(content.Initialize(Graphics::DriverFor(MaterialKind::Mica)), "Mica content driver");
    TestPeripheralAliasesAndLayout(content);
    TestCardRenderingStability(content);
}

void TestCardSnapshotOwnership();
void TestMediaRedraw(Cards::CardEnvironment environment);
void TestCardMaterials(Cards::CardEnvironment environment, const Cards::Snapshot& snapshot);
void TestLiquidGlassRendering(Cards::Graphics& graphics,
    winrt::Windows::UI::Composition::Compositor const& compositor,
    winrt::Windows::UI::Composition::CompositionGraphicsDevice const& device);
void MeasureCardPerformance(const wchar_t* outputPath);
void MeasureCalendarLenses(const wchar_t* outputPath);
void MeasureCardGlass(const wchar_t* outputPath);
void MeasureCardHost(const wchar_t* outputPath, bool resident, bool naturalExpiry);
void TestCardSurfaceIsolation(Cards::Graphics& graphics,
    winrt::Windows::UI::Composition::Compositor const& compositor,
    winrt::Windows::UI::Composition::CompositionGraphicsDevice const& device);

static void CheckSliderPainting()
{
    using namespace Cards;
    struct SliderServices : Services
    {
        int requests{};
        std::wstring payload;
        void OnRequest(const std::wstring& command, const std::wstring& value) override
        {
            ++requests;
            action = command;
            payload = value;
        }
    };
    const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1200;
    const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1200;
    auto compositor = winrt::Windows::UI::Composition::Compositor();
    for (auto material : {MaterialKind::Solid, MaterialKind::LiquidGlass})
    {
        const bool glass = material == MaterialKind::LiquidGlass;
        if (glass && !LiquidGlassBrush::EffectsEnabled())
        {
            std::cout << "Slider glass checks skipped: advanced effects disabled.\n";
            continue;
        }
        Graphics graphics;
        std::wstring error;
        CardEnvironment environment;
        environment.graphics = &graphics;
        environment.compositor = compositor;
        environment.device = graphics.CreateGraphicsDevice(compositor, error, Graphics::DriverFor(material));
        Require(environment.device != nullptr, "slider composition device");
        environment.material.kind = material;
        environment.reducedMotion = true;
        for (const int id : {202, 212, 4})
        {
            const bool seek = id == 4, input = id == 212;
            const auto kind = seek ? Kind::Media : Kind::Device;
            const std::wstring action = seek ? L"seek" : input ? L"setVolume:input" : L"setVolume:output";
            SliderServices services;
            Snapshot state;
            state.media.canSeek = true;
            state.media.duration = 100;
            state.media.selectedSourceId = L"player-a";
            state.audio.outputs.push_back({L"speaker", L"Output", true});
            state.audio.inputs.push_back({L"mic", L"Input", true});
            auto& endpoints = input ? state.audio.inputs : state.audio.outputs;
            CardWindow card(kind, services);
            Require(card.Create(environment, GetModuleHandleW(nullptr)), "create slider fixture");
            card.SetSnapshot(state);
            card.Place({x, y, x + static_cast<LONG>(Layout::WidthDip(kind)),
                y + static_cast<LONG>(Layout::DefaultHeightDip(kind))}, 1.f);
            card.Show(false);
            Require(card.HasLiquidGlass() == glass, "expected slider material");
            const auto* slider = card.Regions().Find(id);
            Require(slider && slider->enabled && slider->action == action, "enabled fixture slider");
            const auto rail = slider->bounds;
            const POINT center{x + (rail.left + rail.right) / 2, y + (rail.top + rail.bottom) / 2};
            const POINT end{x + rail.right + 40, center.y};
            const auto confirmedRatio = [&] {
                const auto& current = card.CurrentSnapshot();
                if (seek) return current.media.position / current.media.duration;
                const auto& devices = input ? current.audio.inputs : current.audio.outputs;
                for (const auto& device : devices) if (device.isDefault) return device.volume;
                return devices.empty() ? 0. : devices.front().volume;
            };
            const auto displayed = [&] {
                const auto interaction = card.CurrentInteraction();
                const auto& media = card.CurrentSnapshot().media;
                return seek ? interaction.SliderValue(id, media.position, media.duration) / media.duration
                    : interaction.SliderValue(id, confirmedRatio());
            };
            const auto press = [&](POINT point) {
                const auto before = card.ContentPaintCount();
                card.OnPointer(WM_LBUTTONDOWN, point, true);
                Require(card.ContentPaintCount() == before + 1 && GetCapture() == card.Handle() &&
                    card.CurrentInteraction().pressed == id, "press paints once and captures the slider");
            };
            press(center);
            Require(services.requests == (seek ? 0 : 1), "only volume sends on press");
            const auto pressed = card.ContentPaintCount();
            for (int i = 0; i < 20; ++i) card.OnPointer(WM_MOUSEMOVE, center, true);
            Require(card.ContentPaintCount() == pressed, "stationary drag retains painted slider");
            card.Invalidate();
            card.OnPointer(WM_MOUSEMOVE, center, true);
            Require(card.ContentPaintCount() == pressed + 1, "same ratio still paints invalidated content");
            const auto stable = card.StaticPaintCount();
            card.OnPointer(WM_MOUSEMOVE, end, true);
            Require(card.ContentPaintCount() == pressed + 2 && displayed() == 1 &&
                (!seek || card.StaticPaintCount() == stable), "drag updates the value immediately");
            card.OnPointer(WM_MOUSEMOVE, {end.x + 1, end.y}, true);
            Require(card.ContentPaintCount() == pressed + 2, "clamped duplicates do not repaint");

            state.media.position = 25;
            endpoints.front().volume = .25;
            state.statusText = L"Updated";
            card.AcknowledgeSlider(action, true);
            card.SetSnapshot(state);
            Require(card.ContentPaintCount() == pressed + 3 && displayed() == 1 && confirmedRatio() == .25,
                "external update stays authoritative without displacing the captured thumb");
            const auto sent = services.requests;
            card.OnPointer(WM_LBUTTONUP, end, false);
            Require((!seek || sent == 0) && services.requests == sent + 1 && services.action == action &&
                services.payload == std::to_wstring(1.f) && card.CurrentInteraction().pressed == 0 &&
                GetCapture() != card.Handle(), "release commits the last ratio exactly once");
            const auto released = card.ContentPaintCount();
            card.AcknowledgeSlider(action, true);
            // The reply can carry a revision already seen while dragging. In
            // that case the host correctly sends no duplicate SetSnapshot.
            UpdateWindow(card.Handle());
            Require(displayed() == .25 && card.ContentPaintCount() == released + 1,
                "acknowledgement alone restores the last authoritative value");
            press(center);
            card.OnPointer(WM_LBUTTONUP, center, false);
            const auto confirmed = card.ContentPaintCount();
            card.AcknowledgeSlider(action, false);
            card.SetSnapshot(state);
            UpdateWindow(card.Handle());
            Require(displayed() == .25 && card.ContentPaintCount() == confirmed + 1,
                "failed command and readback coalesce into one paint");

            if (seek)
            {
                press(center);
                card.OnPointer(WM_LBUTTONUP, center, false);
                const auto pendingPosition = displayed();
                card.AcknowledgeSlider(action, true);
                card.SetSnapshot(state);
                UpdateWindow(card.Handle());
                Require(pendingPosition != .25 && displayed() == pendingPosition,
                    "accepted seek retains the preview until the player publishes a new position");
                state.media.position = 48;
                card.SetSnapshot(state);
                Require(card.CurrentInteraction().sliderId == 0 && displayed() == .48,
                    "player's measured position wins even when quantized");
                state.media.position = 25;
                card.SetSnapshot(state);
            }

            press(center);
            card.OnPointer(WM_MOUSEMOVE, end, true);
            const auto beforeLoss = services.requests;
            ReleaseCapture();
            Require(card.CurrentInteraction().pressed == 0 && services.requests == beforeLoss + 1 &&
                services.action == action && services.payload == std::to_wstring(1.f), "capture loss commits once");
            card.OnPointer(WM_LBUTTONUP, end, false);
            Require(services.requests == beforeLoss + 1, "late release cannot repeat a lost capture commit");

            // Re-grab the pending thumb. Glass preserves the pointer's offset inside it.
            const POINT grab{x + rail.right - 5, center.y};
            press(glass ? grab : center);
            if (glass) Require(displayed() == 1, "pressing inside the glass thumb preserves its position");
            const auto beforeDisable = services.requests;
            state.media.canSeek = false;
            endpoints.front().canControl = false;
            card.SetSnapshot(state);
            Require(GetCapture() != card.Handle() && card.CurrentInteraction().sliderId == 0,
                "disabled slider immediately drops capture and projection");
            card.OnPointer(WM_LBUTTONUP, center, false);
            Require(card.CurrentInteraction().pressed == 0 && services.requests == beforeDisable && displayed() == .25,
                "disabled slider cancels without committing");

            state.media.canSeek = true;
            endpoints.front().canControl = true;
            card.SetSnapshot(state);
            // Both targets remain enabled and use the same region and display name.
            // A change on the opposite flow or a label refresh must not interrupt a drag.
            press(center);
            const auto beforeSwitch = services.requests;
            if (seek) state.media.source = L"Updated label";
            else (input ? state.audio.outputs : state.audio.inputs).front().id = L"other";
            card.SetSnapshot(state);
            Require(GetCapture() == card.Handle() && card.CurrentInteraction().pressed == id,
                "unrelated snapshot retains capture");
            auto switched = state;
            if (seek)
            {
                switched.media.selectedSourceId = L"player-b";
                switched.media.position = 75;
            }
            else
            {
                auto& devices = input ? switched.audio.inputs : switched.audio.outputs;
                devices.front().isDefault = false;
                devices.push_back({L"replacement", devices.front().name, true});
                devices.back().volume = .75;
            }
            card.SetSnapshot(switched);
            const auto* replacement = card.Regions().Find(id);
            Require(GetCapture() != card.Handle() && card.CurrentInteraction().pressed == 0 &&
                card.CurrentInteraction().sliderId == 0 && displayed() == .75 && replacement && replacement->enabled,
                "changing a still-enabled target cancels the drag immediately");
            card.OnPointer(WM_MOUSEMOVE, end, true);
            card.OnPointer(WM_LBUTTONUP, end, false);
            Require(services.requests == beforeSwitch, "neither capture loss nor late input writes to a replacement");

            // The pointer left keyboard focus on the slider. Exercise the actual
            // key and Alt+key paths without acknowledging intermediate requests.
            const auto arrow = [&](UINT message, UINT key, float expected) {
                const auto count = services.requests;
                SendMessageW(card.Handle(), message, key, message == WM_SYSKEYDOWN ? (1L << 29) | 1 : 1);
                Require(services.requests > count && services.action == action &&
                    std::abs(displayed() - expected) < .00001 && services.payload == std::to_wstring(expected),
                    "arrow uses this slider's projected position");
            };
            arrow(WM_KEYDOWN, VK_RIGHT, .80f);
            card.SetSnapshot(switched);
            arrow(WM_SYSKEYDOWN, VK_RIGHT, .85f);
            arrow(WM_SYSKEYDOWN, VK_RIGHT, .90f);
            arrow(WM_KEYDOWN, VK_LEFT, .85f);
            card.SetSnapshot(state);
            Require(card.CurrentInteraction().sliderId == 0 && displayed() == .25,
                "a new target discards the previous keyboard projection");
            arrow(WM_KEYDOWN, VK_RIGHT, .30f);
            card.AcknowledgeSlider(action, false);
            arrow(WM_KEYDOWN, VK_LEFT, .20f);

            if (seek)
            {
                state.media.selectedSourceId.clear();
                card.SetSnapshot(state);
                press(center);
                const auto beforeRename = services.requests;
                state.media.source = L"Another player";
                card.SetSnapshot(state);
                card.OnPointer(WM_LBUTTONUP, center, false);
                Require(GetCapture() != card.Handle() && card.CurrentInteraction().sliderId == 0 &&
                    services.requests == beforeRename, "without a source ID, a changed player cancels seeking");
            }
            else
            {
                const int otherId = input ? 202 : 212;
                for (auto n = card.Regions().All().size(); n && card.CurrentInteraction().focused != otherId; --n)
                    SendMessageW(card.Handle(), WM_KEYDOWN, VK_TAB, 0);
                Require(card.CurrentInteraction().focused == otherId, "tab can reach the other volume slider");
                SendMessageW(card.Handle(), WM_KEYDOWN, VK_RIGHT, 0);
                Require(services.action == (input ? L"setVolume:output" : L"setVolume:input") &&
                    services.payload == std::to_wstring(.05f), "volume projections stay on their own flow");

                press(center);
                const auto beforeDefaultLoss = services.requests;
                endpoints.front().isDefault = false;
                card.SetSnapshot(state);
                Require(GetCapture() != card.Handle() && card.CurrentInteraction().sliderId == 0 &&
                    services.requests == beforeDefaultLoss, "losing the default cancels even if the fallback is identical");
                press(center);
                const auto beforeRemoval = services.requests;
                endpoints.clear();
                card.SetSnapshot(state);
                card.OnPointer(WM_LBUTTONUP, center, false);
                Require(GetCapture() != card.Handle() && card.CurrentInteraction().sliderId == 0 &&
                    services.requests == beforeRemoval, "removing the endpoint cannot commit a gesture");
            }
        }
    }
}

static void CheckTrafficSelectionMotion(const Cards::TrafficState& state)
{
    const auto& today = state.days.at(96);
    const auto& zero = state.days.at(0);
    const auto& unknown = state.days.at(3);
    Cards::TrafficSelectionMotion motion;
    motion.Start(today, zero, 1000);
    const auto start = motion.Sample(zero, 1000);
    Require(start.week == today.week && start.weekday == today.weekday && start.opacity == 1 &&
        start.outgoing && start.outgoing->date == today.date && start.outgoing->totalKiB == today.totalKiB,
        "selection starts at the actual old cell and reading");
    const auto redirect = [&](const auto& from, const auto& to, ULONGLONG now)
    {
        const auto before = motion.Sample(from, now);
        motion.Start(from, to, now);
        const auto after = motion.Sample(to, now);
        Require(std::abs(before.week - after.week) < .001f && std::abs(before.weekday - after.weekday) < .001f &&
            std::abs(before.opacity - after.opacity) < .001f, "retargeting preserves ring and reading opacity");
        return after;
    };
    const auto early = redirect(zero, unknown, 1020);
    Require(early.week > zero.week && early.week < today.week && early.opacity > 0 && early.opacity < 1 &&
        early.outgoing && early.outgoing->date == today.date, "a skipped target never flashes during fade-out");
    const auto incoming = motion.Sample(unknown, 1080);
    Require(!incoming.outgoing && incoming.opacity > 0 && incoming.opacity < 1, "new reading fades in alone");
    const auto late = redirect(unknown, zero, 1080);
    Require(late.outgoing && late.outgoing->date == unknown.date && !late.outgoing->known,
        "interrupted unknown reading stays unknown");
    const auto reversed = redirect(zero, unknown, 1090);
    Require(!reversed.outgoing, "returning to the visible date reverses its fade");
    const auto end = motion.Sample(unknown, 1300);
    Require(motion.Finished(1300) && end.week == unknown.week && end.weekday == unknown.weekday &&
        !end.outgoing && end.opacity == 1, "selection settles exactly on the latest date");
}

static void CheckCardPaging(Cards::CardEnvironment environment)
{
    using namespace Cards;
    const auto first = reinterpret_cast<HWND>(1), second = reinterpret_cast<HWND>(2);
    Layout::PageWheel wheel;
    Require(wheel.Consume(first, -40) == 0 && wheel.Consume(first, -40) == 0 &&
        wheel.Consume(first, -40) == 1, "high resolution wheel accumulates one page per detent");
    Require(wheel.Consume(first, -60) == 0 && wheel.Consume(second, -60) == 0 &&
        wheel.Consume(second, -60) == 1, "wheel remainder never leaks across hovered cards");
    wheel.Consume(second, -60); wheel.Consume(nullptr, 0);
    Require(wheel.Consume(second, -60) == 0, "leaving a card resets partial detents");
    wheel.Reset();
    Require(wheel.Consume(first, 240) == -2, "wheel direction and multiple detents");

    {
        Services service;
        Snapshot history;
        auto& state = history.traffic;
        state.available = true;
        state.weeks = Layout::TrafficWeeks;
        state.maxWeeksBack = 38;
        const auto start = std::chrono::sys_days{std::chrono::year{2026}/7/20};
        const auto populate = [&](int back)
        {
            state.days.clear();
            state.weeksBack = back;
            for (int i = 0; i < state.weeks * 7; ++i)
            {
                const auto date = std::chrono::year_month_day{start + std::chrono::days{i} - std::chrono::weeks{back}};
                wchar_t key[16]{};
                swprintf_s(key, L"%04d-%02u-%02u", int(date.year()), unsigned(date.month()), unsigned(date.day()));
                TrafficDay day;
                day.week = i / 7; day.weekday = i % 7; day.date = key;
                day.isFuture = !back && i > 96; day.isToday = !back && i == 96;
                day.known = !day.isFuture && i != 3; day.totalKiB = i * 1024;
                day.level = day.isFuture ? -1 : !day.known ? 0 : i == 0 ? 1 : 3;
                if (day.isToday) state.today = key;
                state.days.push_back(day);
            }
        };
        populate(0);
        const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1200;
        const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1200;
        auto appearance = environment;
        appearance.reducedMotion = appearance.highContrast = false;
        appearance.material.kind = MaterialKind::Solid;
        CardWindow traffic(Kind::Traffic, service);
        Require(traffic.Create(appearance, GetModuleHandleW(nullptr)), "create traffic interaction fixture");
        CheckTrafficSelectionMotion(state);
        traffic.Place({x, y, x + 480, y + 355}, 1.25f);
        traffic.Show(false);
        traffic.SetSnapshot(history);
        const auto& regions = traffic.Regions();
        const auto id = [&](int index) { return state.CellId(state.days.at(index)); };
        Require(regions.All().size() == 101 && regions.Find(id(97)) && !regions.Find(id(97))->enabled &&
            regions.Find(id(96))->selected && regions.Find(id(96))->name.find(L"96 MB") != std::wstring::npos &&
            regions.Find(id(3))->name.find(L"未记录") != std::wstring::npos &&
            regions.Find(Layout::TrafficPrevious)->enabled && !regions.Find(Layout::TrafficNext)->enabled,
            "98 heatmap cells plus paging buttons, accessible values and bounds");
        for (int button : {Layout::TrafficPrevious, Layout::TrafficToday, Layout::TrafficNext})
        {
            const auto rect = regions.Find(button)->bounds;
            Require(rect.bottom == Layout::HeightTraffic - Layout::Padding &&
                rect.top == regions.Find(Layout::TrafficToday)->bounds.top && rect.top > Layout::TrafficCalendarBottom,
                "calendar navigation shares a center and leaves the standard bottom inset");
        }
        const auto expectSettled = [&](const char* message)
        {
            const auto paints = traffic.ContentPaintCount();
            traffic.Tick();
            Require(traffic.ContentPaintCount() == paints, message);
        };
        expectSettled("first history reply has no outgoing selection");
        const auto selectDay = [&](int index)
        {
            state.Select(state.days.at(index).date);
            traffic.SetSnapshot(history);
            const auto* current = traffic.CurrentSnapshot().traffic.Selected();
            const auto* region = regions.Find(id(index));
            Require(region && region->selected && current && current->date == state.days.at(index).date,
                "selection and automation update before the first animation tick");
        };
        selectDay(3);
        Require(traffic.CurrentSnapshot().traffic.SelectedUsage() == L"未记录", "unknown day stays unknown");
        selectDay(0);
        Require(!regions.Find(id(3))->selected && traffic.CurrentSnapshot().traffic.SelectedUsage() == L"0 MB",
            "a rapid second selection exposes recorded zero immediately");
        const auto frames = traffic.ContentPaintCount();
        const auto builds = traffic.RegionBuildCount();
        ++state.revision;
        selectDay(0);
        Require(traffic.ContentPaintCount() == frames && traffic.CurrentSnapshot().traffic.revision == state.revision,
            "revision-only refresh and same-day selection leave the current frame alone");
        Require(PumpFor(260, traffic.Handle()) > 0 && traffic.ContentPaintCount() > frames &&
            traffic.RegionBuildCount() == builds, "selection alone drives frames without rebuilding UIA regions");
        const auto settled = traffic.ContentPaintCount();
        Require(PumpFor(80, traffic.Handle()) == 0 && traffic.ContentPaintCount() == settled,
            "settled calendar selection stops the frame timer");
        state.days[0].totalKiB = 1024;
        traffic.SetSnapshot(history);
        Require(regions.Find(id(0))->name.find(L"1 MB") != std::wstring::npos,
            "automatic refresh immediately updates the selected cell value");
        expectSettled("refresh of the same date does not animate");
        for (bool contrast : {false, true})
        {
            selectDay(1);
            auto instant = appearance;
            instant.highContrast = contrast;
            instant.reducedMotion = !contrast;
            traffic.ApplyEnvironment(instant);
            expectSettled("accessibility settings settle an active selection");
            selectDay(0);
            expectSettled("accessibility settings suppress further selection frames");
            traffic.ApplyEnvironment(appearance);
        }
        selectDay(2);
        if (LiquidGlassBrush::EffectsEnabled())
        {
            auto glass = appearance;
            glass.material.kind = MaterialKind::LiquidGlass;
            traffic.ApplyEnvironment(glass);
            Require(traffic.HasLiquidGlass(), "calendar glass fixture requires active lenses");
            expectSettled("switching to glass settles the moving ring");
            selectDay(96);
            selectDay(1);
            Require(!regions.Find(id(96))->selected, "glass reversal commits only the latest selection");
            const auto summaryFrames = traffic.StaticPaintCount();
            const auto gridFrames = traffic.DynamicPaintCount();
            const auto gridRegions = traffic.RegionBuildCount();
            Require(PumpFor(260, traffic.Handle()) > 0 && traffic.StaticPaintCount() > summaryFrames,
                "glass reversal animates the ring and reading on the summary surface");
            std::cout << "Glass selection summary frames=" << traffic.StaticPaintCount() - summaryFrames
                << " extra calendar frames=" << traffic.DynamicPaintCount() - gridFrames << std::endl;
            Require(traffic.DynamicPaintCount() == gridFrames && traffic.RegionBuildCount() == gridRegions,
                "glass selection must reuse the committed calendar and accessibility regions");
            expectSettled("glass summary stops updating after the transition");
            selectDay(96);
            traffic.Hide(false);
            traffic.Show(false);
            Require(regions.Find(id(96))->selected, "reopening glass retains the selection");
            expectSettled("reopening glass discards the interrupted ring motion");
            traffic.ApplyEnvironment(appearance);
            selectDay(2);
        }
        SendMessageW(traffic.Handle(), WM_KEYDOWN, VK_TAB, 0);
        Require(traffic.CurrentInteraction().focused != 0, "a visible card can take keyboard focus");
        service.action.clear();
        EnableWindow(traffic.Handle(), FALSE);
        SendMessageW(traffic.Handle(), WM_KEYDOWN, VK_HOME, 0);
        Require(service.action.empty() && !CardAcceptsInput(traffic.Handle()), "disabled cards cannot act on queued keys");
        traffic.Hide(false);
        EnableWindow(traffic.Handle(), TRUE);
        SendMessageW(traffic.Handle(), WM_KEYDOWN, VK_HOME, 0);
        Require(service.action.empty() && !CardAcceptsInput(traffic.Handle()), "hidden cards cannot act on queued keys");
        traffic.Show(false);
        Require(traffic.CurrentInteraction().focused == 0 && !traffic.OnKey(VK_RETURN, false, false),
            "a rearmed card cannot activate a stale focus target");
        SendMessageW(traffic.Handle(), WM_KEYDOWN, VK_HOME, 0);
        Require(service.action == L"traffic:today" && CardAcceptsInput(traffic.Handle()), "shown cards accept keyboard input again");
        expectSettled("reopening never resumes a stale selection");
        state.FollowToday();
        traffic.SetSnapshot(history);
        const auto point = [&](int target)
        {
            const auto rect = regions.Find(target)->bounds;
            return POINT{ x + static_cast<LONG>((rect.left + rect.right) * .625f),
                y + static_cast<LONG>((rect.top + rect.bottom) * .625f) };
        };
        const auto click = [&](int target)
        {
            const auto at = point(target);
            service.action.clear();
            traffic.OnPointer(WM_LBUTTONDOWN, at, true);
            traffic.OnPointer(WM_LBUTTONUP, at, false);
        };
        const int original = id(15);
        click(original);
        Require(service.action == L"selectDay:" + state.days[15].date, "scaled cell maps to its exact date");
        state.Select(state.days[15].date);
        traffic.SetSnapshot(history);
        Require(regions.Find(original)->selected && !regions.Find(id(96))->selected &&
            traffic.CurrentSnapshot().traffic.SelectedUsage() == L"15 MB", "selection moves the daily headline");
        click(id(97));
        Require(service.action.empty(), "future dates cannot be selected");
        click(Layout::TrafficPrevious);
        Require(service.action == L"traffic:older", "older traffic control");
        populate(1);
        traffic.SetSnapshot(history);
        Require(traffic.PageTransitionRunning() && regions.Find(Layout::TrafficNext)->enabled &&
            original == id(22) && regions.Find(original)->selected, "animated calendar retains date identity");
        for (int back : {3, 2, 7, 4})
        {
            populate(back);
            traffic.SetSnapshot(history);
            Require(traffic.PageTransitionRunning(), "interrupted week slide remains responsive");
        }
        const auto down = point(id(5));
        service.action.clear();
        traffic.OnPointer(WM_LBUTTONDOWN, down, true);
        Require(!traffic.PageTransitionRunning(), "a press settles a moving calendar");
        populate(6);
        traffic.SetSnapshot(history);
        traffic.OnPointer(WM_LBUTTONUP, down, false);
        Require(service.action.empty(), "calendar movement cannot retarget a pending click");
        Require(traffic.OnKey(VK_HOME, false, false) && service.action == L"traffic:today", "return to today by keyboard");
        populate(state.maxWeeksBack);
        traffic.SetSnapshot(history);
        Require(!regions.Find(original) && traffic.CurrentSnapshot().traffic.SelectedUsage() == L"15 MB",
            "paging offscreen preserves the chosen reading");
        expectSettled("paging cancels selection frames without disturbing the compositor slide");
        selectDay(5);
        Require(!traffic.PageTransitionRunning(), "non-pointer selection also settles a moving calendar");
        expectSettled("a retained offscreen reading cannot supply a stale animation origin");
        appearance.reducedMotion = true;
        traffic.ApplyEnvironment(appearance);
        populate(1);
        traffic.SetSnapshot(history);
        populate(state.maxWeeksBack);
        traffic.SetSnapshot(history);
        Require(!traffic.PageTransitionRunning() && !regions.Find(Layout::TrafficPrevious)->enabled &&
            !regions.Find(original), "reduced motion updates immediately and retires old dates");
        traffic.Hide(false);
    }

    Snapshot fixture;
    fixture.peripheralBattery.mode = L"detailed";
    for (int count = 1; count <= 5; ++count)
    {
        PeripheralDevice device;
        device.id = std::to_wstring(count); device.name = L"Synthetic device " + device.id;
        device.kind = L"mouse"; device.state = L"online"; device.canRead = device.showInCard = true;
        device.batteries.push_back({L"main", count * 10, L"", false, false});
        fixture.peripheralBattery.devices.push_back(device);
        Require(Paint::MeasureHeight(Kind::PeripheralBattery, fixture, environment, 384) ==
            100 + std::min(count, 4) * 50, "detailed height follows visible rows");
    }
    Require(Paint::MeasureHeight(Kind::PeripheralBattery, fixture, environment, 384, 1) == 150,
        "five-device last page has no three-row blank space");
    struct PageServices : Services
    {
        CardWindow* card{};
        void OnPageLayoutChanged() override
        {
            auto bounds = card->Bounds();
            bounds.bottom = bounds.top + static_cast<LONG>(Paint::MeasureHeight(card->CardKind(),
                card->CurrentSnapshot(), card->Environment(), 384, card->PeripheralPage()));
            card->PrepareGroupReflow(bounds, 1);
            card->CommitGroupBounds(bounds);
            card->Place(bounds, 1);
        }
    } services;
    environment.reducedMotion = false; environment.highContrast = false;
    const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1200;
    const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1200;
    CardWindow peripheral(Kind::PeripheralBattery, services); services.card = &peripheral;
    Require(peripheral.Create(environment, GetModuleHandleW(nullptr)), "create paging peripheral");
    peripheral.SetSnapshot(fixture); peripheral.Place({x, y, x + 384, y + 300}, 1); peripheral.Show(false);
    peripheral.TurnPage(1);
    Require(peripheral.PeripheralPage() == 1 && peripheral.MeasuredHeightDip() == 150 &&
        peripheral.PageTransitionRunning(), "tail page resizes and starts Composition transition");
    for (const auto& region : peripheral.Regions().All())
        Require(region.bounds.bottom <= 150, "tail-page controls stay inside measured height");
    peripheral.TurnPage(-1); peripheral.TurnPage(1);
    const auto paints = peripheral.ContentPaintCount();
    Require(PumpFor(260, peripheral.Handle()) == 0 && !peripheral.PageTransitionRunning() &&
        peripheral.ContentPaintCount() == paints, "rapid reverse paging completes without frame repaint timers");
    peripheral.TurnPage(1);
    Require(!peripheral.PageTransitionRunning(), "last-page wheel is a no-op");
    fixture.peripheralBattery.devices.resize(2); peripheral.SetSnapshot(fixture); services.OnPageLayoutChanged();
    Require(peripheral.PeripheralPage() == 0 && peripheral.MeasuredHeightDip() == 200,
        "removing tail devices clamps page and height");
    peripheral.Hide(false);

    fixture.weather.city = L"Test city"; fixture.weather.temperature = L"23"; fixture.weather.hasData = true;
    fixture.weather.hourly.resize(30); fixture.weather.forecast.resize(7);
    CardWindow weather(Kind::Weather, services); services.card = &weather;
    Require(weather.Create(environment, GetModuleHandleW(nullptr)), "create paging weather");
    weather.SetSnapshot(fixture); weather.Place({x, y, x + 384, y + 388}, 1); weather.Show(false);
    Require(weather.Regions().Find(404)->name == L"小时" && weather.Regions().Find(405)->name == L"多日",
        "weather tabs expose the updated accessible labels");
    weather.TurnPage(99);
    Require(weather.CurrentSnapshot().weather.forecastOffset == 18 && !weather.Regions().Find(407)->enabled,
        "hourly paging shares the 24-hour painter limit");
    weather.SetWeatherView(true);
    Require(weather.PageTransitionRunning() && weather.CurrentSnapshot().weather.forecastOffset == 0,
        "view change starts animation at first page");
    weather.TurnPage(1);
    Require(weather.CurrentSnapshot().weather.forecastOffset == 5, "daily pages contain five days");
    fixture.weather.forecast.resize(1); weather.SetSnapshot(fixture);
    Require(weather.CurrentSnapshot().weather.forecastOffset == 0, "weather refresh clamps page to available data");
    environment.reducedMotion = true; weather.ApplyEnvironment(environment); weather.SetWeatherView(false);
    Require(!weather.PageTransitionRunning(), "reduced motion disables page transitions");
    environment.reducedMotion = false; weather.ApplyEnvironment(environment); weather.TurnPage(1);
    weather.Hide(false);
    Require(!weather.PageTransitionRunning(), "hide releases outgoing page animation");
    std::cout << "Card page layout, wheel detents, weather limits and interruptible transitions passed.\n";
}

static void CheckPeripheralBattery(Cards::CardEnvironment environment)
{
    using namespace Cards;
    static_assert(static_cast<int>(Kind::Update) == 4);
    Kind parsed{};
    Require(KindFromId(L"peripheralBattery", parsed) && parsed == Kind::PeripheralBattery &&
        !KindFromId(L"update", parsed), "new ordinary card preserves update identity");
    Snapshot snapshot;
    Protocol::Changes changes;
    Require(Protocol::ApplySnapshot(snapshot, LR"({"peripheralBattery":{"version":1,"revision":10,"mode":"compact","devices":[
        {"id":"mouse","name":"Synthetic mouse","kind":"mouse","state":"online","canRead":true,"showInCard":true,"batteries":[{"role":"main","percentage":0,"charging":false}]},
        {"id":"keyboard","name":"Synthetic keyboard","kind":"keyboard","state":"sleeping","canRead":true,"showInCard":true,"batteries":[{"percentage":null,"levelText":"Low","estimated":true,"charging":null}]},
        {"id":"earbuds","name":"Synthetic earbuds","kind":"earbuds","state":"online","canRead":true,"showInCard":true,"batteries":[{"role":"left","percentage":15},{"role":"right","percentage":80,"charging":true},{"role":"case","percentage":45}]},
        {"id":"pen","name":"Synthetic pen","kind":"pen","state":"disconnected","canRead":true,"showInCard":true,"stale":true},
        {"id":"hidden","canRead":true,"showInCard":false},
        {"id":"unsupported","state":"unsupported","showInCard":true,"canRead":true},
        {"id":"identity","compatibility":"identityOnly","showInCard":true,"canRead":true},
        {"id":"mouse","name":"duplicate","canRead":true,"showInCard":true}
    ]}})", changes) && changes.peripheralBattery, "parse peripheral state independently");
    auto& state = snapshot.peripheralBattery;
    Require(state.devices.size() == 7 && state.Selected().size() == 4 && state.Visible(),
        "stable identity, selected eligibility and deduplication");
    Require(state.devices[0].batteries[0].percentage == 0 && state.devices[0].batteries[0].charging == false &&
        !state.devices[1].batteries[0].percentage && !state.devices[1].batteries[0].charging.has_value() &&
        state.devices[1].batteries[0].levelText == L"Low" && state.devices[1].batteries[0].estimated &&
        !state.devices[2].batteries[0].charging.has_value(), "missing/null readings differ from zero and false");
    Require(state.PageSize() == 3 && state.PageCount() == 2 && state.ClampPage(99) == 1 && state.ClampPage(-1) == 0,
        "compact three per page with bounded local page");
    auto filtered = state; filtered.hideDisconnected = true;
    Require(filtered.Selected().size() == 3 && filtered.PageCount() == 1, "hide disconnected filters only eligible selection");
    filtered.devices.clear();
    Require(!filtered.Visible() && filtered.PageCount() == 1, "empty selection creates no card");
    Protocol::Changes repeated;
    Require(Protocol::ApplySnapshot(snapshot, LR"({"peripheralBattery":{"version":1,"revision":10,"devices":[]}})", repeated) &&
        !repeated.peripheralBattery && state.devices.size() == 7, "duplicate peripheral revision cannot repaint or clear readings");
    Require(!Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":1,"revision":9,"devices":[]})") &&
        !Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":3,"revision":11,"devices":[]})") &&
        !Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":2,"revision":11,"devices":[]})") &&
        !Protocol::ApplyPeripheralBatteryReply(state, LR"({"version":1,"devices":[]})"), "reject stale, unsupported and missing revisions");
    auto invalid = state;
    Require(Protocol::ApplyPeripheralBatteryReply(invalid, LR"({"version":1,"revision":11,"devices":[{"id":"invalid","canRead":true,"showInCard":true,"batteries":[{"percentage":101},{"percentage":-1},{"percentage":1.5},{"percentage":"0"},{}]}]})"),
        "parse invalid numeric reading fixture");
    for (const auto& battery : invalid.devices.front().batteries)
        Require(!battery.percentage, "invalid percentages remain unknown");
    auto reset = snapshot; Protocol::ResetRevisions(reset);
    Require(Protocol::ApplyPeripheralBatteryReply(reset.peripheralBattery, LR"({"version":1,"revision":0,"devices":[]})"),
        "connection reset accepts restarted revision counter");
    Require(Layout::WidthDip(Kind::PeripheralBattery) == 384 &&
        Paint::MeasureHeight(Kind::PeripheralBattery, snapshot, environment, 384) == 200, "compact natural shape");

    Services services;
    CardWindow card(Kind::PeripheralBattery, services);
    Require(card.Create(environment, GetModuleHandleW(nullptr)), "create isolated peripheral fixture");
    card.SetSnapshot(snapshot);
    const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1000, y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1000;
    card.Place({x, y, x + 384, y + 200}, 1);
    card.Show(false);
    Require(card.Regions().Find(612) && !card.Regions().Find(613) && card.Regions().Find(603)->enabled &&
        !card.Regions().Find(602)->enabled, "compact renders exactly three devices and page actions");
    Require(card.Regions().Find(610)->bounds.top == card.Regions().Find(611)->bounds.top &&
        card.Regions().Find(611)->bounds.top == card.Regions().Find(612)->bounds.top &&
        card.Regions().Find(610)->bounds.right < card.Regions().Find(611)->bounds.left &&
        card.Regions().Find(611)->bounds.right < card.Regions().Find(612)->bounds.left,
        "compact uses three horizontal icon-ring tiles");
    Require(card.Regions().Find(610)->name.find(L"0%") != std::wstring::npos &&
        card.Regions().Find(611)->name.find(L"≈Low") != std::wstring::npos &&
        card.Regions().Find(612)->name.find(L"充电状态未知") != std::wstring::npos,
        "accessible readings preserve percentage, level, estimate and unknown charging");
    auto paints = card.ContentPaintCount();
    auto next = snapshot; next.audio.revision = 100; next.media.position = 20;
    card.SetSnapshot(next);
    Require(card.ContentPaintCount() == paints, "global snapshot does not repaint peripheral card");
    ++next.peripheralBattery.revision;
    card.SetSnapshot(next);
    Require(card.ContentPaintCount() == paints, "revision alone does not repaint peripheral card");
    ++next.peripheralBattery.revision;
    next.peripheralBattery.devices[0].updatedAt = L"2026-11-10T14:20:00+00:00";
    card.SetSnapshot(next);
    Require(card.ContentPaintCount() > paints, "successful-read timestamp refreshes its visible label");
    paints = card.ContentPaintCount();
    auto old = snapshot.peripheralBattery;
    Require(!Protocol::ApplyPeripheralBatteryReply(old, LR"({"version":1,"revision":9,"devices":[]})"),
        "older reply cannot replace a newer reading before delivery to the window");
    ++next.peripheralBattery.revision; next.peripheralBattery.devices[3].stale = false;
    card.SetSnapshot(next);
    Require(card.ContentPaintCount() == paints, "off-page state changes do not repaint the current page");
    const auto click = [&](int id)
    {
        const auto r = card.Regions().Find(id)->bounds;
        const POINT point{x + (r.left + r.right) / 2, y + (r.top + r.bottom) / 2};
        card.OnPointer(WM_LBUTTONDOWN, point, true); card.OnPointer(WM_LBUTTONUP, point, false);
    };
    Require(!card.Regions().Find(604), "removed attribution has no pointer, keyboard or UI Automation region");
    click(610);
    Require(services.action.empty(), "clicking a battery reading never dispatches an unsupported card action");
    click(603);
    Require(card.PeripheralPage() == 1 && !card.Regions().Find(611) && !card.Regions().Find(603)->enabled && services.action.empty(),
        "page action is local and final partial page is bounded");
    card.SetPeripheralPage(999); Require(card.PeripheralPage() == 1, "page bounds remain fixed");
    click(601); Require(services.action == L"refreshPeripheralBatteries", "refresh uses existing command path");
    click(600); Require(services.action == L"peripheralMode:detailed", "mode requests persisted backend readback");
    ++next.peripheralBattery.revision; next.peripheralBattery.mode = L"detailed";
    card.SetSnapshot(next);
    const RECT expanded{x, y, x + 384, y + 300};
    card.PrepareGroupReflow(expanded, 1);
    const auto preparedPaints = card.ContentPaintCount();
    for (LONG height : { 208L, 240L, 272L, 300L })
    {
        const RECT frame{x, y, x + 384, y + height};
        SetWindowPos(card.Handle(), nullptr, x, y, 384, height, SWP_NOZORDER | SWP_NOACTIVATE);
        card.CommitGroupBounds(frame);
        card.Paint();
        Require(card.ContentPaintCount() == preparedPaints && card.MeasuredHeightDip() == 300,
            "resize frames reveal the prepared content without stretching or repainting it");
    }
    card.Place({x, y, x + 384, y + 300}, 1);
    Require(card.ContentPaintCount() == preparedPaints, "settled reflow reuses its prepared content");
    Require(card.PeripheralPage() == 0 && card.Regions().Find(613) && !card.Regions().Find(603)->enabled &&
        Paint::MeasureHeight(Kind::PeripheralBattery, next, environment, 384) == 300, "detailed four per page resets local page");
    for (int i = 0; i < 4; ++i)
    {
        const auto r = card.Regions().Find(610 + i)->bounds;
        Require(r.left == 16 && r.right == 368 && r.top == 52 + i * 50 && r.bottom == r.top + 48,
            "detailed uses four full-width icon/name/state/bar/percentage rows");
    }
    for (const auto& region : card.Regions().All())
        Require(region.bounds.left >= 0 && region.bounds.top >= 0 && region.bounds.right <= 384 && region.bounds.bottom <= 300,
            "all controls and readings remain within fixed shape");
    card.Hide(false);
    const auto hiddenPaints = card.ContentPaintCount();
    ++next.peripheralBattery.revision; next.peripheralBattery.devices[0].batteries[0].percentage = 12;
    card.SetSnapshot(next);
    Require(!card.Tick() && card.ContentPaintCount() == hiddenPaints, "hidden reading changes never animate or paint");
    card.Show(false);
    Require(card.ContentPaintCount() > hiddenPaints && !card.Tick(), "reopen paints latest reading without continuous work");
    environment.reducedMotion = false;
    card.ApplyEnvironment(environment);
    ++next.peripheralBattery.revision; next.peripheralBattery.devices[0].batteries[0].percentage = 13;
    card.SetSnapshot(next);
    const auto changedPaints = card.ContentPaintCount();
    Require(PumpFor(240, card.Handle()) == 0 && card.ContentPaintCount() == changedPaints,
        "changed battery uses finite Composition feedback without frame timers or repeated paints");
    ++next.peripheralBattery.revision;
    next.peripheralBattery.devices[0].batteries[0].charging = true;
    card.SetSnapshot(next);
    ++next.peripheralBattery.revision;
    next.peripheralBattery.devices[0].state = L"disconnected";
    next.peripheralBattery.devices[0].batteries[0].charging.reset();
    card.SetSnapshot(next);
    Require(!card.PageTransitionRunning() && card.Regions().Find(610)->name.find(L"充电") == std::wstring::npos,
        "disconnect immediately retires the outgoing charging layer");
    next.peripheralBattery.devices[0].state = L"online";
    next.peripheralBattery.devices[0].name = L"AirPods Pro 2 — a deliberately long device name that must scroll horizontally";
    next.peripheralBattery.devices[0].brand = L"apple";
    next.peripheralBattery.devices[0].batteries = {
        {L"left", 80, L"", true, false}, {L"right", 80, L"", true, false},
        {L"case", std::nullopt, L"", false, std::nullopt}};
    ++next.peripheralBattery.revision;
    card.SetSnapshot(next);
    Require(card.PeripheralNameAnimationCount() > 0, "overflowing peripheral name has a real Composition animation controller");
    const auto scrollingPaints = card.ContentPaintCount();
    Require(PumpFor(1400, card.Handle()) == 0 && card.ContentPaintCount() == scrollingPaints,
        "name scrolling adds neither card timers nor per-frame surface repaints");
    card.Hide(false);
    Require(card.PeripheralNameAnimationCount() == 0, "hidden peripheral names stop their animations");
    card.Show(false);
    Require(card.PeripheralNameAnimationCount() > 0 && card.ContentPaintCount() == scrollingPaints,
        "reopen resumes cached names without repainting content");
    environment.reducedMotion = true;
    card.ApplyEnvironment(environment);
    Require(card.PeripheralNameAnimationCount() == 0 &&
        card.Regions().Find(610)->name.find(next.peripheralBattery.devices[0].name) != std::wstring::npos,
        "reduced motion keeps the full accessible name without running a marquee");
    environment.reducedMotion = false;
    card.ApplyEnvironment(environment);
    Require(card.PeripheralNameAnimationCount() > 0, "restoring motion rebuilds the name surface");
    environment.highContrast = true;
    card.ApplyEnvironment(environment);
    ++next.peripheralBattery.revision; next.peripheralBattery.devices[0].batteries[0].percentage = 9;
    card.SetSnapshot(next);
    Require(!card.Tick() && card.PeripheralNameAnimationCount() == 0, "high contrast cancels battery and name motion");
    card.Hide(false);
}

static void CheckAiUsage(Cards::CardEnvironment environment)
{
    using namespace Cards;
    static_assert(static_cast<int>(Kind::AiUsage) == 6);
    Kind parsed{};
    Require(KindFromId(L"aiUsage", parsed) && parsed == Kind::AiUsage && Config{}.IsEnabled(parsed), "AI stable id/default");
    Snapshot snapshot;
    Require(!snapshot.aiUsage.Visible() && snapshot.aiUsage.VisibleProviders().empty(), "AI services default to opt-in");
    Protocol::Changes changes;
    Require(Protocol::ApplySnapshot(snapshot, LR"({"quickCards":{"revision":1,"order":["media","traffic"],"enabled":{"traffic":false}},"aiUsage":{"revision":10,"providerId":"codex","status":"partial","quotas":[{"id":"weekly","label":"weekly","usedPercent":19,"windowMinutes":10080,"resetsAt":1800000000}],"days":[{"date":"2026-11-14","tokens":23000000},{"date":"2026-11-13","tokens":0}],"lifetimeTokens":2976664580,"peakDailyTokens":null}})", changes) && changes.aiUsage, "AI snapshot parse");
    Require(snapshot.aiUsage.lifetimeTokens == 2976664580LL && snapshot.aiUsage.days.at(L"2026-11-13") == 0 && !snapshot.aiUsage.days.contains(L"2026-11-12") && !snapshot.aiUsage.peakDailyTokens, "AI 64-bit, zero and unknown remain distinct");
    Require(snapshot.config.order == std::vector<std::wstring>{ L"media", L"traffic", L"peripheralBattery", L"aiUsage", L"display" } &&
        !snapshot.config.IsEnabled(Kind::Traffic), "migration preserves order and visibility before appending missing cards");
    Require(!Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":9,"lifetimeTokens":0})"), "stale AI reply ignored");
    Require(Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":11,"status":"error","error":"unavailable","days":null,"quotas":[{"usedPercent":101}],"lifetimeTokens":null})") && snapshot.aiUsage.days.empty() && snapshot.aiUsage.quotas.empty() && !snapshot.aiUsage.lifetimeTokens, "AI unavailable data does not become zero");
    Protocol::ResetRevisions(snapshot);
    Require(snapshot.aiUsage.revision == -1, "AI reconnect revision reset");
    struct Services : CardHostServices
    {
        void OnRequest(const std::wstring&, const std::wstring&) override {}
        void OnHideCards(const std::wstring&) override {}
        void OnOpenSettings() override {}
        void OnLayoutInvalidated() override {}
    } services;
    CardWindow card(Kind::AiUsage, services);
    Require(card.Create(environment, GetModuleHandleW(nullptr)), "AI native window");
    card.SetSnapshot(snapshot);
    card.Place({-1000,-1000,-616,-600}, 1);
    card.Paint();
    Require(card.Regions().Find(700) && card.Regions().Find(701) && card.Regions().Find(701)->action == L"openAiUsageSettings" && card.Regions().Find(883), "AI refresh, details and 84 accessible day cells");
    Require(Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":20,"providerId":"codex","providerName":"ChatGPT","showApi":false,"enabledServices":{"openai":true,"deepseek":true,"gemini":true,"claude":true},"activityUtc":true,"activityUnit":"requests","providers":[
        {"id":"codex","name":"ChatGPT","mode":"subscription","serviceId":"openai"},
        {"id":"openai-api","name":"ChatGPT API","mode":"api","serviceId":"openai"},
        {"id":"deepseek-web","name":"DeepSeek","mode":"subscription","serviceId":"deepseek"},
        {"id":"deepseek-api","name":"DeepSeek API","mode":"api","serviceId":"deepseek"},
        {"id":"gemini-web","name":"Gemini","mode":"subscription","serviceId":"gemini"},
        {"id":"gemini-api","name":"Gemini API","mode":"api","serviceId":"gemini"},
        {"id":"claude-web","name":"Claude","mode":"subscription","serviceId":"claude"},
        {"id":"claude-api","name":"Claude API","mode":"api","serviceId":"claude"},
        {"id":"untrusted","name":"Bad","mode":"subscription"}],"balances":[{"currency":"CNY","available":"0.00","label":"official available"},{"currency":"USD","available":"12.34567890123456789","label":"credit"},{"currency":"USD","available":0}],"sourceLabel":"official","historyNote":"history unavailable","quotaNote":"quota unknown","days":[{"date":"2026-11-14","tokens":3}]})"), "multi-provider AI snapshot");
    const auto& ai = snapshot.aiUsage;
    Require(ai.providers.size() == 8 && ai.VisibleProviders().size() == 4 && ai.AdjacentProviderId(1) == L"deepseek-web" &&
        ai.AdjacentProviderId(-1) == L"claude-web", "AI catalog whitelist and subscription-only cycling");
    Require(ai.balances.size() == 2 && ai.balances[0].available == L"0.00" && ai.balances[1].available == L"12.34567890123456789" &&
        ai.activityUnit == L"requests" && ai.activityUtc && ai.quotaNote == L"quota unknown", "API monetary strings and activity unit preserved");
    snapshot.aiUsage.showApi = true;
    Require(ai.VisibleProviders().size() == 8 && ai.AdjacentProviderId(1) == L"openai-api", "API toggle enables all eight fixed identities");
    snapshot.aiUsage.providerId = L"deepseek-api";
    snapshot.aiUsage.providerName = L"DeepSeek API";
    card.SetSnapshot(snapshot); card.Paint();
    Require(card.Regions().Find(702)->enabled && card.Regions().Find(703)->enabled &&
        card.Regions().Find(703)->action == L"aiUsageProvider:next" && card.Regions().Find(730)->name.find(L"CNY 0.00") != std::wstring::npos,
        "native chooser and unmodified monetary balance");
    Require(card.AccessibleSummary().find(L"DeepSeek API") != std::wstring::npos, "AI accessibility follows selected provider");
    Require(card.Regions().Find(740)->name.find(L"UTC") != std::wstring::npos &&
        card.Regions().Find(741)->name.starts_with(L"今日 UTC "), "UTC calendar and daily total labels are explicit");
    SYSTEMTIME utc{}; GetSystemTime(&utc);
    wchar_t utcDate[16]{}; swprintf_s(utcDate, L"%04u-%02u-%02u", utc.wYear, utc.wMonth, utc.wDay);
    Require(std::any_of(card.Regions().All().begin(), card.Regions().All().end(), [&](const auto& region)
        { return region.id >= 800 && region.id < 884 && region.name.starts_with(utcDate) && region.name.find(L"未来") == std::wstring::npos; }),
        "current UTC date remains in the calendar and is never future");
    snapshot.aiUsage.showApi = false;
    card.SetSnapshot(snapshot); card.Paint();
    Require(!card.Regions().Find(730) && snapshot.aiUsage.AdjacentProviderId(1) == L"codex", "hidden API data is suppressed and selection recovers to subscription");
    snapshot.aiUsage.showApi = true;
    snapshot.aiUsage.enabledServices[L"deepseek"] = false;
    card.SetSnapshot(snapshot); card.Paint();
    Require(ai.VisibleProviders().size() == 6 && !ai.ProviderVisible(L"deepseek-web") && !ai.ProviderVisible(L"deepseek-api") &&
        !card.Regions().Find(730) && !card.Regions().Find(700)->enabled, "service switch hides both modes and suppresses cached money and refresh");
    for (auto& [service, enabled] : snapshot.aiUsage.enabledServices) enabled = false;
    Require(!ai.Visible() && ai.VisibleProviders().empty() && ai.AdjacentProviderId(1).empty(), "all services off removes native card and choices");
    snapshot.aiUsage.enabledServices[L"claude"] = true;
    Require(ai.Visible() && ai.VisibleProviders().size() == 2 && ai.AdjacentProviderId(1) == L"claude-web", "only enabled service can recover selection");
    Require(Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":21,"providerId":"gemini-web","providerName":"Gemini","enabledServices":{"gemini":true,"openai":"true","untrusted":true},"status":"idle","days":null,"lifetimeTokens":null})") &&
        snapshot.aiUsage.days.empty() && snapshot.aiUsage.balances.empty() && !snapshot.aiUsage.lifetimeTokens && !snapshot.aiUsage.activityUtc,
        "provider switch clears prior provider activity, balances and UTC mode");
    Require(ai.ProviderVisible(L"gemini-web") && !ai.ProviderVisible(L"codex") && !ai.enabledServices.contains(L"untrusted"), "service flags require known keys and booleans");
    Require(!Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":20,"providerId":"codex","days":[{"date":"2026-11-14","tokens":99}]})") &&
        snapshot.aiUsage.providerId == L"gemini-web", "global revision rejects late previous-provider reply");
    Require(!Protocol::ApplyAiUsageReply(snapshot.aiUsage, LR"({"revision":22,"providerId":"evil\\id"})"), "unknown provider cannot enter native preference command");
    snapshot.aiUsage.quotas = {{L"manual", L"手动记录", 20, 0, std::nullopt}};
    card.SetSnapshot(snapshot); card.Paint();
    const auto* manualQuota = card.Regions().Find(710);
    Require(manualQuota && manualQuota->name.find(L"窗口未知") != std::wstring::npos &&
        manualQuota->name.find(L"0 分钟") == std::wstring::npos, "manual unknown window never becomes zero minutes");
    snapshot.aiUsage.quotas = {{L"primary", L"5 小时额度", 10, 300, 1800000000},
        {L"weekly", L"每周额度", 19, 10080, 1800000000}};
    card.SetSnapshot(snapshot); card.Paint();
    const auto* primaryQuota = card.Regions().Find(710);
    const auto* weeklyQuota = card.Regions().Find(711);
    Require(primaryQuota && weeklyQuota && primaryQuota->bounds.top == weeklyQuota->bounds.top &&
        primaryQuota->bounds.right < weeklyQuota->bounds.left && primaryQuota->bounds.left >= Layout::Padding &&
        weeklyQuota->bounds.right <= Layout::CardWidth - Layout::Padding &&
        primaryQuota->name.find(L"剩余 90%") != std::wstring::npos && weeklyQuota->name.find(L"剩余 81%") != std::wstring::npos,
        "two quota windows retain separate values and nonoverlapping in-card columns");

    SYSTEMTIME local{}; GetLocalTime(&local);
    wchar_t currentDate[16]{}; swprintf_s(currentDate, L"%04u-%02u-%02u", local.wYear, local.wMonth, local.wDay);
    snapshot.aiUsage.activityUnit = L"tokens";
    snapshot.aiUsage.days = {{currentDate, 0}, {L"9999-12-31", 99999}};
    card.SetSnapshot(snapshot); card.Paint();
    Require(card.Regions().Find(742) && card.Regions().Find(742)->name == L"峰值 0",
        "known zero peak is zero and ignores future records");
    Require(std::any_of(card.Regions().All().begin(), card.Regions().All().end(), [&](const auto& region) {
        return region.id >= 800 && region.id < 884 && region.name == std::wstring(currentDate) + L"，0 tokens";
    }) && std::any_of(card.Regions().All().begin(), card.Regions().All().end(), [](const auto& region) {
        return region.id >= 800 && region.id < 884 && region.name.find(L"无记录") != std::wstring::npos;
    }), "known zero activity remains distinct from missing days");
    snapshot.aiUsage.days.erase(currentDate);
    card.SetSnapshot(snapshot); card.Paint();
    Require(card.Regions().Find(742) && card.Regions().Find(742)->name == L"峰值 —",
        "future-only records cannot make an unknown visible peak become zero or nonzero");
}

static void CheckCardMotion(Cards::CardEnvironment environment, const Cards::Snapshot& snapshot)
{
    Services services;
    environment.reducedMotion = false;
    Cards::CardWindow card(Cards::Kind::Traffic, services);
    Require(card.Create(environment, GetModuleHandleW(nullptr)), "motion card creation");
    card.SetSnapshot(snapshot);
    const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 1000;
    const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 1000;
    const RECT bounds{x, y, x + 384, y + 284};
    card.Place(bounds, 1);
    card.Show(true);
    int timers = PumpFor(40, card.Handle());
    card.Hide(true);
    timers += PumpFor(20, card.Handle());
    card.Show(true);
    timers += PumpFor(300, card.Handle());
    Require(card.Visible() && IsWindowVisible(card.Handle()) && !card.Tick(),
        "interrupted entrance/exit settles to the latest show request");
    const auto settled = card.Bounds();
    Require(EqualRect(&bounds, &settled), "composition animation keeps card HWND bounds fixed");
    const auto paints = card.ContentPaintCount();
    timers += PumpFor(100, card.Handle());
    Require(card.ContentPaintCount() == paints, "settled static card does not repaint");
    card.Hide(true);
    timers += PumpFor(300, card.Handle());
    Require(!IsWindowVisible(card.Handle()) && !card.Tick(), "batch completion hides card");
    Require(timers == 0, "card open/close animations must not use window frame timers");
    card.Show(true);
    PumpFor(20);
    environment.reducedMotion = true;
    card.ApplyEnvironment(environment);
    Require(card.Visible() && !card.Tick(), "reduced motion finishes an active entrance immediately");
    card.Hide(true);
    Require(!IsWindowVisible(card.Handle()), "reduced motion hides immediately");
    environment.reducedMotion = false;
    card.ApplyEnvironment(environment);
    card.Show(true);
    card.Destroy();
    Cards::CardWindow replacement(Cards::Kind::Traffic, services);
    Require(replacement.Create(environment, GetModuleHandleW(nullptr)), "recreate during pending animation completion");
    replacement.SetSnapshot(snapshot);
    replacement.Place(bounds, 1);
    replacement.Show(false);
    PumpFor(300);
    Require(replacement.Visible() && IsWindowVisible(replacement.Handle()), "old completion cannot hide a recreated card");
    replacement.Hide(true);
    environment.highContrast = true;
    replacement.ApplyEnvironment(environment);
    Require(!IsWindowVisible(replacement.Handle()) && !replacement.Tick(), "high contrast finishes an active exit");
}

static void CheckHoverTransitions(Cards::CardWindow& card, const Cards::Snapshot& snapshot)
{
    const auto scale = card.DpiScale();
    const auto bounds = card.Bounds();
    const auto& regions = card.Regions();
    const auto cell = [&](int index) -> const Cards::Layout::Region& {
        const auto& traffic = snapshot.traffic;
        const auto* region = regions.Find(traffic.CellId(traffic.days.at(index)));
        Require(region && region->enabled, "missing hover target in calendar");
        return *region;
    };
    const auto point = [&](int index) {
        const auto& r = cell(index).bounds;
        return POINT{ bounds.left + static_cast<LONG>((r.left + r.right) * scale / 2),
            bounds.top + static_cast<LONG>((r.top + r.bottom) * scale / 2) };
    };
    const auto move = [&](int index) {
        card.OnPointer(WM_MOUSEMOVE, point(index), false);
        // The real cursor stays on the user's desktop. This fixture supplies
        // leave events explicitly instead of receiving offscreen tracking leave.
        TRACKMOUSEEVENT cancel{ sizeof(cancel), TME_CANCEL | TME_LEAVE, card.Handle(), 0 };
        TrackMouseEvent(&cancel);
        MSG leave{};
        while (PeekMessageW(&leave, card.Handle(), WM_MOUSELEAVE, WM_MOUSELEAVE, PM_REMOVE)) {}
    };
    const auto continuous = [&](auto event) {
        const auto started = GetTickCount64();
        const auto before = card.CurrentInteraction();
        event();
        const auto after = card.CurrentInteraction();
        // Account for real time spent painting: the greatest easing slope is
        // 3/140 per millisecond. Switching targets itself must not add a jump.
        const float tolerance = 0.01f + 3.0f * (GetTickCount64() - started) / 140.0f;
        for (const auto& region : regions.All())
            Require(std::abs(after.Hover(region.id) - before.Hover(region.id)) <= tolerance,
                "interrupted hover continues from the current opacity for every region");
    };
    move(0);
    Sleep(20);
    continuous([&] { move(1); });
    Sleep(20);
    continuous([&] { move(2); });
    Require(card.CurrentInteraction().hover.size() == 3, "multiple outgoing hover fades coexist");
    Sleep(20);
    continuous([&] { move(0); });
    continuous([&] { card.OnMouseLeave(); });
    PumpFor(200);
    Require(card.CurrentInteraction().hover.empty(), "finished hover fade-outs release all state");
    const auto settled = card.ContentPaintCount();
    PumpFor(100);
    Require(card.ContentPaintCount() == settled, "finished fade-outs stop repainting");

    move(0);
    auto disabled = snapshot;
    disabled.traffic.days.front().isFuture = true;
    card.SetSnapshot(disabled);
    Require(card.CurrentInteraction().hover.empty(), "disabled controls immediately lose hover state");
    card.SetSnapshot(snapshot);
    const auto animated = card.Environment();
    for (const bool highContrast : {false, true})
    {
        move(0);
        Sleep(20);
        move(1);
        auto instant = animated;
        instant.highContrast = highContrast;
        instant.reducedMotion = !highContrast;
        card.ApplyEnvironment(instant);
        Require(card.CurrentInteraction().hover.size() == 1 &&
            card.CurrentInteraction().Hover(cell(1).id) == 1.0f,
            "high contrast and reduced motion settle active feedback immediately");
        const auto stopped = card.ContentPaintCount();
        PumpFor(100);
        if (card.ContentPaintCount() != stopped)
            std::cerr << "Hover accessibility check highContrast=" << highContrast << " paints="
                << stopped << "->" << card.ContentPaintCount() << " active-regions="
                << card.CurrentInteraction().hover.size() << '\n';
        Require(card.ContentPaintCount() == stopped, "accessibility modes stop the hover timer");
        card.OnMouseLeave();
        card.ApplyEnvironment(animated);
    }
    move(0);
    card.Hide(true);
    Require(card.CurrentInteraction().hover.empty(), "hiding discards unfinished hover transitions");
    card.Show(false);
}

int wmain(int argc, wchar_t** argv)
{
    if (argc == 2 && wcscmp(argv[1], L"--glass-preview") == 0)
    {
        std::cerr << "Glass preview disabled following a desktop compositor failure.\n";
        return 2;
    }
    SetUnhandledExceptionFilter(ReportCrash);
    std::cout.setf(std::ios::unitbuf);
    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        if (argc == 2 && (wcscmp(argv[1], L"--peripheral-aliases") == 0 || wcscmp(argv[1], L"--render-check") == 0))
        {
            {
                Cards::Graphics graphics;
                Require(graphics.Initialize(), "offscreen fixture graphics initialization");
                if (wcscmp(argv[1], L"--render-check") == 0) CheckRenderingDrivers(graphics);
                else TestPeripheralAliasesAndLayout(graphics);
            }
            winrt::uninit_apartment();
            return 0;
        }
        if (argc == 3 && (wcscmp(argv[1], L"--traffic-preview") == 0 || wcscmp(argv[1], L"--peripheral-preview") == 0 ||
            wcscmp(argv[1], L"--card-gallery") == 0))
        {
            {
                Cards::Graphics graphics;
                Require(graphics.Initialize(), "preview graphics initialization");
                if (wcscmp(argv[1], L"--card-gallery") == 0) ExportCardGallery(graphics, argv[2]);
                else if (wcscmp(argv[1], L"--peripheral-preview") == 0) WritePeripheralPreviews(graphics, argv[2]);
                else WriteTrafficPreviews(graphics, argv[2]);
            }
            winrt::uninit_apartment();
            std::cout << "Static card previews exported using the product painter.\n";
            return 0;
        }
        // Match the native root: retain preflight across all card STA lifetimes.
        wchar_t executable[32768]{};
        Require(GetModuleFileNameW(nullptr, executable, ARRAYSIZE(executable)) != 0, "probe executable path");
        WinUiRuntime appRuntime;
        winrt::check_hresult(appRuntime.Initialize(std::filesystem::path(executable).parent_path() /
            L"UI/Microsoft.WindowsAppRuntime.Bootstrap.dll"));
        if (argc >= 2 && wcscmp(argv[1], L"--measure-glass") == 0)
        {
            Require(argc == 3, "Expected --measure-glass <output.json>");
            MeasureCardGlass(argv[2]);
            appRuntime.Reset();
            winrt::uninit_apartment();
            return 0;
        }
        {
            // Real control envelopes and card snapshots must agree even for
            // the optional cards. Keep the legacy no-revision frame accepted.
            using winrt::Windows::Data::Json::JsonObject;
            Cards::DisplayState display;
            Require(Cards::Protocol::ApplyDisplayReply(display, LR"({"revision":1,"monitors":[{"id":"A","showRefreshRate":true,"refreshRates":[60,144]}]})") &&
                display.monitors.size() == 1 && display.monitors.front().showRefreshRate && display.monitors.front().refreshRates.size() == 2,
                "display refresh selector snapshot");
            Require(!Cards::Protocol::ApplyDisplayReply(display, LR"({"revision":1,"monitors":[]})") &&
                display.monitors.size() == 1, "unchanged display revision must not repaint the group");
            Cards::Config control;
            const auto init = JsonObject::Parse(LR"({"type":"initialize","quickCards":{"revision":2,"resourceMode":"OnDemand","columns":{"aiUsage":0},"enabled":{"aiUsage":false}}})");
            Require(Cards::ReadCardConfiguration(init, control) && control.OnDemand() &&
                control.revision == 2 && control.columns.at(L"aiUsage") == 0 && !control.IsEnabled(Cards::Kind::AiUsage),
                "startup handshake must configure ordinary cards");
            Require(!Cards::ReadCardConfiguration(JsonObject::Parse(
                LR"({"action":"quickCards","payload":{"revision":1,"resourceMode":"Resident"}})"), control) && control.OnDemand(),
                "older command cannot replace startup resource mode");
            Require(Cards::ReadCardConfiguration(JsonObject::Parse(
                LR"({"action":"quickCards","payload":{"revision":3,"resourceMode":"Resident"}})"), control) && !control.OnDemand(),
                "live configuration accepts a newer revision");
            Require(Cards::ReadCardConfiguration(JsonObject::Parse(
                LR"({"type":"frame","quickCards":{"resourceMode":"OnDemand"}})"), control) && control.OnDemand(),
                "legacy unversioned configuration frame");
        }
        {
            Cards::TrafficState traffic;
            Require(Cards::Protocol::ApplyTrafficReply(traffic,
                LR"({"revision":2,"today":"2026-12-15","weeks":14,"weeksBack":0,"maxWeeksBack":38,"totalKiB":999999,"peakKiB":3072,"days":[{"week":12,"weekday":5,"date":"2026-12-12","known":true,"totalKiB":3072},{"week":12,"weekday":6,"date":"2026-12-13","known":true,"totalKiB":0},{"week":13,"weekday":0,"date":"2026-12-14","known":false},{"week":13,"weekday":1,"date":"2026-12-15","known":true,"totalKiB":1024,"isToday":true},{"week":13,"weekday":2,"date":"2026-12-16","isFuture":true}]})"),
                "scrollable traffic reply");
            Require(traffic.SelectedUsage() == L"1 MB" && traffic.weeks == 14 && traffic.maxWeeksBack == 38,
                "traffic defaults to today, not the all-days total");
            traffic.Select(L"2026-12-13");
            Require(traffic.SelectedUsage() == L"0 MB", "a recorded zero is visible");
            traffic.Select(L"2026-12-14");
            Require(traffic.SelectedUsage() == L"未记录", "no reading differs from a recorded zero");
            traffic.Select(L"2026-12-12");
            traffic.Select(L"2026-12-16");
            Require(traffic.SelectedUsage() == L"3 MB", "future cannot replace explicit selection");
            Require(!Cards::Protocol::ApplyTrafficReply(traffic, LR"({"revision":1,"days":[]})") &&
                traffic.SelectedUsage() == L"3 MB", "older traffic reply ignored");
            Require(Cards::Protocol::ApplyTrafficReply(traffic,
                LR"({"revision":3,"today":"2026-12-15","weeks":14,"weeksBack":1,"maxWeeksBack":38,"days":[{"week":13,"weekday":5,"date":"2026-12-12","known":true,"totalKiB":4096,"uploadKiB":1024}]})") &&
                traffic.SelectedUsage() == L"4 MB" && traffic.Selected()->Breakdown() == L"上传 1 MB  ·  下载 3 MB" &&
                traffic.weeksBack == 1, "page shift keeps the selected date");
            Require(Cards::Protocol::ApplyTrafficReply(traffic,
                LR"({"revision":4,"today":"2026-12-15","weeks":14,"weeksBack":24,"maxWeeksBack":38,"days":[{"week":13,"weekday":0,"date":"2026-06-29","known":true,"totalKiB":1024}]})") &&
                traffic.Selected()->date == L"2026-12-12" && traffic.SelectedUsage() == L"4 MB",
                "scrolling past a clicked date keeps its refreshed value, never the boundary day");
            Require(traffic.Selected()->uploadKiB == 1024, "retained reading keeps its split when scrolled away");
            Require(Cards::Protocol::ApplyTrafficReply(traffic,
                LR"({"revision":5,"today":"2026-12-15","days":[{"week":11,"weekday":1,"date":"2026-12-15","isToday":true,"known":true,"totalKiB":2048}]})") &&
                traffic.weeks == 12 && traffic.maxWeeksBack == 0 && traffic.SelectedUsage() == L"2 MB",
                "legacy traffic data remains selectable");
            traffic.Select(L"2026-12-15");
            Require(Cards::Protocol::ApplyTrafficReply(traffic,
                LR"({"revision":6,"today":"2026-12-16","weeks":14,"weeksBack":0,"maxWeeksBack":38,"days":[{"week":13,"weekday":1,"date":"2026-12-15","known":true,"totalKiB":4096},{"week":13,"weekday":2,"date":"2026-12-16","isToday":true,"known":true,"totalKiB":3072}]})") &&
                traffic.SelectedUsage() == L"4 MB", "a clicked date remains selected across midnight");
            traffic.FollowToday();
            Require(traffic.SelectedUsage() == L"3 MB" && traffic.Selected()->Breakdown().empty(),
                "today resumes following the local day and does not inherit an old split");
            Cards::TrafficState split;
            Require(Cards::Protocol::ApplyTrafficReply(split, LR"({"weeks":14,"days":[
                {"week":0,"weekday":0,"known":true,"totalKiB":0,"uploadKiB":0},
                {"week":0,"weekday":1,"known":true,"totalKiB":4096,"uploadKiB":4097},
                {"week":0,"weekday":2,"known":true,"totalKiB":1024,"uploadKiB":0.5},
                {"week":0,"weekday":3,"known":true,"totalKiB":1024,"uploadKiB":-1},
                {"week":0,"weekday":4,"known":false,"totalKiB":0,"uploadKiB":0},
                {"week":0,"weekday":5,"known":true,"totalKiB":9007199254740992,"uploadKiB":1},
                {"week":0,"weekday":6,"isFuture":true,"known":true,"totalKiB":0,"uploadKiB":0}
            ]})") && split.days.size() == 7 && split.days[0].Breakdown() == L"上传 0 MB  ·  下载 0 MB" &&
                split.days[1].totalKiB == 4096 && std::none_of(split.days.begin() + 1, split.days.end(),
                    [](const auto& day) { return day.uploadKiB.has_value(); }), "traffic split boundaries and legacy totals");
        }
        if (argc == 2 && wcscmp(argv[1], L"--host-contract") == 0)
        {
            TestCardSnapshotOwnership();
            {
                using namespace Cards;
                Snapshot state;
                Kind kind{};
                Require(!KindFromId(L"update", kind), "updates never enter user layout");
                for (const auto& id : state.config.order)
                    Require(KindFromId(id, kind) && id == IdOf(kind), "all configurable card IDs round trip");
                Require(!state.CanDisplay(Kind::Update) && !state.CanDisplay(Kind::PeripheralBattery) &&
                    !state.CanDisplay(Kind::AiUsage), "optional cards need data");
                state.update.phase = L"ready";
                auto& device = state.peripheralBattery.devices.emplace_back();
                device.id = L"fixture";
                device.showInCard = device.canRead = true;
                state.aiUsage.enabledServices[L"openai"] = true;
                Require(state.CanDisplay(Kind::Update) && state.CanDisplay(Kind::PeripheralBattery) &&
                    state.CanDisplay(Kind::AiUsage), "optional cards have data");
                state.config.enabled[L"peripheralBattery"] = state.config.enabled[L"aiUsage"] = false;
                Require(!state.CanDisplay(Kind::PeripheralBattery) && !state.CanDisplay(Kind::AiUsage),
                    "disabled optional cards stay hidden");
                for (auto& [id, enabled] : state.config.enabled) enabled = false;
                Require(state.CanDisplay(Kind::Update), "an update remains independent of disabled ordinary cards");
            }
            CheckStartupPreloadData(true);
            CheckStartupPreloadData();
            // Start returns as soon as the STA can take work. Exercise both
            // commands before any hidden preparation timer can fire.
            {
                Cards::CardHost early;
                Require(early.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "early toggle STA");
                Cards::Config config;
                config.enabled[L"weather"] = true;
                early.ApplyConfig(config);
                early.Toggle({ GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN) });
                WaitForCards(early, 5);
                early.Stop();
                Require(ProbeWindows(L"TaskBarWidgetsCardWindow").empty(), "stop during first animation");
            }
            {
                Cards::CardHost aborted;
                Require(aborted.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "early shutdown STA");
                aborted.Stop();
                Require(ProbeWindows(L"TaskBarWidgetsCardHost").empty(), "shutdown during startup");
            }
            {
                Cards::CardHost motion;
                Require(motion.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "group motion STA");
                Cards::Config config;
                config.enabled[L"weather"] = true;
                const POINT anchor{GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN)};
                motion.ApplyConfig(config);
                WaitForHiddenCards(5);
                motion.Toggle(anchor);
                WaitForCards(motion, 5);
                CheckGroupMotion(motion, anchor, config);
                auto active = ProbeWindows(L"TaskBarWidgetsCardWindow");
                const auto sameWindows = [&] {
                    auto current = ProbeWindows(L"TaskBarWidgetsCardWindow");
                    std::sort(current.begin(), current.end());
                    std::sort(active.begin(), active.end());
                    return active == current;
                };
                config.material.Set(L"LiquidGlass", .35);
                motion.ApplyConfig(config);
                PumpFor(120);
                Require(sameWindows() && motion.Visible(), "a live material change must preserve the visible group");
                motion.Hide(L"material-switch");
                WaitForCards(motion, 0);
                WaitForHiddenCards(5);
                motion.Show(anchor);
                WaitForCards(motion, 5);
                Require(!sameWindows(), "a quiet glass reopen must rebuild on the live device");
                motion.Hide(L"material-switch");
                WaitForCards(motion, 0);
                config.material.Set(L"Solid", .35);
                motion.ApplyConfig(config);
                motion.Show(anchor);
                WaitForCards(motion, 5);
                motion.Stop();
            }
            appRuntime.Reset();
            winrt::uninit_apartment();
            return 0;
        }
        if (argc == 2 && wcscmp(argv[1], L"--slider-check") == 0)
        {
            {
                Cards::Runtime runtime;
                winrt::check_hresult(runtime.Initialize());
                CheckSliderPainting();
            }
            appRuntime.Reset();
            winrt::uninit_apartment();
            std::cout << "Isolated slider checks passed.\n";
            return 0;
        }
        if (argc == 2 && wcscmp(argv[1], L"--ai-usage-check") == 0)
        {
            {
                Cards::Runtime runtime;
                winrt::check_hresult(runtime.Initialize());
                Cards::Graphics graphics;
                Require(graphics.Initialize(), "AI graphics initialization");
                auto compositor = winrt::Windows::UI::Composition::Compositor();
                std::wstring error;
                auto device = graphics.CreateGraphicsDevice(compositor, error);
                Require(device != nullptr, "AI composition device");
                Cards::CardEnvironment environment;
                environment.graphics = &graphics; environment.compositor = compositor; environment.device = device;
                environment.reducedMotion = true;
                for (bool dark : {true, false})
                {
                    environment.dark = dark;
                    CheckAiUsage(environment);
                }
                Require(Cards::Layout::DefaultHeightDip(Cards::Kind::AiUsage) == 400 &&
                    Cards::Layout::WidthDip(Cards::Kind::AiUsage) == Cards::Layout::CardWidth,
                    "AI ordinary card geometry");
                Cards::Config config;
                config.enabled[L"weather"] = false;
                const auto placement = Cards::Layout::PlaceGroup(config, {}, POINT{0,0}, nullptr, false);
                Require(placement.valid && std::any_of(placement.slots.begin(), placement.slots.end(),
                    [](const auto& slot) { return slot.kind == Cards::Kind::AiUsage; }), "AI joins ordinary group layout");
                config.enabled[L"aiUsage"] = false;
                const auto hidden = Cards::Layout::PlaceGroup(config, {}, POINT{0,0}, nullptr, false);
                Require(hidden.valid && std::none_of(hidden.slots.begin(), hidden.slots.end(),
                    [](const auto& slot) { return slot.kind == Cards::Kind::AiUsage; }), "disabled AI card leaves layout");
            }
            appRuntime.Reset();
            winrt::uninit_apartment();
            std::cout << "Isolated AI usage parser, configuration, geometry and native rendering checks passed.\n";
            return 0;
        }
        if ((argc == 4 || argc == 5) && wcscmp(argv[1], L"--measure-host") == 0)
        {
            const bool resident = wcscmp(argv[2], L"Resident") == 0;
            Require(resident || wcscmp(argv[2], L"OnDemand") == 0, "Unknown resource mode");
            Require(argc == 4 || wcscmp(argv[4], L"--natural-idle") == 0, "Unknown idle timing");
            MeasureCardHost(argv[3], resident, argc == 5);
            appRuntime.Reset();
            winrt::uninit_apartment();
            return 0;
        }
        if (argc == 3 && (wcscmp(argv[1], L"--measure-cards") == 0 || wcscmp(argv[1], L"--measure-lenses") == 0))
        {
            if (wcscmp(argv[1], L"--measure-lenses") == 0) MeasureCalendarLenses(argv[2]);
            else MeasureCardPerformance(argv[2]);
            std::cout << "Isolated card resource measurement written.\n";
            appRuntime.Reset();
            winrt::uninit_apartment();
            return 0;
        }
        if (argc == 2 && (wcscmp(argv[1], L"--surface-isolation") == 0 || wcscmp(argv[1], L"--liquid-glass") == 0))
        {
            {
                // WGC surfaces are in physical pixels. Keep this fixture thread
                // out of console DPI virtualization before it creates any HWND.
                Require(SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) != nullptr,
                    "surface isolation pixel coordinates");
                Cards::Runtime runtime;
                winrt::check_hresult(runtime.Initialize());
                Cards::Graphics graphics;
                Require(graphics.Initialize(), "surface isolation graphics");
                auto compositor = winrt::Windows::UI::Composition::Compositor();
                std::wstring error;
                auto device = graphics.CreateGraphicsDevice(compositor, error);
                Require(device != nullptr, "surface isolation composition device");
                if (wcscmp(argv[1], L"--liquid-glass") == 0) TestLiquidGlassRendering(graphics, compositor, device);
                else TestCardSurfaceIsolation(graphics, compositor, device);
            }
            appRuntime.Reset();
            winrt::uninit_apartment();
            return 0;
        }
        {
            Cards::Runtime runtime;
            winrt::check_hresult(runtime.Initialize());
            Cards::Graphics graphics;
            Require(graphics.Initialize(), "graphics initialization");
            auto compositor = winrt::Windows::UI::Composition::Compositor();
            std::wstring error;
            auto device = graphics.CreateGraphicsDevice(compositor, error);
            Require(device != nullptr, "composition must be backed by the D2D device");
            Cards::Snapshot duplicate;
            Cards::Snapshot motionConfig;
            Cards::Protocol::Changes motionChanges;
            Require(Cards::Protocol::ApplySnapshot(motionConfig,
                LR"({"quickCards":{"revision":1,"animationSpeedPercent":220,"animationFps":120}})", motionChanges) &&
                motionChanges.config && motionConfig.config.animationSpeedPercent == 220 && motionConfig.config.animationFps == 120,
                "native snapshot carries animation speed and target frame rate");
            Cards::Protocol::Changes staleMotion;
            Cards::Protocol::ApplySnapshot(motionConfig,
                LR"({"quickCards":{"revision":1,"animationSpeedPercent":50,"animationFps":30}})", staleMotion);
            Require(!staleMotion.config && motionConfig.config.animationSpeedPercent == 220,
                "stale configuration cannot replace newer animation settings");
            Cards::Protocol::Changes invalidMotion;
            Cards::Protocol::ApplySnapshot(motionConfig,
                LR"({"quickCards":{"revision":2,"animationSpeedPercent":999,"animationFps":999}})", invalidMotion);
            Require(motionConfig.config.animationSpeedPercent == 300 && motionConfig.config.animationFps == 0,
                "native animation settings clamp speed and reject unsupported frame rates");
            Cards::Protocol::Changes initial, repeated;
            const std::wstring weather = LR"({"weather":{"revision":7,"temperature":"23"}})";
            Require(Cards::Protocol::ApplySnapshot(duplicate, weather, initial) && initial.weather, "first weather frame");
            Require(Cards::Protocol::ApplySnapshot(duplicate, weather, repeated) && !repeated.Any(),
                "unchanged weather must not invalidate the whole group");
            Cards::Protocol::Changes retained;
            Require(Cards::Protocol::ApplySnapshot(duplicate,
                LR"({"weather":null,"traffic":null,"quickCards":null,"aiUsage":null,"peripheralBattery":null})", retained) &&
                !retained.Any() && duplicate.weather.revision == 7, "section deltas preserve the prior snapshot");
            duplicate.weather.forecastView = true;
            duplicate.weather.forecastOffset = 5;
            Cards::Protocol::Changes enhanced;
            Require(Cards::Protocol::ApplySnapshot(duplicate,
                LR"({"weather":{"revision":8,"details":{"current":{"precipitation":"0","uvIndex":"3","sunrise":"06:22","sunset":"17:15","observedAt":"2026-11-03T14:00+08:00"},"hourly":[{"time":"2026-11-04T00:00+08:00","temperature":"-2","conditionKind":"rain","precipProbability":"0"}],"forecast":[{"date":"2026-11-03","min":"-2","max":"23","precipitation":"1.2"}],"hourlyError":"cached hours"}}})", enhanced) && enhanced.weather &&
                duplicate.weather.hourly.size() == 1 && duplicate.weather.hourly[0].precipProbability == L"0" &&
                duplicate.weather.precipitation == L"0" && duplicate.weather.uvIndex == L"3" &&
                duplicate.weather.sunrise == L"06:22" && duplicate.weather.sunset == L"17:15" &&
                duplicate.weather.forecast[0].date == L"2026-11-03" && duplicate.weather.hourlyError == L"cached hours" &&
                duplicate.weather.forecastView && duplicate.weather.forecastOffset == 5,
                "enhanced weather protocol preserves units, date and local view state");
            Cards::Protocol::Changes clearedWeather;
            Require(Cards::Protocol::ApplySnapshot(duplicate, LR"({"weather":{"revision":9}})", clearedWeather) &&
                duplicate.weather.hourly.empty() && duplicate.weather.forecast.empty() && duplicate.weather.uvIndex.empty(),
                "complete weather blocks clear fields unsupported by a new provider");
            Cards::AudioState audio;
            Require(Cards::Protocol::ApplyAudioReply(audio, LR"({"revision":3,"outputs":[],"inputs":[]})"), "initial audio state");
            Require(Cards::Protocol::ApplyAudioReply(audio, LR"({"revision":3,"message":"selection failed"})") &&
                audio.message == L"selection failed", "same-revision reply preserves operation feedback");
            Require(!Cards::Protocol::ApplyAudioReply(audio, LR"({"revision":2,"message":"stale"})") &&
                audio.message == L"selection failed", "stale reply cannot overwrite operation feedback");
            Cards::DrawingSurface surface;
            surface.Ensure(device, 160, 120);
            {
                Cards::DrawScope scope(surface);
                Require(static_cast<bool>(scope), "BeginDraw must return an ID2D1DeviceContext");
                Microsoft::WRL::ComPtr<ID2D1Image> before, after;
                scope->GetTarget(before.GetAddressOf());
                const auto transform = D2D1::Matrix3x2F::Translation(3, 7);
                scope->SetTransform(transform);
                auto* maskContext = graphics.BeginMask(scope.Get(), D2D1::RectF(9.5f, 8.5f, 30.5f, 31.5f));
                Require(maskContext != nullptr, "mask creation");
                const auto maskSize = maskContext->GetPixelSize();
                Require(maskSize.width == 22 && maskSize.height == 24, "crop mask to pixel-aligned painted bounds");
                D2D1_MATRIX_3X2_F local{}; maskContext->GetTransform(&local);
                Require(local.dx == -9 && local.dy == -8, "mask coordinates are independent of the atlas");
                scope->GetTarget(after.GetAddressOf());
                Require(before.Get() == after.Get(), "glow must leave the borrowed composition target untouched");
                after.Reset();
                Cards::Draw::FillRound(maskContext, D2D1::RectF(10, 10, 30, 30), 4, Cards::Color{1, 0, 0, 1});
                graphics.EndMask(scope.Get(), 4);
                scope->GetTarget(after.GetAddressOf());
                Require(before.Get() == after.Get(), "mask must restore the composition target");
                D2D1_MATRIX_3X2_F restored{}; scope->GetTransform(&restored);
                Require(restored.dx == 3 && restored.dy == 7, "mask must restore the transform");
            }
            Require(surface.Ready(), "surface update must commit successfully");

            Services services;
            Cards::Snapshot snapshot;
            snapshot.media.title = L"Native card probe";
            snapshot.media.canPlayPause = true;
            snapshot.media.canSeek = true;
            snapshot.media.duration = 100;
            snapshot.lyrics.current = L"An offscreen lyric line";
            snapshot.lyrics.available = true;
            snapshot.lyrics.currentLineIndex = 0;
            snapshot.lyrics.revision = 1;
            snapshot.weather.hasData = true;
            snapshot.weather.temperature = L"23";
            snapshot.weather.city = L"Test city";
            snapshot.weather.conditionKind = L"clear";
            snapshot.update.phase = L"ready";
            snapshot.traffic = Cards::Tests::TrafficCalendar();
            Cards::CardEnvironment environment;
            environment.graphics = &graphics; environment.compositor = compositor; environment.device = device;
            environment.reducedMotion = true;
            TestPeripheralAliasesAndLayout(graphics);
            TestCardMaterials(environment, snapshot);
            CheckCardPaging(environment);
            CheckPeripheralBattery(environment);
            CheckAiUsage(environment);
            CheckCardMotion(environment, snapshot);
            TestCardSnapshotOwnership();
            TestMediaRedraw(environment);
            CheckSliderPainting();
            CheckRenderingDrivers(graphics);
            {
                Cards::CardPopup popup;
                Require(popup.Create(GetModuleHandleW(nullptr), environment), "popup creation");
                std::vector<Cards::Layout::Region> items(3);
                for (int i = 0; i < 3; ++i)
                {
                    items[i].name = L"Fixture device";
                    items[i].enabled = i != 1;
                    items[i].selected = i == 0;
                }
                int activated = 0;
                popup.SetActivation([&] { ++activated; });
                popup.Show(L"output", items, RECT{0, 0, 100, 30}, true);
                Require(popup.Bounds().right < GetSystemMetrics(SM_XVIRTUALSCREEN), "popup remains offscreen");
                HWND popupWindow{};
                EnumWindows([](HWND window, LPARAM data) -> BOOL
                {
                    DWORD process{}; GetWindowThreadProcessId(window, &process);
                    wchar_t name[80]{}; GetClassNameW(window, name, ARRAYSIZE(name));
                    if (process == GetCurrentProcessId() && wcscmp(name, L"TaskBarWidgetsCardPopup") == 0)
                        *reinterpret_cast<HWND*>(data) = window;
                    return TRUE;
                }, reinterpret_cast<LPARAM>(&popupWindow));
                Require(popupWindow != nullptr, "popup HWND");
                const float dpi = GetDpiForWindow(popupWindow) / 96.0f;
                constexpr int padding = 6;
                constexpr int rowHeight = 34;
                const LPARAM first = MAKELPARAM(static_cast<int>(15 * dpi), static_cast<int>((padding + rowHeight / 2) * dpi));
                SendMessageW(popupWindow, WM_LBUTTONDOWN, MK_LBUTTON, first);
                Require(activated == 0, "menu must not commit on press");
                SendMessageW(popupWindow, WM_LBUTTONUP, 0, MAKELPARAM(-10, -10));
                Require(activated == 0, "releasing outside must cancel menu selection");
                SendMessageW(popupWindow, WM_LBUTTONDOWN, MK_LBUTTON, first);
                SendMessageW(popupWindow, WM_LBUTTONUP, 0, first);
                Require(activated == 1, "menu commits once on release");
                popup.MoveSelection(1);
                Require(popup.Selected() == 2, "menu keyboard navigation skips disabled rows");
                for (const UINT testDpi : {96u, 120u, 144u, 192u})
                {
                    auto suggested = popup.Bounds();
                    SendMessageW(popupWindow, WM_DPICHANGED, MAKELONG(testDpi, testDpi),
                        reinterpret_cast<LPARAM>(&suggested));
                    const float testScale = testDpi / 96.0f;
                    const auto fixed = popup.Bounds();
                    Require(fixed.bottom - fixed.top == std::lround((padding * 2 + rowHeight * items.size()) * testScale),
                        "all menu rows retain their full hit target at every DPI");
                    for (const int row : {0, 2, 0, 2})
                    {
                        const int x = static_cast<int>(15 * testScale);
                        const int y = static_cast<int>((padding + rowHeight / 2 + row * rowHeight) * testScale);
                        SendMessageW(popupWindow, WM_MOUSEMOVE, 0, MAKELPARAM(x, y));
                        Require(popup.HitTest(POINT{fixed.left + x, fixed.top + y}) == row,
                            "popup pointer and drawing coordinates agree at every DPI");
                        const auto current = popup.Bounds();
                        Require(EqualRect(&fixed, &current), "popup hover never changes window bounds");
                    }
                }
                popup.Hide();
                Require(!IsWindowVisible(popupWindow), "reduced motion closes the popup immediately");
                auto animated = environment;
                animated.reducedMotion = false;
                popup.ApplyEnvironment(animated);
                popup.Show(L"output", items, RECT{0, 0, 100, 30}, true);
                const auto popupBounds = popup.Bounds();
                // At the start, the third row is six DIPs above its resting
                // position; selecting that visible edge must not hit row two.
                const POINT enteringRow{popupBounds.left + static_cast<LONG>(15 * dpi),
                    popupBounds.top + static_cast<LONG>((padding + 2 * rowHeight - 4) * dpi)};
                Require(popup.HitTest(enteringRow) == 2, "popup hit testing follows its entrance offset");
                Require(PumpFor(250, popupWindow) == 0, "popup entrance has no window frame timer");
                const auto settledBounds = popup.Bounds();
                Require(EqualRect(&popupBounds, &settledBounds), "popup entrance never moves its HWND");
                Require(popup.HitTest(enteringRow) == 1, "the same point returns to row two after motion settles");
                popup.Hide();
                Require(!popup.Visible() && IsWindowVisible(popupWindow), "popup exit animates after input is dismissed");
                popup.Show(L"output", items, RECT{0, 0, 100, 30}, true);
                PumpFor(200);
                Require(popup.Visible() && IsWindowVisible(popupWindow), "reopen cancels pending popup hide");
                popup.Hide();
                // Completion is dispatched by the compositor, independently of
                // the animation clock. Wait for that notification with a bound.
                const auto hideDeadline = GetTickCount64() + 1000;
                while (IsWindowVisible(popupWindow) && GetTickCount64() < hideDeadline)
                    Require(PumpFor(10, popupWindow) == 0, "popup exit has no window frame timer");
                Require(!IsWindowVisible(popupWindow), "animated popup eventually hides");
                popup.Show(L"output", items, RECT{0, 0, 100, 30}, true);
                PumpFor(200);
                popup.Hide();
                popup.Hide(false);
                Require(!IsWindowVisible(popupWindow), "immediate hide cancels an in-progress popup exit");
            }
            for (const float scale : {1.0f, 1.25f, 1.5f, 2.0f, 0.93f})
            for (const auto kind : {Cards::Kind::Weather, Cards::Kind::Traffic, Cards::Kind::Device, Cards::Kind::Media, Cards::Kind::Update})
            {
                Cards::CardWindow card(kind, services);
                Require(card.Create(environment, GetModuleHandleW(nullptr)), "native card window creation");
                if (winrt::Microsoft::UI::Composition::SystemBackdrops::MicaController::IsSupported())
                {
                    SendMessageW(card.Handle(), WM_ACTIVATE, WA_INACTIVE, 0);
                    SendMessageW(card.Handle(), WM_NCACTIVATE, FALSE, 0);
                    const auto deadline = GetTickCount64() + 500;
                    while (GetTickCount64() < deadline)
                    {
                        MSG message{};
                        while (GetTickCount64() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                        { TranslateMessage(&message); DispatchMessageW(&message); }
                        Sleep(5);
                    }
                    Require(card.HasActiveBackdropConfiguration(), "inactive cards retain an Active Mica controller");
                }
                card.SetSnapshot(snapshot);
                const LONG width = static_cast<LONG>(Cards::Layout::WidthDip(kind) * scale);
                const LONG height = static_cast<LONG>(Cards::Layout::DefaultHeightDip(kind) * scale);
                card.Place(RECT{-30000, -30000, -30000 + width, -30000 + height}, scale);
                card.Paint();
                Require(card.HasRenderedContent(), "card must commit content while hidden");
                Require(!IsWindowVisible(card.Handle()), "probe must not show or activate a card");
                auto background = snapshot;
                background.statusText = L"Background refresh";
                const auto beforeBackground = card.ContentPaintCount();
                card.SetSnapshot(background);
                SendMessageW(card.Handle(), WM_PAINT, 0, 0);
                Require(card.ContentPaintCount() == beforeBackground,
                    "hidden snapshots and WM_PAINT must not draw without resident warmup");
                card.Paint(); // The resident host explicitly prepares a dirty hidden card.
                Require(card.ContentPaintCount() == beforeBackground + 1 && card.HasRenderedContent(),
                    "resident warmup commits updated hidden content once");
                const auto prepared = card.ContentPaintCount();
                card.Place(card.Bounds(), card.DpiScale());
                card.Show(false);
                Require(card.ContentPaintCount() == prepared,
                    "opening a prepared card must reuse its drawing surfaces without repainting");
                card.Hide(false);
                card.SetSnapshot(snapshot);
                card.Paint();
                if (kind == Cards::Kind::Traffic)
                {
                    // Cold first open: no history yet, then the asynchronous reply
                    // arrives while the same card stays open.
                    auto loading = snapshot;
                    loading.traffic = {};
                    card.SetSnapshot(loading);
                    card.Show(false); // remains entirely outside the virtual desktop
                    Require(card.HasRenderedContent() && card.Regions().Empty(), "loading grid commits without fabricated records");
                    const auto firstPaints = card.ContentPaintCount();
                    card.SetSnapshot(snapshot);
                    Require(card.Visible() && card.Regions().All().size() == snapshot.traffic.days.size() + 3 &&
                        card.Regions().Find(Cards::Layout::TrafficToday) &&
                        card.ContentPaintCount() > firstPaints && card.HasRenderedContent(),
                        "first history reply paints every day and paging control without reopening");
                    if (scale == 1.f)
                    {
                        auto legacy = snapshot;
                        auto& old = legacy.traffic;
                        old.weeks = 12;
                        old.maxWeeksBack = 0;
                        old.days.resize(84);
                        old.today = old.days.back().date;
                        old.days.back().isToday = true;
                        card.SetSnapshot(legacy);
                        Require(card.Regions().All().size() == 84 && card.Regions().Find(383) &&
                            !card.Regions().Find(Cards::Layout::TrafficToday),
                            "legacy twelve-week reply still paints slot IDs and no paging controls");
                        card.SetSnapshot(snapshot);
                    }
                    const auto paints = card.ContentPaintCount();
                    for (int refresh = 0; refresh < 20; ++refresh)
                    {
                        card.Place(card.Bounds(), scale);
                        card.Show(false);
                    }
                    Require(card.ContentPaintCount() == paints, "unchanged layout must not repaint traffic");
                    auto animated = environment;
                    animated.reducedMotion = false;
                    card.ApplyEnvironment(animated);
                    if (scale == 1.25f) CheckHoverTransitions(card, snapshot);
                    const auto* first = card.Regions().Find(snapshot.traffic.CellId(snapshot.traffic.days.front()));
                    Require(first && first->enabled, "first date is available for hover");
                    const auto cellBounds = first->bounds;
                    const auto bounds = card.Bounds();
                    const POINT hover{bounds.left + static_cast<LONG>((cellBounds.left + cellBounds.right) * scale / 2),
                        bounds.top + static_cast<LONG>((cellBounds.top + cellBounds.bottom) * scale / 2)};
                    card.OnPointer(WM_MOUSEMOVE, hover, false);
                    const auto hoverPaints = card.ContentPaintCount();
                    PumpFor(200);
                    Require(card.ContentPaintCount() > hoverPaints, "heatmap hover glow advances between pointer messages");
                    const auto settledPaints = card.ContentPaintCount();
                    PumpFor(100);
                    Require(card.ContentPaintCount() == settledPaints, "settled heatmap stops its animation timer");
                    card.OnMouseLeave();
                    PumpFor(200);
                    card.Hide(true);
                    PumpFor(200);
                    const auto hiddenBounds = card.Bounds();
                    Require(!IsWindowVisible(card.Handle()) && EqualRect(&bounds, &hiddenBounds),
                        "card exit animation hides without moving window geometry");
                    card.ApplyEnvironment(environment);
                    card.Hide(false);
                }
                if (kind == Cards::Kind::Weather && scale == 1.0f)
                {
                    auto warnings = snapshot;
                    Cards::Protocol::Changes changes;
                    Require(Cards::Protocol::ApplySnapshot(warnings,
                        LR"({"weather":{"revision":8,"city":"Test city","hasData":true,"temperature":"23","details":{"alerts":[{"title":"Wind warning","text":"","typeName":"Wind","level":"Yellow"},{"title":"Rain warning","text":"Heavy rain","typeName":"Rain"}]}}})",
                        changes) && changes.weather && warnings.weather.alerts.size() == 2 &&
                        warnings.weather.alerts.front().title == L"Wind warning", "warning payload reaches the card intact");
                    card.SetSnapshot(warnings);
                    card.Show(false);
                    const auto paints = card.ContentPaintCount();
                    PumpFor(1100);
                    Require(card.ContentPaintCount() > paints, "multiple warnings schedule carousel redraws");
                    warnings.weather.alerts.resize(1);
                    card.SetSnapshot(warnings);
                    const auto singlePaints = card.ContentPaintCount();
                    PumpFor(1100);
                    Require(card.ContentPaintCount() == singlePaints, "single warning does not keep a carousel timer alive");
                    card.Hide(false);
                }
                if (kind == Cards::Kind::Media)
                {
                    auto moving = snapshot;
                    moving.media.isPlaying = true;
                    moving.media.position = 10;
                    moving.lyrics.isPlaying = true;
                    moving.lyrics.wordScan = 0.2;
                    ++moving.lyrics.revision;
                    card.SetSnapshot(moving);
                    card.Show(false);
                    const auto brush = card.ContentBrush();
                    Sleep(80);
                    moving.lyrics.wordScan = 0.3;
                    ++moving.lyrics.revision;
                    card.SetSnapshot(moving);
                    Sleep(80);
                    card.Tick();
                    const auto position = card.CurrentSnapshot().media.position;
                    const auto scan = card.CurrentSnapshot().lyrics.wordScan;
                    Require(position > 10.1 && scan > 0.3, "timeline and scan interpolate between host samples");
                    ++moving.media.revision;
                    ++moving.lyrics.revision;
                    card.SetSnapshot(moving);
                    Require(card.CurrentSnapshot().media.position >= position &&
                        card.CurrentSnapshot().lyrics.wordScan >= scan,
                        "duplicate host positions must not rewind the displayed timeline or text scan");

                    const auto paints = card.ContentPaintCount();
                    const auto stablePaints = card.StaticPaintCount();
                    const auto regionBuilds = card.RegionBuildCount();
                    int updates = 0;
                    const auto deadline = GetTickCount64() + 180;
                    while (GetTickCount64() < deadline)
                    {
                        card.SetSnapshot(moving); ++updates;
                        MSG message{};
                        while (GetTickCount64() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
                        { TranslateMessage(&message); DispatchMessageW(&message); }
                        Sleep(3);
                    }
                    Require(card.ContentPaintCount() > paints, "fast snapshots must not starve the animation timer");
                    Require(card.StaticPaintCount() == stablePaints && card.RegionBuildCount() == regionBuilds,
                        "duplicate playing snapshots retain stable content and hit regions");
                    Require(card.ContentBrush() == brush, "repainting reuses the same surface brush");
                    moving.media.position = 4;
                    moving.lyrics.wordScan = 0.1;
                    ++moving.lyrics.revision;
                    card.SetSnapshot(moving);
                    Require(card.CurrentSnapshot().media.position < 4.1 && card.CurrentSnapshot().lyrics.wordScan == 0.1,
                        "a real backward seek still resets the timeline and scan");
                    const auto slider = *card.Regions().Find(4);
                    const auto bounds = card.Bounds();
                    const POINT seek{bounds.left + static_cast<LONG>((slider.bounds.left + slider.bounds.right) * scale / 2),
                        bounds.top + static_cast<LONG>((slider.bounds.top + slider.bounds.bottom) * scale / 2)};
                    services.action.clear();
                    card.OnPointer(WM_LBUTTONDOWN, seek, true);
                    moving.media.canSeek = false;
                    moving.media.isPlaying = false;
                    moving.media.position = 4;
                    card.SetSnapshot(moving);
                    Require(card.CurrentInteraction().pressed == 0 && GetCapture() != card.Handle(),
                        "disabling a dragged control cancels its capture");
                    Require(card.CurrentSnapshot().media.position == 4,
                        "disabled paused seek preserves the authoritative position on its first frame");
                    card.OnPointer(WM_LBUTTONUP, seek, false);
                    Require(services.action.empty(), "disabled seek does not commit the canceled gesture");
                    card.Hide(false);
                    auto regions = card.Regions().All();
                    for (const auto& region : regions) if (region.action == L"playPause")
                    {
                        const POINT point{-30000 + static_cast<LONG>((region.bounds.left + region.bounds.right) * scale / 2),
                            -30000 + static_cast<LONG>((region.bounds.top + region.bounds.bottom) * scale / 2)};
                        card.OnPointer(WM_LBUTTONDOWN, point, true);
                        card.OnPointer(WM_LBUTTONUP, point, false);
                        Require(services.action == L"playPause", "screen coordinates must map to card-local hit regions");
                    }
                }
            }
        }
        CheckStartupPreloadData();
        {
            Cards::CardHost host;
            std::cout << "Checking the card host toggle path...\n";
            Require(host.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "card STA bootstrap");
            Cards::Config config;
            config.resourceMode = L"OnDemand";
            for (auto& [id, enabled] : config.enabled) enabled = true;
            host.ApplyConfig(config);
            const auto foreground = GetForegroundWindow();
            WaitForHiddenCards(5);
            Require(!host.Visible(), "startup warmup must stay hidden");
            if (GetForegroundWindow() != foreground)
                std::cout << "External foreground changed during startup warmup.\n";
            auto preparedWindows = ProbeWindows(L"TaskBarWidgetsCardWindow");
            const POINT firstAnchor{ GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN) };
            host.Toggle(firstAnchor);
            WaitForCards(host, 5);
            auto shownWindows = ProbeWindows(L"TaskBarWidgetsCardWindow");
            const auto runningHost = ProbeWindows(L"TaskBarWidgetsCardHost");
            Require(runningHost.size() == 1, "single diagnostic host");
            PostMessageW(runningHost.front(), WM_TIMER, 0xCD06, 0);
            PumpFor(40);
            Require(host.Visible() && VisibleProbeCards() == 5, "stale backdrop timeout cannot close the reopened group");
            std::sort(preparedWindows.begin(), preparedWindows.end());
            std::sort(shownWindows.begin(), shownWindows.end());
            Require(preparedWindows == shownWindows, "first open must reuse startup windows");
            host.Hide(L"preload-test");
            WaitForCards(host, 0);
            config.resourceMode = L"Resident";
            host.ApplyConfig(config);
            WaitForHiddenCards(5);
            config.resourceMode = L"OnDemand";
            host.ApplyConfig(config);
            const auto hostWindows = ProbeWindows(L"TaskBarWidgetsCardHost");
            Require(hostWindows.size() == 1, "isolated probe owns exactly one host");
            // Deliver the existing idle timer directly instead of waiting ten minutes.
            Require(PostMessageW(hostWindows.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0) != FALSE,
                "queue idle expiry after the resource-mode command");
            WaitForHiddenCards(0);
            host.ApplyConfig(config);
            host.Refresh();
            PumpFor(400);
            WaitForHiddenCards(0);
            Require(!host.Visible(), "on-demand must not repeat startup preload after idle release");
            host.PrepareOpen();
            WaitForHiddenCards(5);
            Require(!host.Visible(), "cancelled press never opens the group");
            host.ApplyConfig(config);
            host.PrepareOpen();
            Require(ProbeHasDevice(hostWindows.front()), "duplicate press keeps prepared graphics");
            auto disabled = config;
            for (auto& [id, enabled] : disabled.enabled) enabled = false;
            host.ApplyConfig(disabled);
            host.Toggle(firstAnchor);
            Require(ProbeHasDevice(hostWindows.front()) && !host.Visible(), "disabled release must leave prepared graphics alone");
            WaitForHiddenCards(0); // A disabled release must not turn two seconds into ten minutes.
            Require(!ProbeHasDevice(hostWindows.front()), "disabled release did not retire the prepared device");
            host.ApplyConfig(config);
            host.PrepareOpen();
            WaitForHiddenCards(5);
            auto pressed = ProbeWindows(L"TaskBarWidgetsCardWindow");
            host.Toggle(firstAnchor);
            WaitForCards(host, 5);
            auto confirmed = ProbeWindows(L"TaskBarWidgetsCardWindow");
            std::sort(pressed.begin(), pressed.end());
            std::sort(confirmed.begin(), confirmed.end());
            Require(pressed == confirmed, "a confirmed click reuses prepared windows");
            host.Hide(L"confirmed-press");
            WaitForCards(host, 0);
            // Deliver a real stale message after the press timer was cancelled.
            Require(PostMessageW(hostWindows.front(), WM_TIMER, 0xCD03, 0), "stale press timer");
            PumpFor(2150);
            WaitForHiddenCards(5); // A real open switched back to the normal retention period.
            config.resourceMode = L"Resident";
            host.ApplyConfig(config);
            WaitForHiddenCards(5);
            std::cout << "Resident hidden warmup and on-demand resource release/recovery passed.\n";
            const POINT anchor{ GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN) };
            host.Toggle(anchor);
            WaitForCards(host, 5);
            CheckGroupMotion(host, anchor, config);
            host.Toggle(anchor);
            WaitForCards(host, 0);
            host.Toggle(anchor);
            WaitForCards(host, 5);
            host.Stop();
            Require(VisibleProbeCards() == 0, "host shutdown must destroy the card windows");
            Cards::CardHost reopenedHost;
            Require(reopenedHost.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "second card STA after full teardown");
            reopenedHost.ApplyConfig(config);
            reopenedHost.Toggle(anchor);
            WaitForCards(reopenedHost, 5);
            reopenedHost.Stop();

            Cards::CardHost cancelledHost;
            Require(cancelledHost.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "cancelled preload host bootstrap");
            config.resourceMode = L"OnDemand";
            config.enabled[L"weather"] = false;
            cancelledHost.ApplyConfig(config);
            WaitForHiddenCards(4);
            cancelledHost.Stop();
            Require(ProbeWindows(L"TaskBarWidgetsCardWindow").empty(), "preload shutdown releases hidden windows");
            Cards::CardHost pendingHost;
            Require(pendingHost.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "pending preload host bootstrap");
            pendingHost.ApplyConfig(config);
            pendingHost.Stop();
            Require(ProbeWindows(L"TaskBarWidgetsCardWindow").empty(), "shutdown cancels pending warmup timer");
        }
        appRuntime.Reset();
        winrt::uninit_apartment();
        std::cout << "Native card rendering, mask restore, scaled hit-testing, host toggle/reopen and STA shutdown passed.\n";
        return 0;
    }
    catch (const winrt::hresult_error& e) { std::cerr << "HRESULT " << std::hex << e.code().value << '\n'; return 1; }
    catch (const std::exception& e) { std::cerr << e.what() << '\n'; return 1; }
}
