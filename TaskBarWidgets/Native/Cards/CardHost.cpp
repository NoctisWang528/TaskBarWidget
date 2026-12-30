#include "CardPch.h"
#include <winreg.h>
#include "CardHost.h"
#include "CardPopup.h"
#include "CardClient.h"
#include "CardDraw.h"
#include "CardProtocol.h"
#include "CardWindow.h"
#include "CardRuntime.h"
#include "CardBackdropCapture.h"

#include <future>
#include <cwchar>
#include <filesystem>
#include <fstream>
#include <shlobj.h>

namespace Cards
{
    namespace
    {
        void AppendBackdropLog(const wchar_t* message) noexcept
        {
            struct LastError { DWORD value{ GetLastError() }; ~LastError() { SetLastError(value); } } lastError;
            try
            {
                PWSTR rawPath{};
                const HRESULT result = SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DEFAULT, nullptr, &rawPath);
                std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> folder(rawPath, &CoTaskMemFree);
                if (FAILED(result) || !folder) return;
                const auto directory = std::filesystem::path(folder.get()) / L"TaskBarWidgets" / L"Logs";
                std::error_code error;
                std::filesystem::create_directories(directory, error);
                if (error) return;
                const auto path = directory / L"card-backdrop.log";
                const auto size = std::filesystem::file_size(path, error);
                const auto mode = !error && size >= 64 * 1024 ? std::ios::trunc : std::ios::app;
                std::ofstream log(path, std::ios::binary | mode);
                if (!log) return;
                SYSTEMTIME now{};
                GetLocalTime(&now);
                char prefix[96]{};
                sprintf_s(prefix, "%04u-%02u-%02u %02u:%02u:%02u.%03u pid=%lu ",
                    now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond,
                    now.wMilliseconds, GetCurrentProcessId());
                log << prefix << WideToUtf8(message);
            }
            catch (...) {} // Diagnostics must never interrupt card lifecycle or rendering.
        }

        constexpr UINT WM_CARD_WHEEL = WM_APP + 0x218;
        constexpr UINT WM_CARD_POINTER = WM_APP + 0x219;
        constexpr UINT WM_CARD_KEY = WM_APP + 0x21B;
        constexpr UINT WM_CARD_BACKDROP = WM_APP + 0x21C;

        static_assert(sizeof(WPARAM) == sizeof(uint64_t), "Card hook messages require 64-bit Windows.");

        uint64_t PackPoint(POINT point)
        { return uint64_t(static_cast<uint32_t>(point.x)) | (uint64_t(static_cast<uint32_t>(point.y)) << 32); }
        POINT UnpackPoint(uint64_t point)
        { return {static_cast<LONG>(point), static_cast<LONG>(point >> 32)}; }
        constexpr UINT WM_CARD_TASK = WM_APP + 0x211;
        constexpr UINT_PTR IdleTimer = 0xCD03;
        constexpr UINT_PTR WarmupTimer = 0xCD04;
        constexpr UINT_PTR AiUsageTimer = 0xCD05;
        constexpr UINT_PTR BackdropIdleTimer = 0xCD06;
        constexpr UINT_PTR DiscoveryTimer = 0xCD07;
        constexpr UINT DiscoveryMilliseconds = 3000;
        constexpr UINT BackdropIdleMilliseconds = 30 * 1000;
        constexpr UINT IdleMilliseconds = 10 * 60 * 1000;
        constexpr UINT WarmupMilliseconds = 250;
        constexpr char SnapshotCapabilities[] = R"({"artworkDelta":true,"sectionDelta":true})";

        constexpr UINT COMMAND_SHOW = 1;
        constexpr UINT COMMAND_HIDE = 2;
        constexpr UINT COMMAND_CONFIG = 3;
        constexpr UINT COMMAND_PLACE = 4;
        constexpr UINT COMMAND_STOP = 5;
        constexpr UINT COMMAND_STATUS = 6;
        constexpr UINT COMMAND_ESCAPE = 7;
        constexpr UINT COMMAND_PREVIEW = 8;
        constexpr UINT COMMAND_CLEAR_PREVIEW = 9;
        constexpr UINT COMMAND_MENU = 10;
        constexpr UINT COMMAND_MENU_ACTIVATE = 11;
        constexpr UINT COMMAND_MENU_CLOSE = 12;
        constexpr UINT COMMAND_OWNER = 13;
        constexpr UINT COMMAND_TOGGLE = 14;
        constexpr UINT COMMAND_RECOVER = 15;
        constexpr UINT COMMAND_PREPARE = 16;

        struct Command
        {
            UINT kind{};
            POINT anchor{};
            Config config;
            std::wstring reason;
            bool previewMica{};
            bool previewTheme{};
            bool setTheme{};
            bool previewVivid{};
            bool previewDark{};
            MicaTuning previewTuning{};
            MaterialSettings previewMaterial{};
            std::wstring menu;
            std::vector<Layout::Region> items;
            RECT menuAnchor{};
            HWND owner{};
        };
    }


    static RECT MenuAnchor(const CardWindow& card, const std::wstring& action);

    struct CardHost::Impl : public CardHostServices
    {
        // The low-level hooks are process-wide, so the live instance is stored in
        // one atomic slot that the callbacks read.
        static inline std::atomic<Impl*> activeHook{ nullptr };

        HWND owner{};
        std::atomic<HWND> window{};
        HINSTANCE instance{};
        std::thread thread;
        DWORD threadId{};
        Graphics graphics;
        winrt::Windows::UI::Composition::Compositor compositor{ nullptr };
        winrt::Windows::UI::Composition::CompositionGraphicsDevice device{ nullptr };
        std::map<Kind, std::unique_ptr<CardWindow>> cards;
        Snapshot snapshot;
        Config& config{ snapshot.config };
        Client client;
        std::atomic<bool> visible{ false }; // Includes an outstanding open request.
        std::atomic<ULONGLONG> discoveryDeadline{};
        void CancelDiscovery()
        {
            if (discoveryDeadline.exchange(0) && window) KillTimer(window, DiscoveryTimer);
        }
        bool started{ false };
        Mode mode{ Mode::Desktop };
        bool Offscreen() const { return mode != Mode::Desktop; }
        bool UsesPipe() const { return mode != Mode::Offscreen; }
        std::atomic<HHOOK> mouseHook{};
        std::thread hookThread;
        DWORD hookThreadId{};
        bool backdropConfigurePending{};
        struct HookBounds
        {
            HWND weather{}, peripheral{}, traffic{};
            RECT calendar{};
            RECT menu{};
            bool menuVisible{};
        };
        std::unique_ptr<HookBounds> hookBoundsOwner, retiredHookBounds;
        std::atomic<HookBounds*> hookBounds{}, hookBoundsReader{};
        static_assert(std::atomic<HookBounds*>::is_always_lock_free && std::atomic<HWND>::is_always_lock_free &&
            std::atomic<Impl*>::is_always_lock_free && std::atomic<bool>::is_always_lock_free);
        HWND hookWheelTarget{}; // Hook-thread only, reset after joining.
        uint32_t hookWheelGeneration{};
        uint32_t dispatchedWheelGeneration{};
        Layout::PageWheel pageWheel;
        std::wstring trafficRequest;
        int requestedWeek{}, desiredWeek{};
        HHOOK keyboardHook{};
        bool shuttingDown{ false };
        bool dark{ true };
        bool highContrast{ false };
        bool reducedMotion{ false };
        std::map<Kind, RECT> groupRestBounds;
        std::map<Kind, RECT> groupReflowFrom;
        float groupReflowProgress{1};
        HANDLE groupTimer{};
        DesktopBackdrop backdrop;
        std::vector<HWND> excludedWindows; // STA scratch, overwritten before each capture update.
        HANDLE backdropTimer{};
        bool backdropTimerArmed{};
        bool waitForGroupRest{};
        HMONITOR backdropMonitor{};
        ULONGLONG backdropRetryAt{};
        unsigned backdropRetries{};
        bool backdropBlocked{};
        mutable std::mutex backdropMutex;
        BackdropDiagnostics backdropDiagnostics;
        uint64_t backdropRenderedFrames{};
        int backdropFpsSetting{-1};
        int backdropTargetFps{60};
        int backdropEffectiveFps{};
        unsigned backdropOverBudgetTicks{}, backdropBudgetTicks{};
        bool backdropSummaryPending{};
        uint64_t backdropCapturedAtStart{}, backdropRenderedAtStart{};
        uint64_t backdropRestingTicks{}, backdropTickWorkUs{}, backdropMaxTickWorkUs{}, backdropLateTicks{};
        std::chrono::steady_clock::time_point backdropTickStarted{};
        std::chrono::nanoseconds backdropTickInterval{};
        std::wstring backdropStage{ L"inactive" };
        HRESULT backdropLastResult{ S_OK };
        bool groupMoving{};
        std::chrono::steady_clock::time_point nextControlFrame{};
        float groupOffset{}, groupFrom{}, groupTo{}, groupDistance{};
        int groupDuration{240};
        // Animation time advances from the first rendered frame, at most a few
        // intervals per frame, so one-off work (capture start, first lens
        // effects) delays the motion instead of skipping it.
        std::chrono::steady_clock::time_point groupLastFrame, groupNextFrame;
        float groupElapsed{};
        bool groupFirstFrame{};
        std::chrono::nanoseconds groupFrameInterval{};
        POINT anchor{};
        std::wstring lastError;
        ULONGLONG errorUntil{};
        std::chrono::steady_clock::time_point lastInteraction{};
        ULONGLONG idleDeadline{};
        ULONGLONG backdropIdleDeadline{};
        bool warmupPending{};
        bool startupWarmup{ true };
        bool warmupConfigReady{};
        bool warmupSnapshotReady{};
        bool startupDataRequested{};
        ULONGLONG startupWarmupDeadline{};
        std::vector<std::wstring> startupRequests;
        std::unique_ptr<CardPopup> popup;
        std::wstring popupMenu;
        RECT popupAnchor{};
        std::map<std::wstring, std::wstring> pendingSliders;
        // The settings process previews draft Mica and theme on the real cards.
        // A preview never replaces the committed configuration.
        bool previewMica{ false };
        bool previewVivid{ true };
        MicaTuning previewTuning{};
        MaterialSettings previewMaterial{};
        bool previewTheme{ false };
        bool previewDark{ false };

        // ---- command queue ------------------------------------------------

        std::mutex queueGate;
        std::deque<std::unique_ptr<Command>> queue;

        void Post(std::unique_ptr<Command> command)
        {
            {
                std::lock_guard lock(queueGate);
                if (command->kind != COMMAND_TOGGLE)
                    std::erase_if(queue, [&](const auto& pending) {
                        return pending->kind == command->kind ||
                            (command->kind == COMMAND_STOP && pending->kind == COMMAND_PREPARE);
                    });
                if (queue.size() >= 32 && command->kind == COMMAND_TOGGLE) return;
                queue.push_back(std::move(command));
            }
            if (window) PostMessageW(window, WM_CARD_TASK, 0, 0);
        }

        std::vector<std::unique_ptr<Command>> TakeCommands()
        {
            std::deque<std::unique_ptr<Command>> taken;
            {
                std::lock_guard lock(queueGate);
                taken.swap(queue);
            }
            return std::vector<std::unique_ptr<Command>>(std::make_move_iterator(taken.begin()),
                std::make_move_iterator(taken.end()));
        }

        // ---- CardHostServices ----------------------------------------------

        void OnRequest(const std::wstring& action, const std::wstring& jsonPayload) override;
        void OnHideCards(const std::wstring& reason) override;
        void OnOpenSettings() override;
        void OnLayoutInvalidated() override;
        void OnPageLayoutChanged() override { if (visible) PlaceGroup(false, false, true); }
        void OnGraphicsFailure(HRESULT result) override
        {
            if (result != D2DERR_RECREATE_TARGET && result != DXGI_ERROR_DEVICE_REMOVED &&
                result != DXGI_ERROR_DEVICE_RESET && result != DXGI_ERROR_DEVICE_HUNG) return;
            auto command = std::make_unique<Command>(); command->kind = COMMAND_RECOVER; Post(std::move(command));
        }
        bool IsMenuExpanded(const std::wstring& action) const override
        {
            if (!popup || !popup->Visible()) return false;
            return (action == L"showSources" && popupMenu == L"sources") ||
                (action.starts_with(L"showDevices:") && popupMenu == action.substr(12)) ||
                (action.starts_with(L"displayMenu:") && popupMenu == action);
        }
        bool OnMenuKey(UINT key) override
        {
            if (!popup || !popup->Visible()) return false;
            switch (key)
            {
            case VK_UP: popup->MoveSelection(-1); return true;
            case VK_DOWN: popup->MoveSelection(1); return true;
            case VK_RETURN: case VK_SPACE: ActivateMenu(); return true;
            case VK_ESCAPE: CloseMenu(); return true;
            case VK_TAB: CloseMenu(); return false;
            case VK_LEFT: case VK_RIGHT: return true;
            default: return false;
            }
        }
        bool OnMenuWheel(int delta) override
        {
            if (!popup || !popup->Visible()) return false;
            popup->Wheel(delta);
            return true;
        }

        static RECT TrafficBounds(const CardWindow& card)
        {
            auto area = card.Bounds();
            auto scale = card.DpiScale();
            area.bottom = area.top + static_cast<LONG>(std::lround(Layout::TrafficCalendarBottom * scale));
            area.top += static_cast<LONG>(std::lround(Layout::TrafficCalendarTop * scale));
            return area;
        }

        HWND WheelTarget(POINT point) const
        {
            if (!visible) return nullptr;
            // Do not act through another topmost window that obscures a card.
            const auto hit = WindowFromPoint(point);
            if (popup && popup->Contains(point))
            {
                DWORD process{};
                GetWindowThreadProcessId(hit, &process);
                return process == GetCurrentProcessId() ? window.load() : nullptr;
            }
            if (auto* traffic = Card(Kind::Traffic); traffic && traffic->Visible() && hit == traffic->Handle())
            {
                const auto bounds = TrafficBounds(*traffic);
                return PtInRect(&bounds, point) ? hit : nullptr;
            }
            for (const auto& [kind, card] : cards)
                if (card->Visible() && hit == card->Handle() &&
                    (kind == Kind::Weather || kind == Kind::PeripheralBattery)) return hit;
            return nullptr;
        }

        void RouteWheel(HWND target, int delta)
        {
            if (!visible) { pageWheel.Reset(); return; }
            const int pages = pageWheel.Consume(target, delta);
            if (!pages) return;
            if (target == window.load())
            {
                if (!popup || !popup->Visible()) { pageWheel.Reset(); return; }
                for (int i = 0; i < std::abs(pages); ++i) popup->Wheel(pages > 0 ? -WHEEL_DELTA : WHEEL_DELTA);
                return;
            }
            for (const auto& [kind, card] : cards)
                if (card->Visible() && card->Handle() == target)
                {
                    if (kind == Kind::Traffic) BrowseTraffic(-pages);
                    else card->TurnPage(pages);
                    break;
                }
        }

        bool OnWheel(POINT point, int delta) override
        {
            // With the scoped hook installed, its posted event is the sole dispatcher.
            // Native wheel delivery may target the focused HWND instead of the hovered one.
            if (!mouseHook) RouteWheel(WheelTarget(point), delta);
            return true;
        }

        // ---- lifecycle ------------------------------------------------------

        bool Start(HWND ownerWindow, HINSTANCE application)
        {
            if (started) return true;
            owner = ownerWindow;
            instance = application;
            std::promise<bool> ready;
            auto future = ready.get_future();
            thread = std::thread([this, ready = std::move(ready)]() mutable { Run(std::move(ready)); });
            const bool ok = future.get();
            started = ok;
            if (!ok && thread.joinable()) thread.join();
            return ok;
        }

        void Stop()
        {
            if (!thread.joinable()) return;
            auto command = std::make_unique<Command>();
            command->kind = COMMAND_STOP;
            Post(std::move(command));
            if (thread.joinable()) thread.join();
            UninstallHooks();
            started = false;
        }

        void Run(std::promise<bool> ready);
        const MaterialSettings& Material() const { return previewMica ? previewMaterial : config.material; }
        bool HasDisplayableCard() const
        {
            return std::any_of(std::begin(AllKinds), std::end(AllKinds), [&](Kind k) { return snapshot.CanDisplay(k); });
        }
        bool EnsureGraphics();
        void ReleaseCardGraphics();
        CardEnvironment BuildEnvironment();
        void CreateCards();
        void PlaceGroup(bool animate, bool showAll, bool reflow = false);
        void MoveGroup(float offset);
        void AnimateGroup(bool showing, bool animate);
        int TargetFrameRate(HMONITOR monitor = nullptr) const;
        void StartGroupTimer();
        void StopGroupMotion(bool settle);
        void FinishHiding();
        void GroupFrame();
        void RestoreBackdropWindows(bool preserveGlass = false);
        void StopBackdrop(bool resetRetry = false, bool preserveDiagnostic = false, bool releaseResources = false, bool preserveGlass = false);
        bool ArmBackdropTimer(LONGLONG delay);
        void UpdateBackdropDiagnostics(const wchar_t* stage, HRESULT result = S_OK);
        void RecordBackdropFailure(const wchar_t* operation, HRESULT result);
        void FailBackdrop(const wchar_t* operation, HRESULT result);
        void ConfigureBackdrop(bool scheduleTick = true);
        void BackdropTick();
        void FinishBackdropTick();
        bool RenderLiveGlass(bool settle = false);
        void UpdateEnvironment(bool force);
        void RefreshSnapshot(const Protocol::Changes& changes);
        void OnTask();
        void OnPipeMessages();
        void OnIdle(ULONGLONG now);
        CardWindow* Card(Kind kind) const;
        void HideAll(const std::wstring& reason, bool animate);
        void ShowCards();
        void DestroyIdleCards();
        void ScheduleWarmup();
        void CancelWarmup();
        void WarmHiddenCards();
        void UpdateIdleTimer(UINT timeout = IdleMilliseconds);
        void UpdateBackdropIdleTimer();
        void RequestInitialState();
        std::wstring RequestTraffic(bool browse = false);
        void BrowseTraffic(int weeks, bool today = false);
        void ApplyConfig(const Config& value);
        void ConfigurationChanged();
        void Status(const wchar_t* message);
        void DetectEnvironment();
        void OpenMenu(const std::wstring& menu, const std::vector<Layout::Region>& items, RECT anchor);
        void ShowDeviceMenu(const std::wstring& flow);
        void ShowSourceMenu();
        void ShowDisplayMenu(const std::wstring& menu);
        void OnCardAction(const std::wstring& action, const std::wstring& name);
        void ActivateMenu();
        void CloseMenu(bool animate = true);
        bool MenuContains(POINT point) const;
        void PublishHookBounds();
        HWND HookWheelTarget(POINT point);
        void InstallHooks();
        void UninstallHooks();
        void OnGlobalPointer(POINT point, bool leftButton);
        bool EscapeCard();
    };

    void CardHost::Impl::Status(const wchar_t* message)
    {
        snapshot.statusText = message ? message : L"";
    }

    std::wstring CardHost::Impl::RequestTraffic(bool browse)
    {
        if (!trafficRequest.empty()) return trafficRequest;
        if (!browse) desiredWeek = snapshot.traffic.weeksBack;
        requestedWeek = desiredWeek;
        const auto query = "{\"weeks\":" + std::to_string(Layout::TrafficWeeks) +
            ",\"weeksBack\":" + std::to_string(requestedWeek) + ",\"browse\":" + (browse ? "true}" : "false}");
        trafficRequest = client.Request(L"getTrafficHistory", query, L"traffic");
        return trafficRequest;
    }

    void CardHost::Impl::BrowseTraffic(int weeks, bool today)
    {
        auto& state = snapshot.traffic;
        if (!visible || !state.available) return;
        const int base = trafficRequest.empty() ? state.weeksBack : desiredWeek;
        const int target = today ? 0 : static_cast<int>(std::clamp<long long>(
            static_cast<long long>(base) + weeks, 0, state.maxWeeksBack));
        if (today)
        {
            state.FollowToday();
            if (auto* card = Card(Kind::Traffic)) card->SetSnapshot(snapshot);
        }
        if (target == base) return;
        // During rapid scrolling keep only the most recent destination, never
        // fill the command queue with obsolete intermediate requests.
        desiredWeek = target;
        if (trafficRequest.empty()) RequestTraffic(true);
    }

    void CardHost::Impl::RequestInitialState()
    {
        // Resident caches are refreshed by Media before the group opens. The
        // visibility subscription revalidates them without duplicate requests.
        // A first click can beat prewarm, including on a freshly reconnected
        // resident host. Negotiate the viewport before relying on refreshes.
        if (config.IsEnabled(Kind::Traffic) &&
            (config.OnDemand() || snapshot.traffic.revision < 0 || !snapshot.traffic.maxWeeksBack))
            RequestTraffic();
        // getState includes the update and peripheral snapshots. The group visibility
        // subscription starts discovery and refreshes enabled audio/weather lanes.
        client.Request(L"getState", SnapshotCapabilities, L"state");
        if (config.IsEnabled(Kind::AiUsage)) client.Request(L"getAiUsage", {}, L"aiUsage");
        client.Request(L"subscribeCardLyrics", "{\"visible\":true,\"session\":1}", L"lyrics");
    }

    bool CardHost::Impl::EnsureGraphics()
    {
        const auto preferred = Graphics::DriverFor(Material().kind);
        // Never replace a visible HWND or interrupt a reversed exit just because
        // a settings preview crossed the glass boundary. Migrate at a quiet open.
        if (device && !visible && !groupMoving && graphics.Preference() != preferred)
            ReleaseCardGraphics();
        if (device) return true;
        try
        {
            if (!compositor) compositor = winrt::Windows::UI::Composition::Compositor();
            device = graphics.CreateGraphicsDevice(compositor, lastError, preferred);
            if (device) return true;
        }
        catch (const winrt::hresult_error& error)
        {
            lastError = error.message().c_str();
        }
        // Keep the command window alive. A later prewarm or explicit open
        // can recover from a temporary driver or composition failure.
        graphics.Release();
        compositor = nullptr;
        Status(lastError.c_str());
        return false;
    }

    CardEnvironment CardHost::Impl::BuildEnvironment()
    {
        CardEnvironment environment;
        environment.allowLiveCapture = !Offscreen();
        environment.graphics = &graphics;
        environment.compositor = compositor;
        environment.device = device;
        environment.dark = previewTheme ? previewDark : snapshot.toolWindowTheme == 1 ? false : snapshot.toolWindowTheme == 2 ? true : dark;
        environment.highContrast = highContrast;
        environment.reducedMotion = reducedMotion;
        environment.mica = previewMica ? previewTuning : config.mica;
        environment.material = Material();
        if (previewMica) environment.mica.vivid = previewVivid;
        environment.fontFamily = config.font.empty() ? L"Microsoft YaHei UI" : config.font;
        return environment;
    }

    void CardHost::Impl::CreateCards()
    {
        if (popup && popup->Visible() && !config.IsEnabled(popupMenu == L"sources" ? Kind::Media : Kind::Device))
            CloseMenu();
        const auto environment = BuildEnvironment();
        for (Kind kind : AllKinds)
        {
            if (!snapshot.CanDisplay(kind)) { cards.erase(kind); continue; }
            if (cards.find(kind) != cards.end()) continue;
            auto card = std::make_unique<CardWindow>(kind, *this);
            if (!card->Create(environment, instance))
            {
                lastError = L"card window creation failed";
                continue;
            }
            card->SetSnapshot(snapshot);
            cards[kind] = std::move(card);
        }
    }

    CardWindow* CardHost::Impl::Card(Kind kind) const
    {
        const auto found = cards.find(kind);
        return found == cards.end() ? nullptr : found->second.get();
    }

    // The card thread never asks MFC for theme state: it reads the same system
    // signals WinUI used, so light/dark, contrast and motion stay consistent.
    void CardHost::Impl::DetectEnvironment()
    {
        DWORD appsLight = 1;
        DWORD size = sizeof(appsLight);
        if (RegGetValueW(HKEY_CURRENT_USER,
            L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",
            L"AppsUseLightTheme", RRF_RT_REG_DWORD, nullptr, &appsLight, &size) == ERROR_SUCCESS)
            dark = appsLight == 0;
        HIGHCONTRASTW contrast{ sizeof(contrast) };
        highContrast = SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0) &&
            (contrast.dwFlags & HCF_HIGHCONTRASTON) != 0;
        BOOL animations = TRUE;
        reducedMotion = !SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, &animations, 0) || !animations;
    }

    void CardHost::Impl::UpdateEnvironment(bool force)
    {
        if ((reducedMotion || highContrast) && groupMoving) StopGroupMotion(true);
        const auto environment = BuildEnvironment();
        for (auto& [kind, card] : cards)
        {
            UNREFERENCED_PARAMETER(kind);
            card->ApplyEnvironment(environment);
            if (force) card->SetSnapshot(snapshot);
        }
        if (popup) popup->ApplyEnvironment(environment);
        // Appearance changes invalidate renderer caches, not a healthy desktop
        // duplication session. A new environment may retry a blocked session.
        backdropRetries = 0;
        backdropBlocked = false;
        if (!backdrop.Running()) StopBackdrop();
        ConfigureBackdrop();
    }

    void CardHost::Impl::RestoreBackdropWindows(bool preserveGlass)
    {
        for (auto& [kind, card] : cards) card->EnableLiveBackdrop(false, false, preserveGlass);
        if (popup) popup->EnableLiveBackdrop(false, false, preserveGlass);
    }

    void CardHost::Impl::StopBackdrop(bool resetRetry, bool preserveDiagnostic, bool releaseResources, bool preserveGlass)
    {
        // A poll/render failure can stop capture from inside the resting tick.
        // Include that last tick before emitting the summary, exactly once.
        FinishBackdropTick();
        if (backdropTimer) CancelWaitableTimer(backdropTimer);
        backdropTimerArmed = false;
        nextControlFrame = {};
        waitForGroupRest = false;
        backdropRetryAt = 0;
        // Stop acquiring before restoring any HWND to the captured desktop.
        const bool hadCapture = backdrop.Running() || backdrop.ResourcesRetained();
        backdrop.Stop();
        RestoreBackdropWindows(preserveGlass);
        // Drop renderer effect inputs before the final D3D destruction flush.
        if (releaseResources) backdrop.ReleaseResources();
        UpdateBackdropIdleTimer();
        const bool resourcesReleased = backdrop.TakeResourcesReleased();
        // Configuring an ordinary Mica or solid card should not flush the D3D
        // immediate context and evict the device caches on every single open.
        if (resourcesReleased || (releaseResources && hadCapture)) graphics.TrimResources();
        if (backdropSummaryPending)
        {
            backdropSummaryPending = false;
            Microsoft::WRL::ComPtr<IDXGIAdapter> adapter;
            DXGI_ADAPTER_DESC desc{};
            const auto dxgiDevice = graphics.DxgiDevice();
            std::wstring adapterName = dxgiDevice && SUCCEEDED(dxgiDevice->GetAdapter(adapter.GetAddressOf())) &&
                SUCCEEDED(adapter->GetDesc(&desc)) ? desc.Description : L"unknown";
            std::replace(adapterName.begin(), adapterName.end(), L'\r', L' ');
            std::replace(adapterName.begin(), adapterName.end(), L'\n', L' ');
            const auto& renderStats = GlassRenderStats();
            wchar_t message[1024]{};
            _snwprintf_s(message, _TRUNCATE, L"TaskBarWidgets backdrop: summary target_fps=%d effective_fps=%d "
                L"captured_frames=%llu rendered_frames=%llu resting_ticks=%llu avg_work_us=%llu max_work_us=%llu "
                L"late_ticks=%llu card_glass_us=%llu card_glass_count=%llu control_lens_us=%llu control_lens_count=%llu "
                L"last_refresh_lenses=%llu render_adapter=%ls gpu_local_mb=%.2f capture_resources=%ls\n",
                backdropTargetFps, backdropEffectiveFps,
                static_cast<unsigned long long>(backdrop.CapturedFrames() - backdropCapturedAtStart),
                static_cast<unsigned long long>(backdropRenderedFrames - backdropRenderedAtStart),
                static_cast<unsigned long long>(backdropRestingTicks),
                static_cast<unsigned long long>(backdropRestingTicks ? backdropTickWorkUs / backdropRestingTicks : 0),
                static_cast<unsigned long long>(backdropMaxTickWorkUs),
                static_cast<unsigned long long>(backdropLateTicks),
                static_cast<unsigned long long>(renderStats.cardUs), static_cast<unsigned long long>(renderStats.cardCount),
                static_cast<unsigned long long>(renderStats.controlUs), static_cast<unsigned long long>(renderStats.controlCount),
                static_cast<unsigned long long>(renderStats.lastControlRefresh), adapterName.c_str(),
                static_cast<double>(graphics.LocalVideoMemoryUsage()) / (1024 * 1024),
                backdrop.ResourcesRetained() ? L"retained" : L"released");
            OutputDebugStringW(message);
            if (!Offscreen()) AppendBackdropLog(message);
        }
        if (resetRetry)
        {
            backdropMonitor = nullptr;
            backdropRetries = 0;
            backdropBlocked = false;
        }
        if (!preserveDiagnostic) UpdateBackdropDiagnostics(L"inactive");
    }

    bool CardHost::Impl::ArmBackdropTimer(LONGLONG delay)
    {
        if (!backdropTimer)
        {
            backdropTimer = CreateWaitableTimerExW(nullptr, nullptr,
                CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_MODIFY_STATE | SYNCHRONIZE);
            if (!backdropTimer) backdropTimer = CreateWaitableTimerExW(nullptr, nullptr,
                0, TIMER_MODIFY_STATE | SYNCHRONIZE);
        }
        LARGE_INTEGER due{}; due.QuadPart = -std::max(1LL, delay);
        backdropTimerArmed = backdropTimer &&
            SetWaitableTimer(backdropTimer, &due, 0, nullptr, nullptr, FALSE);
        return backdropTimerArmed;
    }

    void CardHost::Impl::UpdateBackdropDiagnostics(const wchar_t* stage, HRESULT result)
    {
        const bool stageChanged = stage && backdropStage != stage;
        const bool errorChanged = FAILED(result) && backdropLastResult != result;
        if (stage) backdropStage = stage;
        backdropLastResult = result;
        if (stageChanged || errorChanged)
        {
            wchar_t message[256]{};
            _snwprintf_s(message, _TRUNCATE, L"TaskBarWidgets backdrop: stage=%ls hr=0x%08X frames=%llu blocked=%d running=%d\n",
                backdropStage.c_str(), static_cast<unsigned>(backdropLastResult),
                static_cast<unsigned long long>(backdropRenderedFrames),
                backdropBlocked ? 1 : 0, backdrop.Running() ? 1 : 0);
            OutputDebugStringW(message);
            if (!Offscreen()) AppendBackdropLog(message);
        }
        std::lock_guard lock(backdropMutex);
        backdropDiagnostics.stage = backdropStage;
        backdropDiagnostics.lastResult = backdropLastResult;
        backdropDiagnostics.renderedFrames = backdropRenderedFrames;
        backdropDiagnostics.blocked = backdropBlocked;
        backdropDiagnostics.running = backdrop.Running();
    }

    void CardHost::Impl::RecordBackdropFailure(const wchar_t* operation, HRESULT result)
    {
        // Boolean-only render APIs may not expose a more specific HRESULT.
        if (SUCCEEDED(result)) result = E_FAIL;
        wchar_t diagnostic[128]{};
        _snwprintf_s(diagnostic, _TRUNCATE, L"live backdrop %ls failed (HRESULT 0x%08X)",
            operation, static_cast<unsigned>(result));
        lastError = diagnostic;
        UpdateBackdropDiagnostics(operation, result);
    }

    void CardHost::Impl::FailBackdrop(const wchar_t* operation, HRESULT result)
    {
        RecordBackdropFailure(operation, result);
        StopBackdrop(false, true, true, visible && !shuttingDown && backdropRetries < 2);
        // At most three attempts (initial plus two delayed retries) per open,
        // environment or display generation, even after a brief successful retry.
        if (backdropRetries >= 2)
        {
            backdropBlocked = true;
            UpdateBackdropDiagnostics(L"fallback-blocked", backdropLastResult);
            return;
        }
        ++backdropRetries;
        backdropRetryAt = GetTickCount64() + 1000;
        if (!ArmBackdropTimer(10'000'000))
        {
            RecordBackdropFailure(L"retry timer", HRESULT_FROM_WIN32(GetLastError()));
            backdropRetryAt = 0;
            backdropBlocked = true;
            UpdateBackdropDiagnostics(L"fallback-blocked", backdropLastResult);
            return;
        }
        UpdateBackdropDiagnostics(L"retry-backoff", backdropLastResult);
    }

    void CardHost::Impl::ConfigureBackdrop(bool scheduleTick)
    {
        // A sent input message cannot make outgoing COM/WinRT calls. Always
        // resume from our own posted dispatch, including synchronous HWND paths.
        if (InSendMessageEx(nullptr) & (ISMEX_SEND | ISMEX_NOTIFY | ISMEX_CALLBACK))
        {
            if (!backdropConfigurePending)
                backdropConfigurePending = PostMessageW(window, WM_CARD_BACKDROP, 0, 0) != FALSE;
            return;
        }
        const bool popupGlass = popup && IsWindowVisible(popup->Handle()) && popup->HasLiquidGlass();
        const bool cardGlass = std::any_of(cards.begin(), cards.end(), [](const auto& entry) {
            return entry.second->Visible() && entry.second->HasLiquidGlass();
        });
        // An exit animation keeps the glass until StopGroupMotion hides the cards.
        if ((!visible && !groupMoving) || Offscreen() || highContrast || shuttingDown ||
            !graphics.Ready() || !device || Material().glassOpacity <= 0 || (!cardGlass && !popupGlass))
        {
            const auto& material = Material();
            StopBackdrop(false, false, material.kind != MaterialKind::LiquidGlass || highContrast ||
                Offscreen() || shuttingDown || !graphics.Ready() || !device);
            return;
        }

        // Entrance HWNDs may be temporarily below the monitor. Choose the final
        // layout instead, falling back to the taskbar entry's anchor.
        RECT restBounds{};
        for (const auto& [kind, bounds] : groupRestBounds) UnionRect(&restBounds, &restBounds, &bounds);
        const HMONITOR monitor = IsRectEmpty(&restBounds)
            ? MonitorFromPoint(anchor, MONITOR_DEFAULTTONEAREST)
            : MonitorFromRect(&restBounds, MONITOR_DEFAULTTONEAREST);
        if (monitor != backdropMonitor)
        {
            StopBackdrop(true, false, backdrop.Monitor() && backdrop.Monitor() != monitor);
            backdropMonitor = monitor;
            backdropEffectiveFps = 0;
        }
        if (waitForGroupRest && groupMoving) return;
        waitForGroupRest = false;
        // Monitor changes (including WM_DISPLAYCHANGE), a new opening or a new
        // FPS setting invalidate this rate. Don't enumerate modes every tick.
        if (!backdropEffectiveFps || backdropFpsSetting != config.animationFps)
        {
            backdropFpsSetting = config.animationFps;
            backdropTargetFps = backdropEffectiveFps = TargetFrameRate(backdropMonitor);
            backdropOverBudgetTicks = backdropBudgetTicks = 0;
        }
        // Set before Start as well as on the live WGC session. Animation keeps
        // its original cadence even after the resting sampler has stepped down.
        backdrop.SetTargetFrameInterval(groupMoving ? groupFrameInterval :
            std::chrono::nanoseconds(1'000'000'000 / backdropEffectiveFps));
        if (backdropBlocked)
        {
            // Show() may have excluded a newly opened HWND during fallback.
            RestoreBackdropWindows();
            UpdateBackdropDiagnostics(L"fallback-blocked", backdropLastResult);
            return;
        }
        const ULONGLONG now = GetTickCount64();
        if (backdropRetryAt && now < backdropRetryAt)
        {
            RestoreBackdropWindows(true);
            UpdateBackdropDiagnostics(L"retry-backoff", backdropLastResult);
            if (!ArmBackdropTimer(static_cast<LONGLONG>(backdropRetryAt - now) * 10000))
            {
                RecordBackdropFailure(L"retry timer", HRESULT_FROM_WIN32(GetLastError()));
                backdropRetryAt = 0;
                backdropBlocked = true;
                UpdateBackdropDiagnostics(L"fallback-blocked", backdropLastResult);
            }
            return;
        }
        backdropRetryAt = 0;

        // Excluded cards are invisible to the capture, so a menu above one would
        // refract the desktop behind it and hide the card's own content. While
        // the menu is logically open, the cards it covers join the capture with
        // frozen glass; closing the menu re-excludes them before it fades out.
        const bool menuOpen = popupGlass && popup->Visible();
        const RECT menuBounds = menuOpen ? popup->Bounds() : RECT{};
        const auto underMenu = [&](const auto& card)
        {
            RECT cardBounds = card.Bounds(), overlap{};
            return menuOpen && IntersectRect(&overlap, &cardBounds, &menuBounds);
        };
        // Reserve the entire path once, including the last settling frame.
        // During reflow each edge interpolates between its old and new bounds.
        RECT sample = restBounds;
        if (groupMoving && groupReflowFrom.empty())
        {
            RECT end = restBounds;
            OffsetRect(&end, 0, static_cast<int>(std::lround(std::max(groupFrom, groupTo))));
            UnionRect(&sample, &sample, &end);
        }
        for (const auto& [kind, from] : groupReflowFrom) UnionRect(&sample, &sample, &from);
        float scale = 1.f;
        excludedWindows.clear();
        excludedWindows.reserve(cards.size() + 1);
        for (auto& [kind, card] : cards)
        {
            if (!card->Visible() || !card->HasLiquidGlass()) continue;
            const auto current = card->Bounds();
            UnionRect(&sample, &sample, &current);
            scale = std::max(scale, card->DpiScale());
            if (!underMenu(*card)) excludedWindows.push_back(card->Handle());
        }
        if (!IsRectEmpty(&sample))
        {
            const int margin = LiquidGlassBrush::SamplingMargin(scale);
            InflateRect(&sample, margin, margin);
        }
        if (popupGlass)
        {
            const auto menu = popup->CaptureBounds();
            UnionRect(&sample, &sample, &menu);
            excludedWindows.push_back(popup->Handle());
        }
        backdrop.SetSampleBounds(sample);
        // Update the live WGC list before changing renderer exclusions. Its
        // settling gate rejects queued/in-flight frames from the previous list.
        if (!backdrop.SetExcludedWindows(excludedWindows))
        {
            FailBackdrop(backdrop.Diagnostic(), backdrop.LastResult());
            return;
        }
        if (backdrop.TakeResourcesReleased())
        {
            // A failed retained-pool restart may have replaced the source bitmap.
            // Drop old capture inputs but keep completed glass during recovery.
            RestoreBackdropWindows(true);
            graphics.TrimResources();
        }
        const auto applyExclusions = [&](bool sessionScoped)
        {
            HRESULT result = S_OK;
            const auto enable = [&](auto& surface, bool desired)
            {
                if (!desired) { surface.EnableLiveBackdrop(false); return; }
                SetLastError(ERROR_SUCCESS);
                if (!surface.EnableLiveBackdrop(true, sessionScoped) && SUCCEEDED(result))
                {
                    const DWORD error = GetLastError();
                    result = error ? HRESULT_FROM_WIN32(error) : E_FAIL;
                }
            };
            for (auto& [kind, card] : cards)
            {
                const bool desired = card->Visible() && card->HasLiquidGlass();
                if (desired && underMenu(*card) && card->SuspendCaptureExclusion()) continue;
                enable(*card, desired);
            }
            if (popup) enable(*popup, popupGlass);
            return result;
        };
        // Legacy capture needs affinity before startup. On a running WGC session
        // its list is already installed, so these HWNDs remain capturable elsewhere.
        HRESULT exclusionResult = applyExclusions(backdrop.SessionExclusion());
        if (FAILED(exclusionResult)) { FailBackdrop(L"capture exclusion", exclusionResult); return; }
        if (!backdrop.Running())
        {
            // Same-adapter duplication reuses the render device and starts in
            // about a millisecond, so the entrance refracts from its first
            // visible frame. Only an uncached cross-adapter device is deferred
            // until the motion ends; the cards keep the blur meanwhile.
            const auto startBegan = std::chrono::steady_clock::now();
            if (!backdrop.Start(graphics.DxgiDevice(), graphics.ResourceContext(), monitor, excludedWindows, !groupMoving))
            {
                if (backdrop.LastResult() == E_PENDING && groupMoving)
                {
                    if (backdrop.TakeResourcesReleased()) graphics.TrimResources();
                    UpdateBackdropDiagnostics(L"entrance-delay");
                    // An uncached output adapter cannot be created until the
                    // entrance ends. Re-enumerating it every 16 ms stalls motion.
                    waitForGroupRest = true;
                    return;
                }
                FailBackdrop(backdrop.Diagnostic(), backdrop.LastResult());
                return;
            }
            if (backdrop.TakeResourcesReleased()) graphics.TrimResources();
            GlassRenderStats() = {};
            backdropSummaryPending = true;
            backdropCapturedAtStart = backdrop.CapturedFrames();
            backdropRenderedAtStart = backdropRenderedFrames;
            backdropRestingTicks = backdropTickWorkUs = backdropMaxTickWorkUs = backdropLateTicks = 0;
            if (backdrop.SessionExclusion())
            {
                exclusionResult = applyExclusions(true);
                if (FAILED(exclusionResult)) { FailBackdrop(L"capture affinity restore", exclusionResult); return; }
            }
            // The start runs synchronously on the card thread; its duration is
            // logged so an entrance hitch can be attributed.
            const auto startMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                std::chrono::steady_clock::now() - startBegan).count();
            UpdateBackdropDiagnostics((std::wstring(backdrop.Diagnostic()) + L" start=" +
                std::to_wstring(startMs) + L"ms").c_str());
            UpdateBackdropDiagnostics(L"waiting-first-frame");
        }
        if (backdrop.CrossAdapter()) backdropEffectiveFps = std::min(backdropEffectiveFps, 30);
        backdrop.SetTargetFrameInterval(groupMoving ? groupFrameInterval :
            std::chrono::nanoseconds(1'000'000'000 / backdropEffectiveFps));
        if (scheduleTick && !backdropTimerArmed && !ArmBackdropTimer(1))
            FailBackdrop(L"timer", HRESULT_FROM_WIN32(GetLastError()));
    }

    void CardHost::Impl::BackdropTick()
    {
        if (!backdropTimerArmed) return;
        // The one-shot signal was consumed by the wait. In particular, a retry
        // that starts successfully but has no frame yet must arm its next tick.
        backdropTimerArmed = false;
        const auto tickStarted = std::chrono::steady_clock::now();
        // Reconcile popup animation completion and any changed glass eligibility
        // without querying settings or repainting foreground content.
        ConfigureBackdrop(false);
        if (!backdrop.Running()) return;
        // During group motion GroupFrame polls and renders right after moving
        // the HWNDs, so position and refracted content share one Composition batch.
        if (!groupMoving)
        {
            backdropTickStarted = std::chrono::steady_clock::now();
            backdropTickInterval = std::chrono::nanoseconds(1'000'000'000 / backdropEffectiveFps);
            backdrop.Poll();
            if (!backdrop.Running()) { FailBackdrop(backdrop.Diagnostic(), backdrop.LastResult()); return; }
            // Render the cached frame even without a new desktop present: bounds,
            // control hover and popup animation can change independently of pixels.
            if (!RenderLiveGlass()) return;
            FinishBackdropTick();
        }
        const auto interval = groupMoving ? groupFrameInterval :
            std::chrono::nanoseconds(1'000'000'000 / backdropEffectiveFps);
        const auto next = tickStarted + interval;
        const auto now = std::chrono::steady_clock::now();
        // Recover late frames after at least 1 ms, without adding another full
        // interval after the work or spinning on an immediately signaled timer.
        const LONGLONG delay = std::max(10'000LL,
            std::chrono::duration_cast<std::chrono::nanoseconds>(next - now).count() / 100);
        if (!ArmBackdropTimer(delay)) FailBackdrop(L"timer", HRESULT_FROM_WIN32(GetLastError()));
    }

    void CardHost::Impl::FinishBackdropTick()
    {
        if (backdropTickStarted == std::chrono::steady_clock::time_point{}) return;
        const auto work = std::chrono::steady_clock::now() - backdropTickStarted;
        backdropTickStarted = {};
        const auto workUs = static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(work).count());
        ++backdropRestingTicks;
        backdropTickWorkUs += workUs;
        backdropMaxTickWorkUs = std::max(backdropMaxTickWorkUs, workUs);
        const bool late = work > backdropTickInterval;
        if (late) ++backdropLateTicks;
        if (late) ++backdropOverBudgetTicks;
        if (++backdropBudgetTicks == 120)
        {
            if (backdropOverBudgetTicks > 30 && backdropEffectiveFps > 30)
            {
                backdropEffectiveFps = std::max(30, backdropEffectiveFps / 2);
                backdrop.SetTargetFrameInterval(std::chrono::nanoseconds(1'000'000'000 / backdropEffectiveFps));
            }
            backdropOverBudgetTicks = backdropBudgetTicks = 0;
        }
    }

    bool CardHost::Impl::RenderLiveGlass(bool settle)
    {
        if (backdrop.Settling())
        {
            UpdateBackdropDiagnostics(L"exclusion-settling");
            return true; // Keep the last rendered surfaces, including card controls.
        }
        auto& renderStats = GlassRenderStats();
        const auto controlsBefore = renderStats.controlCount;
        const auto& frame = backdrop.Frame();
        if (!frame.bitmap)
        {
            UpdateBackdropDiagnostics(L"waiting-first-frame", backdrop.LastResult());
            return true;
        }
        // Keep one cadence for controls, in motion and at rest. Advance from the
        // deadline so timer jitter at 60/120 Hz doesn't discard every other frame.
        constexpr auto period = std::chrono::nanoseconds(1'000'000'000 / 60);
        const auto now = std::chrono::steady_clock::now();
        const bool refreshControls = settle || now + std::chrono::milliseconds(1) >= nextControlFrame;
        if (refreshControls)
            nextControlFrame = (settle || now >= nextControlFrame + period ? now : nextControlFrame) + period;
        for (auto& [kind, card] : cards)
            if (card->Visible() && card->HasLiquidGlass() && !card->RenderBackdrop(frame, refreshControls))
            {
                FailBackdrop(FAILED(card->MaterialResult()) ? card->MaterialDiagnostic().c_str() : L"card controls",
                    card->MaterialResult());
                return false;
            }
        const bool menuGlass = popup && IsWindowVisible(popup->Handle()) && popup->HasLiquidGlass();
        if (menuGlass && !popup->RenderBackdrop(frame))
        {
            FailBackdrop(FAILED(popup->MaterialResult()) ? popup->MaterialDiagnostic().c_str() : L"popup controls",
                popup->MaterialResult());
            return false;
        }
        if (refreshControls || menuGlass)
            renderStats.lastControlRefresh = renderStats.controlCount - controlsBefore;
        ++backdropRenderedFrames;
        // Stage changes are logged once, so menu open/close shows whether the
        // menu itself received live refraction.
        UpdateBackdropDiagnostics(menuGlass ? L"live-refraction+menu" : L"live-refraction");
        return true;
    }

    void CardHost::Impl::FinishHiding()
    {
        // Restore capture affinity while the HWNDs are still visible to avoid stale
        // glass frames. Keep input disabled until each window has actually hidden.
        StopBackdrop();
        for (auto& [kind, card] : cards)
        {
            card->Hide(false);
            if (!shuttingDown && !IsWindowVisible(card->Handle()))
                EnableWindow(card->Handle(), TRUE);
        }
    }

    void CardHost::Impl::StopGroupMotion(bool settle)
    {
        const bool wasMoving = groupMoving;
        if (groupTimer) CancelWaitableTimer(groupTimer);
        groupMoving = false;
        if (!groupReflowFrom.empty())
        {
            if (settle) { groupReflowProgress = 1; MoveGroup(0); }
            // End the content-size pin once, never on an animation frame. An
            // interrupted resize continues show/hide from its current geometry.
            for (auto& [kind, rest] : groupRestBounds)
                if (auto* card = Card(kind))
                {
                    if (!settle) rest = card->Bounds();
                    card->Place(rest, card->DpiScale());
                }
            groupReflowFrom.clear();
        }
        if (settle)
        {
            if (!visible) FinishHiding();
            MoveGroup(0);
            if (visible && waitForGroupRest) ConfigureBackdrop();
            if (!visible && wasMoving) ScheduleWarmup();
        }
    }

    // Initial placement, showing and topmost ordering are one transaction.
    // Motion only changes bounds, without touching focus or popup z-order.
    using GroupMoves = std::vector<std::pair<CardWindow*, RECT>>;

    static void CommitPositions(const GroupMoves& moves, UINT flags)
    {
        if (moves.empty()) return;
        const HWND after = (flags & SWP_NOZORDER) ? nullptr : HWND_TOPMOST;
        flags |= SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        HDWP transaction = BeginDeferWindowPos(static_cast<int>(moves.size()));
        for (const auto& [card, bounds] : moves)
        {
            if (!transaction) break;
            transaction = DeferWindowPos(transaction, card->Handle(), after,
                bounds.left, bounds.top, bounds.right - bounds.left, bounds.bottom - bounds.top, flags);
        }
        const bool committed = transaction && EndDeferWindowPos(transaction);
        for (const auto& [card, bounds] : moves)
        {
            if (committed || SetWindowPos(card->Handle(), after, bounds.left, bounds.top,
                bounds.right - bounds.left, bounds.bottom - bounds.top, flags))
                card->CommitGroupBounds(bounds);
            else if (flags & SWP_SHOWWINDOW)
                card->Hide(false);
        }
    }

    void CardHost::Impl::MoveGroup(float offset)
    {
        groupOffset = offset;
        GroupMoves moves;
        moves.reserve(groupRestBounds.size());
        for (const auto& [kind, rest] : groupRestBounds)
        {
            if (auto* card = Card(kind); card && card->Handle())
            {
                RECT bounds = rest;
                if (const auto from = groupReflowFrom.find(kind); from != groupReflowFrom.end())
                {
                    const auto mix = [this](LONG a, LONG b) {
                        return a + static_cast<LONG>(std::lround((b - a) * groupReflowProgress));
                    };
                    bounds = {mix(from->second.left, rest.left), mix(from->second.top, rest.top),
                        mix(from->second.right, rest.right), mix(from->second.bottom, rest.bottom)};
                }
                OffsetRect(&bounds, 0, static_cast<int>(std::lround(offset)));
                const auto current = card->Bounds();
                if (!EqualRect(&current, &bounds)) moves.emplace_back(card, bounds);
            }
        }
        CommitPositions(moves, SWP_NOZORDER | (groupReflowFrom.empty() ? SWP_NOSIZE : 0));
    }

    void CardHost::Impl::AnimateGroup(bool showing, bool animate)
    {
        StopGroupMotion(false);
        groupFrom = groupOffset;
        groupTo = showing ? 0.0f : groupDistance;
        if (!animate || reducedMotion || highContrast || groupRestBounds.empty() ||
            std::abs(groupTo - groupFrom) < 0.5f)
        {
            if (!showing) FinishHiding();
            MoveGroup(0);
            return;
        }
        groupDuration = std::max(1, static_cast<int>((showing ? 280 : 240) *
            (100.0f / std::clamp(config.animationSpeedPercent, 50, 300)) *
            std::min(1.0f, std::abs(groupTo - groupFrom) / std::max(1.0f, groupDistance))));
        StartGroupTimer();
    }

    int CardHost::Impl::TargetFrameRate(HMONITOR monitor) const
    {
        MONITORINFOEXW info{}; info.cbSize = sizeof(info);
        DEVMODEW mode{}; mode.dmSize = sizeof(mode);
        int fps = config.animationFps;
        if (fps == 0 && GetMonitorInfoW(monitor ? monitor : MonitorFromPoint(anchor, MONITOR_DEFAULTTONEAREST), &info) &&
            EnumDisplaySettingsW(info.szDevice, ENUM_CURRENT_SETTINGS, &mode) && mode.dmDisplayFrequency > 1)
            fps = static_cast<int>(mode.dmDisplayFrequency);
        return std::clamp(fps > 0 ? fps : 60, 30, 240);
    }

    void CardHost::Impl::StartGroupTimer()
    {
        // The card STA waits on a high-resolution timer alongside its messages.
        // No worker callback or continuously running background frame loop.
        groupFrameInterval = std::chrono::nanoseconds(1'000'000'000 / TargetFrameRate());
        if (!groupTimer) groupTimer = CreateWaitableTimerExW(nullptr, nullptr,
            CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_MODIFY_STATE | SYNCHRONIZE);
        groupLastFrame = groupNextFrame = std::chrono::steady_clock::now();
        groupElapsed = 0;
        groupFirstFrame = true;
        groupMoving = true;
        LARGE_INTEGER due{}; due.QuadPart = -1;
        if (!groupTimer || !SetWaitableTimer(groupTimer, &due, 0, nullptr, nullptr, FALSE)) StopGroupMotion(true);
    }

    void CardHost::Impl::GroupFrame()
    {
        if (!groupMoving) return;
        const auto frameStarted = std::chrono::steady_clock::now();
        if (groupFirstFrame)
        {
            // Setup between StartGroupTimer and here (synchronous capture
            // start on the same thread) must not consume the animation.
            groupFirstFrame = false;
            groupNextFrame = frameStarted;
            // The reveal transaction has already placed every window at the
            // starting offset. Submit actual movement on the first timer tick.
            // Cap the step for slow screens and short/reversed animations.
            if (visible && groupReflowFrom.empty())
                groupElapsed = std::min({8.f, groupDuration * .04f,
                    std::chrono::duration<float, std::milli>(groupFrameInterval).count()});
        }
        else
        {
            const float maxStep = std::max(34.0f,
                2.0f * std::chrono::duration<float, std::milli>(groupFrameInterval).count());
            groupElapsed += std::min(maxStep,
                std::chrono::duration<float, std::milli>(frameStarted - groupLastFrame).count());
        }
        groupLastFrame = frameStarted;
        const float t = std::clamp(groupElapsed / groupDuration, 0.0f, 1.0f);
        const float remaining = 1 - t;
        const float progress = visible ? 1 - remaining * remaining * remaining : t * t;
        groupReflowProgress = progress;
        // Acquire before moving so the HWND move and the refraction for the
        // same bounds are submitted back to back on this thread.
        if (backdrop.Running())
        {
            backdrop.Poll();
            if (!backdrop.Running()) FailBackdrop(backdrop.Diagnostic(), backdrop.LastResult());
        }
        MoveGroup(groupFrom + (groupTo - groupFrom) * progress);
        auto now = std::chrono::steady_clock::now();
        if (backdrop.Running())
        {
            RenderLiveGlass(t >= 1);
            now = std::chrono::steady_clock::now();
        }
        if (t >= 1) { StopGroupMotion(true); return; }
        groupNextFrame += groupFrameInterval;
        // A late frame has already consumed its budget. Waiting a full interval
        // again halves the cadence around a refresh boundary (e.g. 120 -> 60).
        if (groupNextFrame < now) groupNextFrame = now;
        LARGE_INTEGER due{};
        due.QuadPart = -std::max(1LL, std::chrono::duration_cast<std::chrono::nanoseconds>(groupNextFrame - now).count() / 100);
        if (!SetWaitableTimer(groupTimer, &due, 0, nullptr, nullptr, FALSE)) StopGroupMotion(true);
    }

    void CardHost::Impl::PlaceGroup(bool animate, bool showAll, bool reflow)
    {
        const auto pending = discoveryDeadline.load();
        if (pending && GetTickCount64() >= pending)
        {
            HideAll(L"discovery-expired", false);
            return;
        }
        const bool continuing = groupMoving && groupReflowFrom.empty();
        StopGroupMotion(false);
        const bool resize = !pending && reflow && visible && !animate && !continuing && !reducedMotion && !highContrast;
        const auto environment = BuildEnvironment();

        std::map<Kind, float> heights;
        for (const auto& [kind, card] : cards)
        {
            if (Layout::AutoHeight(kind))
                heights[kind] = Paint::MeasureHeight(kind, snapshot, environment, Layout::WidthDip(kind),
                    card->PeripheralPage(), kind == Kind::Display && card->DisplayIndividualsExpanded());
        }
        const bool updateVisible = snapshot.CanDisplay(Kind::Update);
        auto visibleConfig = config;
        visibleConfig.enabled[L"peripheralBattery"] = snapshot.CanDisplay(Kind::PeripheralBattery);
        visibleConfig.enabled[L"aiUsage"] = snapshot.CanDisplay(Kind::AiUsage);
        const auto placement = Layout::PlaceGroup(visibleConfig, heights, anchor, owner, updateVisible,
            Paint::MeasureHeight(Kind::Update, snapshot, environment, Layout::UpdateCardWidth));
        if (!placement.valid)
        {
            if (visible && placement.diagnostic == L"no visible card")
            {
                groupRestBounds.clear();
                // A cold on-demand backend cannot discover devices until it sees
                // the opening subscription. A refresh must not extend this grace period.
                if (pending && config.IsEnabled(Kind::PeripheralBattery)) return;
                HideAll(L"no-selected-cards", false);
                return;
            }
            StopGroupMotion(true);
            Status(placement.diagnostic.c_str());
            return;
        }
        if (pending)
        {
            CancelDiscovery();
            animate = showAll = true;
        }
        lastInteraction = std::chrono::steady_clock::now();
        groupRestBounds.clear();
        RECT groupBounds{};
        for (const auto& slot : placement.slots) UnionRect(&groupBounds, &groupBounds, &slot.bounds);
        MONITORINFO monitor{sizeof(monitor)};
        const LONG bottom = GetMonitorInfoW(MonitorFromPoint(anchor, MONITOR_DEFAULTTONEAREST), &monitor)
            ? monitor.rcMonitor.bottom : groupBounds.bottom;
        // Move the highest card (including its shadow) beyond the physical screen,
        // not just the work area above the taskbar. Use the real layout before the
        // diagnostic-only offscreen translation below.
        groupDistance = static_cast<float>(std::max(0L, bottom - groupBounds.top)) +
            Layout::EdgeReserve * placement.dpiScale;
        if (!continuing) groupOffset = animate && !reducedMotion && !highContrast ? groupDistance : 0;
        GroupMoves reveal;
        for (const auto& slot : placement.slots)
        {
            auto* card = Card(slot.kind);
            if (!card) continue;
            if (slot.kind == Kind::Update && !updateVisible) continue;
            RECT bounds = slot.bounds;
            if (Offscreen()) OffsetRect(&bounds,
                GetSystemMetrics(SM_XVIRTUALSCREEN) - groupBounds.right - 1000,
                GetSystemMetrics(SM_YVIRTUALSCREEN) - groupBounds.bottom - 1000);
            groupRestBounds[slot.kind] = bounds;
            OffsetRect(&bounds, 0, static_cast<int>(std::lround(groupOffset)));
            if (showAll && visible && !card->Visible())
            {
                card->PreparePlacement(bounds, slot.scale);
                if (!IsWindowEnabled(card->Handle())) EnableWindow(card->Handle(), TRUE);
                card->PrepareShow(false);
                reveal.emplace_back(card, bounds);
                continue;
            }
            const auto previous = card->Bounds();
            if (resize && card->Visible() && card->DpiScale() == slot.scale && !EqualRect(&previous, &bounds))
            {
                groupReflowFrom[slot.kind] = previous;
                card->PrepareGroupReflow(bounds, slot.scale);
            }
            else card->Place(bounds, slot.scale);
            // A reversed exit is already on screen but disabled.
            if (showAll && visible && !IsWindowEnabled(card->Handle())) EnableWindow(card->Handle(), TRUE);
        }
        CommitPositions(reveal, SWP_SHOWWINDOW);
        // Cards that are no longer part of the layout must hide, not linger.
        for (auto& [kind, card] : cards)
        {
            if (!groupRestBounds.contains(kind)) card->Hide(false);
        }
        if (popup && popup->Visible())
        {
            const bool displayMenu = popupMenu.starts_with(L"displayMenu:");
            const auto* ownerCard = Card(popupMenu == L"sources" ? Kind::Media :
                displayMenu ? Kind::Display : Kind::Device);
            const auto current = ownerCard ? MenuAnchor(*ownerCard,
                popupMenu == L"sources" ? L"showSources" : displayMenu ? popupMenu : L"showDevices:" + popupMenu) : RECT{};
            if (!ownerCard || !ownerCard->Visible() || !EqualRect(&current, &popupAnchor)) CloseMenu();
        }
        if (!groupReflowFrom.empty())
        {
            CloseMenu(false);
            groupFrom = groupTo = groupOffset = 0;
            groupReflowProgress = 0;
            MoveGroup(0);
            groupDuration = std::max(1, static_cast<int>(180 *
                (100.0f / std::clamp(config.animationSpeedPercent, 50, 300))));
            StartGroupTimer();
        }
        else if (animate || continuing) AnimateGroup(visible, true);
        ConfigureBackdrop();
    }

    void CardHost::Impl::HideAll(const std::wstring& reason, bool animate)
    {
        UNREFERENCED_PARAMETER(reason);
        visible = false;
        CancelDiscovery();
        UninstallHooks();
        for (auto& [kind, card] : cards)
        {
            UNREFERENCED_PARAMETER(kind);
            EnableWindow(card->Handle(), FALSE);
        }
        // Start the exit before reconciling the backdrop: a moving group keeps
        // refracting, while an immediate hide stops capture here.
        AnimateGroup(false, animate);
        CloseMenu(animate);
        // Lyrics subscription stops with the cards so a hidden panel never keeps
        // lyric work alive in the media service.
        client.Request(L"subscribeCardLyrics", "{\"visible\":false,\"session\":1}");
        UpdateIdleTimer();
        ScheduleWarmup();
    }

    void CardHost::Impl::UpdateBackdropIdleTimer()
    {
        // Reuse the stopped WGC pool for a quick reopen. Its full-monitor
        // textures need not stay resident as long as the much smaller cards.
        if (!window) return;
        const bool pending = !visible && !groupMoving && !shuttingDown && backdrop.ResourcesRetained();
        if (pending && !backdropIdleDeadline)
        {
            if (SetTimer(window, BackdropIdleTimer, BackdropIdleMilliseconds, nullptr))
                backdropIdleDeadline = GetTickCount64() + BackdropIdleMilliseconds;
        }
        else if (!pending && backdropIdleDeadline)
        {
            KillTimer(window, BackdropIdleTimer);
            backdropIdleDeadline = 0;
        }
    }

    void CardHost::Impl::UpdateIdleTimer(UINT timeout)
    {
        if (!window) return;
        UpdateBackdropIdleTimer();
        // AI refreshes and repeated config messages are not user activity.
        // Resetting an existing Win32 timer here would postpone release forever.
        // Even a fully disabled group can own the graphics device created
        // during startup, or a popup left behind by its last enabled card.
        const bool shouldRelease = !visible && config.OnDemand() && !startupWarmup &&
            (device || popup || !cards.empty());
        if (shouldRelease && !idleDeadline)
        {
            const auto deadline = GetTickCount64() + timeout;
            if (SetTimer(window, IdleTimer, timeout, nullptr)) idleDeadline = deadline;
        }
        else if (!shouldRelease && idleDeadline)
        {
            KillTimer(window, IdleTimer);
            idleDeadline = 0;
        }
        if (visible && snapshot.CanDisplay(Kind::AiUsage)) SetTimer(window, AiUsageTimer, 60000, nullptr);
        else KillTimer(window, AiUsageTimer);
    }

    void CardHost::Impl::CancelWarmup()
    {
        if (window) KillTimer(window, WarmupTimer);
        warmupPending = false;
    }

    void CardHost::Impl::ScheduleWarmup()
    {
        if (!window || visible || (config.OnDemand() && !startupWarmup) || shuttingDown || groupMoving || warmupPending) return;
        if (!warmupConfigReady || (UsesPipe() && !warmupSnapshotReady)) return;
        // Coalesce incoming snapshots without postponing work on every update.
        // A hidden group has no animation or continuous frame timer.
        warmupPending = SetTimer(window, WarmupTimer, WarmupMilliseconds, nullptr) != 0;
        // Don't retain a device indefinitely if only the control pipe connects.
        // Overlap creation with the existing delay once the first snapshot arrives.
        if (warmupPending && startupWarmup && !device && HasDisplayableCard()) EnsureGraphics();
    }

    void CardHost::Impl::WarmHiddenCards()
    {
        CancelWarmup();
        if (visible || (config.OnDemand() && !startupWarmup) || shuttingDown || groupMoving) return;
        if (!warmupConfigReady || (UsesPipe() && !warmupSnapshotReady)) return;
        if (startupWarmup && !startupDataRequested)
        {
            startupDataRequested = true;
            startupWarmupDeadline = GetTickCount64() + 10000;
            // Read-only cache preparation: never mark hidden cards visible or refresh weather.
            if (UsesPipe())
            {
                if (config.IsEnabled(Kind::Traffic))
                {
                    auto history = RequestTraffic();
                    if (!history.empty()) startupRequests.push_back(std::move(history));
                }
                if (config.OnDemand())
                {
                    if (config.IsEnabled(Kind::Device))
                        if (auto id = client.Request(L"getAudio", {}, L"audio"); !id.empty())
                            startupRequests.push_back(std::move(id));
                    if (config.IsEnabled(Kind::Weather))
                        if (auto id = client.Request(L"weatherCommand", "{\"operation\":\"status\"}", L"weather"); !id.empty())
                            startupRequests.push_back(std::move(id));
                }
            }
        }
        // An empty on-demand startup still completes its normal data handshake.
        if (device || !config.OnDemand() || HasDisplayableCard())
        {
            if (!EnsureGraphics()) return;
            RECT entry{};
            if (owner && GetWindowRect(owner, &entry))
                anchor = { entry.left + (entry.right - entry.left) / 2, entry.top };
            CreateCards();
            PlaceGroup(false, false);
        }
        if (startupWarmup)
        {
            if (startupRequests.empty() || GetTickCount64() >= startupWarmupDeadline)
            {
                startupWarmup = false;
                startupRequests.clear();
                UpdateIdleTimer();
            }
            else ScheduleWarmup();
        }
    }

    void CardHost::Impl::DestroyIdleCards()
    {
        if (visible || !config.OnDemand()) return;
        startupWarmup = false;
        startupRequests.clear();
        CancelWarmup();
        StopGroupMotion(false);
        ReleaseCardGraphics();
    }

    void CardHost::Impl::ReleaseCardGraphics()
    {
        if (idleDeadline) { KillTimer(window, IdleTimer); idleDeadline = 0; }
        StopBackdrop(true, false, true);
        groupRestBounds.clear();
        popup.reset();
        cards.clear(); // Each CardWindow owns its HWND and detaches the visual tree.
        device = nullptr;
        graphics.TrimResources();
        graphics.Release();
        compositor = nullptr;
    }

    void CardHost::Impl::ShowCards()
    {
        // An empty click must neither rebuild graphics nor renew an existing lease.
        // Peripheral discovery needs a real open even before the first reading.
        if (!visible && !groupMoving && config.OnDemand() &&
            !(UsesPipe() && config.IsEnabled(Kind::PeripheralBattery)) && !HasDisplayableCard()) return;

        // Reopening during an exit keeps a running capture; the reversed motion
        // continues refracting without a restart or a blur frame.
        if (!visible && !backdrop.Running()) StopBackdrop(true);
        if (!visible)
        {
            backdropEffectiveFps = 0;
            backdropOverBudgetTicks = backdropBudgetTicks = 0;
        }
        startupWarmup = false;
        startupRequests.clear();
        CancelWarmup();
        if (!EnsureGraphics()) return;
        visible = true;
        UpdateIdleTimer();
        CreateCards();
        if (cards.empty() && UsesPipe() && config.IsEnabled(Kind::PeripheralBattery) && !discoveryDeadline)
        {
            discoveryDeadline = GetTickCount64() + DiscoveryMilliseconds;
            if (!SetTimer(window, DiscoveryTimer, DiscoveryMilliseconds, nullptr)) discoveryDeadline = 0;
        }
        PlaceGroup(true, true);
        visible = discoveryDeadline || std::any_of(cards.begin(), cards.end(), [](const auto& entry) { return entry.second->Visible(); });
        if (!visible) { StopBackdrop(); UpdateIdleTimer(); return; }
        if (!Offscreen())
            if (auto* card = Card(Kind::Media); card && card->Visible()) SetForegroundWindow(card->Handle());
        InstallHooks();
        UpdateIdleTimer();
        RequestInitialState();
    }

    void CardHost::Impl::ConfigurationChanged()
    {
        warmupConfigReady = true;
        if (UsesPipe() && !startupWarmup && (visible || !config.OnDemand()) &&
            config.IsEnabled(Kind::Traffic) && !snapshot.traffic.maxWeeksBack) RequestTraffic();
        if (config.OnDemand() && !startupWarmup) CancelWarmup();
        UpdateIdleTimer();
        UpdateEnvironment(true);
    }

    void CardHost::Impl::ApplyConfig(const Config& value)
    {
        // Both pipes can carry the same revision. Never roll a new snapshot
        // back when an older control command is delivered later.
        if (value.revision > 0 && value.revision <= config.revision) return;
        config = value;
        ConfigurationChanged();
        if (visible)
        {
            CreateCards();
            PlaceGroup(false, true);
            return;
        }
        ScheduleWarmup();
    }

    void CardHost::Impl::RefreshSnapshot(const Protocol::Changes& changes)
    {
        const bool aiLayout = changes.aiUsage &&
            ((Card(Kind::AiUsage) != nullptr) != snapshot.CanDisplay(Kind::AiUsage));
        const auto* peripheral = Card(Kind::PeripheralBattery);
        const bool peripheralLayout = changes.peripheralBattery &&
            ((peripheral != nullptr) != snapshot.CanDisplay(Kind::PeripheralBattery) ||
                (peripheral && (peripheral->CurrentSnapshot().peripheralBattery.mode != snapshot.peripheralBattery.mode ||
                    peripheral->CurrentSnapshot().peripheralBattery.Selected().size() != snapshot.peripheralBattery.Selected().size())));
        for (auto& [kind, card] : cards)
        {
            const bool changed = changes.config || changes.theme || changes.status ||
                (kind == Kind::Media && (changes.media || changes.lyrics)) ||
                (kind == Kind::Device && changes.audio) || (kind == Kind::Traffic && changes.traffic) ||
                (kind == Kind::Weather && changes.weather) || (kind == Kind::Update && changes.update) ||
                (kind == Kind::PeripheralBattery && changes.peripheralBattery) ||
                (kind == Kind::AiUsage && changes.aiUsage) ||
                (kind == Kind::Display && changes.display);
            if (!changed) continue;
            card->SetSnapshot(snapshot);
        }
        if (changes.config) ConfigurationChanged();
        else if (changes.theme) UpdateEnvironment(true);
        if (changes.aiUsage) UpdateIdleTimer();
        if (visible && (changes.config || changes.update || peripheralLayout || aiLayout))
        {
            if (EnsureGraphics()) CreateCards();
        }
        if (visible && (changes.config || changes.update || changes.weather || changes.audio ||
            changes.display || peripheralLayout || aiLayout))
            PlaceGroup(false, true, changes.display || peripheralLayout || aiLayout || !groupReflowFrom.empty());
        ScheduleWarmup();
    }

    void CardHost::Impl::OnPipeMessages()
    {
        const auto messages = client.TakeMessages();
        bool changed = false;
        Protocol::Changes accumulated;
        for (const auto& raw : messages)
        {
            const auto message = Protocol::Parse(raw);
            if (message.kind == Protocol::Kind::Snapshot)
            {
                Protocol::Changes changes;
                if (Protocol::ApplySnapshot(snapshot, message.payloadJson, changes))
                {
                    warmupSnapshotReady = true;
                    changed = true;
                    accumulated.config |= changes.config;
                    accumulated.theme |= changes.theme;
                    accumulated.media |= changes.media;
                    accumulated.audio |= changes.audio;
                    accumulated.lyrics |= changes.lyrics;
                    accumulated.traffic |= changes.traffic;
                    accumulated.weather |= changes.weather;
                    accumulated.update |= changes.update;
                    accumulated.peripheralBattery |= changes.peripheralBattery;
                    accumulated.aiUsage |= changes.aiUsage;
                    accumulated.display |= changes.display;
                    accumulated.status |= changes.status;
                }
            }
            else if (message.kind == Protocol::Kind::Reply)
            {
                const auto reply = Protocol::ParseReply(message);
                if (std::erase(startupRequests, reply.requestId) != 0) ScheduleWarmup();
                if (!trafficRequest.empty() && reply.requestId == trafficRequest)
                {
                    trafficRequest.clear();
                    // A failed intermediate hop must not discard a newer
                    // destination. Never retry a failed window on its own.
                    if (visible && desiredWeek != requestedWeek && !RequestTraffic(true).empty() && !reply.success)
                        continue;
                }
                for (auto iter = pendingSliders.begin(); iter != pendingSliders.end();)
                {
                    if (iter->second != reply.requestId) { ++iter; continue; }
                    const Kind sliderKind = iter->first == L"seek" ? Kind::Media :
                        iter->first.starts_with(L"display") ? Kind::Display : Kind::Device;
                    if (auto* card = Card(sliderKind))
                        card->AcknowledgeSlider(iter->first, reply.success);
                    iter = pendingSliders.erase(iter);
                }
                if (!reply.success)
                {
                    snapshot.statusText = reply.error;
                    lastError = reply.error; errorUntil = GetTickCount64() + 5000;
                    accumulated.status = true; changed = true; continue;
                }
                const auto colon = reply.requestId.find(L':');
                if (reply.payloadJson.empty()) continue;
                if (reply.requestId.rfind(L"audio", 0) == 0)
                {
                    if (Protocol::ApplyAudioReply(snapshot.audio, reply.payloadJson))
                    {
                        accumulated.audio = true;
                        changed = true;
                    }
                }
                else if (reply.requestId.rfind(L"traffic", 0) == 0)
                {
                    if (Protocol::ApplyTrafficReply(snapshot.traffic, reply.payloadJson))
                    {
                        accumulated.traffic = true;
                        changed = true;
                    }
                }
                else if (reply.requestId.rfind(L"weather", 0) == 0)
                {
                    if (Protocol::ApplyWeatherReply(snapshot.weather, reply.payloadJson))
                    {
                        accumulated.weather = true;
                        changed = true;
                    }
                }
                else if (reply.requestId.rfind(L"peripheral", 0) == 0)
                {
                    if (Protocol::ApplyPeripheralBatteryReply(snapshot.peripheralBattery, reply.payloadJson))
                    { accumulated.peripheralBattery = true; changed = true; }
                }
                else if (reply.requestId.rfind(L"aiUsage", 0) == 0)
                {
                    if (Protocol::ApplyAiUsageReply(snapshot.aiUsage, reply.payloadJson))
                    { accumulated.aiUsage = true; changed = true; }
                }
                else if (reply.requestId.rfind(L"display", 0) == 0)
                {
                    if (Protocol::ApplyDisplayReply(snapshot.display, reply.payloadJson))
                    { accumulated.display = true; changed = true; }
                }
                else if (reply.requestId.rfind(L"media", 0) == 0)
                {
                    if (Protocol::ApplyMediaReply(snapshot.media, reply.payloadJson))
                    {
                        accumulated.media = true;
                        changed = true;
                    }
                }
                else if (reply.requestId.rfind(L"state", 0) == 0)
                {
                    Protocol::Changes stateChanges;
                    if (Protocol::ApplySnapshot(snapshot, reply.payloadJson, stateChanges))
                    {
                        warmupSnapshotReady = true;
                        accumulated.config |= stateChanges.config;
                        accumulated.theme |= stateChanges.theme;
                        accumulated.media |= stateChanges.media;
                        accumulated.audio |= stateChanges.audio;
                        accumulated.lyrics |= stateChanges.lyrics;
                        accumulated.traffic |= stateChanges.traffic;
                        accumulated.weather |= stateChanges.weather;
                        accumulated.update |= stateChanges.update;
                        accumulated.peripheralBattery |= stateChanges.peripheralBattery;
                        accumulated.aiUsage |= stateChanges.aiUsage;
                        accumulated.display |= stateChanges.display;
                        accumulated.status |= stateChanges.status;
                        changed = true;
                    }
                }
                else if (reply.requestId.rfind(L"update", 0) == 0)
                {
                    if (Protocol::ApplyUpdateReply(snapshot.update, reply.payloadJson))
                    {
                        accumulated.update = true;
                        changed = true;
                    }
                }
                UNREFERENCED_PARAMETER(colon);
            }
            else if (message.kind == Protocol::Kind::Event && message.action == L"connectionStarted")
            {
                Protocol::ResetRevisions(snapshot);
                trafficRequest.clear();
                pendingSliders.clear();
                if (visible) RequestInitialState();
                else
                {
                    // Negotiate on every connection, even while hidden. The explicit
                    // full read also recovers a coalesced initial push.
                    client.Request(L"cardSnapshot", SnapshotCapabilities, L"state");
                    if (!config.OnDemand() && !startupWarmup && config.IsEnabled(Kind::Traffic)) RequestTraffic();
                }
            }
            else if (message.kind == Protocol::Kind::Event && message.action == L"shutdown")
            {
                HideAll(L"shutdown", false);
            }
        }
        if (errorUntil > GetTickCount64()) snapshot.statusText = lastError;
        if (changed) RefreshSnapshot(accumulated);
    }

    void CardHost::Impl::OnTask()
    {
        for (auto& command : TakeCommands())
        {
            switch (command->kind)
            {
            case COMMAND_RECOVER:
            {
                const bool restore = visible;
                HideAll(L"device-lost", false);
                ReleaseCardGraphics();
                if (restore) ShowCards();
                else ScheduleWarmup();
                break;
            }
            case COMMAND_PREPARE:
                // A cancelled press must not buy a fresh ten-minute lease. Leave
                // both a warm group and its current expiry entirely untouched.
                if (!device && !visible && !startupWarmup && !shuttingDown && config.OnDemand() &&
                    HasDisplayableCard() && EnsureGraphics())
                {
                    CreateCards();
                    UpdateIdleTimer(2000);
                    if (!idleDeadline) DestroyIdleCards();
                }
                break;
            case COMMAND_TOGGLE:
                if (visible) HideAll(L"toggle", true);
                else { anchor = command->anchor; ShowCards(); }
                break;
            case COMMAND_SHOW:
                anchor = command->anchor;
                ShowCards();
                break;
            case COMMAND_HIDE:
                HideAll(command->reason, true);
                break;
            case COMMAND_CONFIG:
                ApplyConfig(command->config);
                break;
            case COMMAND_PLACE:
                if (visible) PlaceGroup(false, false);
                else ScheduleWarmup();
                break;
            case COMMAND_ESCAPE:
                // Escape closes an open menu first; a second Escape closes cards.
                if (!EscapeCard()) HideAll(L"escape", true);
                break;
            case COMMAND_PREVIEW:
                // A preview only changes what the card thread draws; the
                // committed configuration stays untouched until it is republished.
                if (command->previewMica)
                {
                    previewMica = true;
                    previewVivid = command->previewVivid;
                    previewTuning = command->previewTuning;
                    previewMaterial = command->previewMaterial;
                }
                if (command->setTheme)
                {
                    previewTheme = command->previewTheme;
                    previewDark = command->previewDark;
                }
                UpdateEnvironment(true);
                ScheduleWarmup();
                break;
            case COMMAND_OWNER:
                owner = command->owner;
                ScheduleWarmup();
                break;
            case COMMAND_CLEAR_PREVIEW:
                previewMica = false;
                previewTheme = false;
                UpdateEnvironment(true);
                ScheduleWarmup();
                break;
            case COMMAND_MENU:
                OpenMenu(command->menu, command->items, command->menuAnchor);
                break;
            case COMMAND_MENU_ACTIVATE:
                ActivateMenu();
                break;
            case COMMAND_MENU_CLOSE:
                CloseMenu();
                break;
            case COMMAND_STATUS:
                break;
            case COMMAND_STOP:
                shuttingDown = true;
                break;
            default:
                break;
            }
        }
        if (shuttingDown)
        {
            HideAll(L"shutdown", false);
            PostQuitMessage(0);
        }
    }

    void CardHost::Impl::OnIdle(ULONGLONG now)
    {
        if (!idleDeadline) return;
        // KillTimer cannot retract a queued WM_TIMER from a cancelled press.
        // Honor the current deadline, including after device recovery.
        if (now < idleDeadline &&
            SetTimer(window, IdleTimer, static_cast<UINT>(idleDeadline - now), nullptr)) return;
        KillTimer(window, IdleTimer);
        idleDeadline = 0;
        if (!visible) DestroyIdleCards();
    }

    void CardHost::Impl::PublishHookBounds()
    {
        HookBounds next;
        if (visible)
        {
            if (auto* card = Card(Kind::Weather); card && card->Visible()) next.weather = card->Handle();
            if (auto* card = Card(Kind::Traffic); card && card->Visible())
            {
                next.traffic = card->Handle();
                next.calendar = TrafficBounds(*card);
            }
            if (auto* card = Card(Kind::PeripheralBattery); card && card->Visible()) next.peripheral = card->Handle();
            if (popup && popup->Visible()) { next.menuVisible = true; next.menu = popup->Bounds(); }
        }
        if (hookBoundsOwner && hookBoundsOwner->weather == next.weather && hookBoundsOwner->peripheral == next.peripheral &&
            hookBoundsOwner->traffic == next.traffic && EqualRect(&hookBoundsOwner->calendar, &next.calendar) &&
            hookBoundsOwner->menuVisible == next.menuVisible && EqualRect(&hookBoundsOwner->menu, &next.menu)) return;
        auto replacement = std::make_unique<HookBounds>(next);
        auto previous = std::move(hookBoundsOwner);
        hookBoundsOwner = std::move(replacement);
        hookBounds.store(hookBoundsOwner.get());
        // One reader, one hazard slot: retain at most the current snapshot and
        // the single older snapshot still in use. No callback shares a lock.
        const auto reader = hookBoundsReader.load();
        if (retiredHookBounds.get() != reader) retiredHookBounds.reset();
        if (previous.get() == reader) retiredHookBounds = std::move(previous);
    }

    HWND CardHost::Impl::HookWheelTarget(POINT point)
    {
        HookBounds* bounds{};
        do
        {
            bounds = hookBounds.load();
            hookBoundsReader.store(bounds);
        } while (bounds != hookBounds.load());
        // Copy before releasing the hazard; HWND queries never use card objects.
        const HookBounds snapshot = bounds ? *bounds : HookBounds{};
        hookBoundsReader = nullptr;
        const auto hit = WindowFromPoint(point);
        if (snapshot.menuVisible && PtInRect(&snapshot.menu, point))
        {
            DWORD process{};
            GetWindowThreadProcessId(hit, &process);
            return process == GetCurrentProcessId() ? window.load() : nullptr;
        }
        if (hit && hit == snapshot.traffic && PtInRect(&snapshot.calendar, point)) return hit;
        return hit && (hit == snapshot.weather || hit == snapshot.peripheral) ? hit : nullptr;
    }

    void CardHost::Impl::InstallHooks()
    {
        if (Offscreen() || hookThread.joinable()) return;
        PublishHookBounds();
        std::promise<void> ready;
        auto initialized = ready.get_future();
        hookThread = std::thread([this, ready = std::move(ready)]() mutable
        {
            hookThreadId = GetCurrentThreadId();
            MSG message{};
            PeekMessageW(&message, nullptr, WM_USER, WM_USER, PM_NOREMOVE);
            Impl::activeHook = this;
            mouseHook = SetWindowsHookExW(WH_MOUSE_LL, [](int code, WPARAM keys, LPARAM data) -> LRESULT
            {
                auto* self = Impl::activeHook.load();
                if (code == HC_ACTION && self && self->visible)
                {
                    const auto* info = reinterpret_cast<MSLLHOOKSTRUCT*>(data);
                    const auto point = PackPoint(info->pt);
                    if (keys == WM_MOUSEMOVE || keys == WM_MOUSEWHEEL)
                    {
                        const auto target = self->HookWheelTarget(info->pt);
                        if (target != self->hookWheelTarget)
                        {
                            self->hookWheelTarget = target;
                            ++self->hookWheelGeneration;
                        }
                    }
                    // Moves only reset partial wheel detents. Carry their target
                    // transition generation with the next wheel instead of posting
                    // moves: no backlog, and no coalesced future move can overtake
                    // an already queued wheel and erase its partial detent early.
                    if (keys == WM_MOUSEWHEEL)
                        PostMessageW(self->window, WM_CARD_WHEEL,
                            static_cast<WPARAM>(uint64_t(info->mouseData) | (uint64_t(self->hookWheelGeneration) << 32)),
                            reinterpret_cast<LPARAM>(self->hookWheelTarget));
                    else if (keys == WM_LBUTTONDOWN || keys == WM_RBUTTONDOWN)
                        PostMessageW(self->window, WM_CARD_POINTER, keys == WM_LBUTTONDOWN, static_cast<LPARAM>(point));
                }
                // These hooks have always passed every global event through.
                return CallNextHookEx(nullptr, code, keys, data);
            }, nullptr, 0);
            keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, [](int code, WPARAM keys, LPARAM data) -> LRESULT
            {
                auto* self = Impl::activeHook.load();
                if (code == HC_ACTION && (keys == WM_KEYDOWN || keys == WM_SYSKEYDOWN) && self && self->visible &&
                    reinterpret_cast<KBDLLHOOKSTRUCT*>(data)->vkCode == VK_ESCAPE &&
                    GetWindowThreadProcessId(GetForegroundWindow(), nullptr) != self->threadId)
                    PostMessageW(self->window, WM_CARD_KEY, VK_ESCAPE, 0);
                return CallNextHookEx(nullptr, code, keys, data);
            }, nullptr, 0);
            ready.set_value();
            while (GetMessageW(&message, nullptr, 0, 0) > 0)
            {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
            Impl::activeHook = nullptr;
            if (auto hook = mouseHook.exchange(nullptr)) UnhookWindowsHookEx(hook);
            if (keyboardHook) { UnhookWindowsHookEx(keyboardHook); keyboardHook = nullptr; }
        });
        // Only hook installation/queue creation is awaited, never card dispatch.
        initialized.get();
    }

    void CardHost::Impl::UninstallHooks()
    {
        if (hookThread.joinable())
        {
            PostThreadMessageW(hookThreadId, WM_QUIT, 0, 0);
            hookThread.join();
            hookThreadId = 0;
        }
        // No callbacks remain. Discard events from the previous visible group.
        MSG message{};
        if (window)
            while (PeekMessageW(&message, window, WM_CARD_WHEEL, WM_CARD_KEY, PM_REMOVE)) {}
        hookBounds = nullptr; hookBoundsReader = nullptr;
        hookBoundsOwner.reset(); retiredHookBounds.reset();
        hookWheelTarget = nullptr;
        hookWheelGeneration = dispatchedWheelGeneration = 0;
        pageWheel.Reset();
    }

    void CardHost::Impl::OnGlobalPointer(POINT point, bool leftButton)
    {
        // A click inside any card or inside an open menu keeps the group open.
        // Anything else dismisses it, exactly like the WinUI outside-click monitor.
        if (MenuContains(point)) return;
        for (const auto& [kind, card] : cards)
        {
            UNREFERENCED_PARAMETER(kind);
            if (!card->Visible()) continue;
            RECT bounds = card->Bounds();
            if (point.x >= bounds.left && point.x < bounds.right &&
                point.y >= bounds.top && point.y < bounds.bottom)
            {
                // Clicking a card dismisses its flyout, without dismissing cards.
                // Selector clicks are handled below in OnRequest as a toggle.
                const POINT dip = Layout::ToDip(POINT{point.x - bounds.left, point.y - bounds.top}, card->DpiScale());
                const auto* hit = card->Regions().Hit(dip);
                if (!hit || !IsMenuExpanded(hit->action)) CloseMenu();
                return;
            }
        }
        // The taskbar entry owns its left-click toggle; dismissing here first
        // would make that same click reopen the group.
        RECT entry{};
        if (leftButton && IsWindow(owner) && GetWindowRect(owner, &entry) && PtInRect(&entry, point)) return;
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_HIDE;
        command->reason = L"outside";
        Post(std::move(command));
    }

    // ---- services ------------------------------------------------------------

    void CardHost::Impl::OnRequest(const std::wstring& action, const std::wstring& jsonPayload)
    {
        // Card actions map onto the small set of card-channel requests. The request
        // `kind` tags the reply so it lands in the right state block.
        std::wstring request = action;
        std::wstring payload;
        const wchar_t* kind = L"misc";
        const auto quote = [](const std::wstring& value) { return Cards::Protocol::JsonString(value); };

        if (action == L"escape")
        {
            if (!EscapeCard()) HideAll(L"escape", true);
            return;
        }
        if (action == L"weatherView:today" || action == L"weatherView:forecast" ||
            action == L"weatherPage:next" || action == L"weatherPage:previous")
        {
            if (auto* card = Card(Kind::Weather))
            {
                const auto& weather = card->CurrentSnapshot().weather;
                bool forecast = weather.forecastView;
                int offset = weather.forecastOffset;
                if (action.starts_with(L"weatherView:")) { forecast = action == L"weatherView:forecast"; offset = 0; }
                else
                {
                    offset = weather.ClampOffset(weather.ClampOffset(offset) +
                        (action == L"weatherPage:next" ? weather.PageSize() : -weather.PageSize()));
                }
                card->SetWeatherView(forecast, offset);
            }
            return;
        }
        if (action == L"previous" || action == L"playPause" || action == L"next")
        {
            payload = L"{\"action\":" + quote(action) + L"}";
            request = L"mediaCommand";
            kind = L"media";
        }
        else if (action == L"seek")
        {
            // The slider reports a 0..1 ratio; Media needs seconds.
            const double ratio = std::clamp(_wtof(jsonPayload.c_str()), 0.0, 1.0);
            const double seconds = ratio * (std::max)(0.0, snapshot.media.duration);
            payload = L"{\"action\":\"seek\",\"positionSeconds\":" + std::to_wstring(seconds) + L"}";
            request = L"mediaCommand";
            kind = L"media";
        }
        else if (action == L"refreshPeripheralBatteries")
        {
            request = action;
            kind = L"peripheral";
        }
        else if (action == L"peripheralMode:compact" || action == L"peripheralMode:detailed")
        {
            request = L"setPeripheralBatteryMode";
            payload = L"{\"mode\":" + quote(action.substr(15)) + L"}";
            kind = L"peripheral";
        }
        else if (action == L"aiUsageProvider:previous" || action == L"aiUsageProvider:next")
        {
            const auto selected = snapshot.aiUsage.AdjacentProviderId(action == L"aiUsageProvider:previous" ? -1 : 1);
            if (selected.empty() || !IsAiProviderId(selected)) return;
            request = L"setAiUsagePreferences";
            payload = L"{\"providerId\":" + quote(selected) + L"}";
            kind = L"aiUsage";
        }
        else if (action == L"refreshAiUsage")
        {
            request = L"getAiUsage";
            payload = L"{\"force\":true}";
            kind = L"aiUsage";
        }
        else if (action == L"refreshWeather")
        {
            request = L"weatherCommand";
            payload = L"{\"operation\":\"refresh\"}";
            kind = L"weather";
        }
        else if (action == L"openSettings")
        {
            OnOpenSettings();
            return;
        }
        else if (action == L"openAiUsageSettings")
        {
            HideAll(L"ai-usage-settings", false);
            client.Request(L"openSettings", "{\"page\":\"aiUsage\"}");
            return;
        }
        else if (action == L"openWeatherSettings")
        {
            HideAll(L"weather-settings", false);
            client.Request(L"openSettings", "{\"page\":\"hardware\"}");
            return;
        }
        else if (action == L"installUpdate" || action == L"downloadUpdate" ||
            action == L"cancelUpdateDownload")
        {
            request = action;
            kind = L"update";
        }
        else if (action.rfind(L"toggleMute:", 0) == 0 || action.rfind(L"setVolume:", 0) == 0)
        {
            const bool mute = action.rfind(L"toggleMute:", 0) == 0;
            const auto flow = action.substr(action.find(L':') + 1);
            const auto* endpoint = AudioState::ActiveEndpoint(flow == L"input" ? snapshot.audio.inputs : snapshot.audio.outputs);
            if (!endpoint || !endpoint->canControl) return;
            payload = mute ? (endpoint->isMuted ? L"{\"muted\":false" : L"{\"muted\":true")
                : L"{\"volume\":" + jsonPayload;
            payload += L",\"flow\":" + quote(flow) + L",\"deviceId\":" + quote(endpoint->id) + L"}";
            request = mute ? L"setMute" : L"setVolume";
            kind = L"audio";
        }
        else if (action.rfind(L"showDevices:", 0) == 0)
        {
            if (jsonPayload == L"collapse" || IsMenuExpanded(action)) { CloseMenu(); return; }
            ShowDeviceMenu(action.substr(12));
            return;
        }
        else if (action == L"traffic:older" || action == L"traffic:newer" || action == L"traffic:today")
        {
            BrowseTraffic(action == L"traffic:older" ? 4 : -4, action == L"traffic:today");
            return;
        }
        else if (action == L"selectDay" || action.starts_with(L"selectDay:"))
        {
            snapshot.traffic.Select(action.starts_with(L"selectDay:") ? action.substr(10) : jsonPayload);
            if (auto* card = Card(Kind::Traffic)) card->SetSnapshot(snapshot);
            return;
        }
        else if (action == L"showSources")
        {
            if (jsonPayload == L"collapse" || IsMenuExpanded(action)) { CloseMenu(); return; }
            ShowSourceMenu();
            return;
        }
        else if (action == L"display:refresh")
        {
            request = L"displayCommand";
            payload = L"{\"action\":\"refresh\"}";
            kind = L"display";
        }
        else if (action == L"display:identify")
        {
            request = L"displayCommand";
            payload = L"{\"action\":\"identify\"}";
            kind = L"display";
        }
        else if (action == L"display:settings")
        {
            HideAll(L"display-settings", false);
            client.Request(L"openSettings", "{\"page\":\"quickCardsDisplay\"}");
            return;
        }
        else if (action == L"displayLinkedToggle")
        {
            payload = std::wstring(L"{\"action\":\"setOption\",\"option\":\"linkedLevelsActive\",\"value\":") +
                (snapshot.display.linked ? L"false}" : L"true}");
            request = L"displayCommand";
            kind = L"display";
        }
        else if (action == L"displayToggleIndividuals")
        {
            if (auto* card = Card(Kind::Display))
                card->SetDisplayIndividuals(!card->DisplayIndividualsExpanded());
            return;
        }
        else if (action == L"displayLinkedBrightness" || action.starts_with(L"displayBrightness:") ||
            action.starts_with(L"displayContrast:") || action.starts_with(L"displayVolume:"))
        {
            const double ratio = std::clamp(_wtof(jsonPayload.c_str()), 0.0, 1.0);
            const int value = static_cast<int>(std::lround(ratio * 100.0));
            if (action == L"displayLinkedBrightness")
                payload = L"{\"action\":\"setLinkedBrightness\",\"value\":" + std::to_wstring(value) + L"}";
            else
            {
                const auto colon = action.find(L':');
                const auto setting = action.starts_with(L"displayBrightness:") ? L"Brightness" :
                    action.starts_with(L"displayContrast:") ? L"Contrast" : L"Volume";
                payload = std::wstring(L"{\"action\":\"set") + setting + L"\",\"monitorId\":" +
                    quote(action.substr(colon + 1)) + L",\"value\":" + std::to_wstring(value) + L"}";
            }
            request = L"displayCommand";
            kind = L"display";
        }
        else if (action.starts_with(L"displayExclude:"))
        {
            const auto id = action.substr(15);
            bool excluded = true;
            for (const auto& monitor : snapshot.display.monitors)
                if (monitor.id == id) { excluded = !monitor.excludedFromSync; break; }
            payload = L"{\"action\":\"setMonitorExcluded\",\"monitorId\":" + quote(id) +
                L",\"excluded\":" + (excluded ? L"true" : L"false") + L"}";
            request = L"displayCommand";
            kind = L"display";
        }
        else if (action.starts_with(L"displayMenu:"))
        {
            if (jsonPayload == L"collapse" || IsMenuExpanded(action)) { CloseMenu(); return; }
            ShowDisplayMenu(action);
            return;
        }
        else if (action.starts_with(L"displaySet:"))
        {
            const auto rest = action.substr(11);
            const auto valueColon = rest.rfind(L':');
            if (valueColon == std::wstring::npos) return;
            const auto fieldColon = rest.rfind(L':', valueColon - 1);
            if (fieldColon == std::wstring::npos) return;
            const auto monitorId = rest.substr(0, fieldColon);
            const auto field = rest.substr(fieldColon + 1, valueColon - fieldColon - 1);
            const auto value = _wtoi(rest.substr(valueColon + 1).c_str());
            payload = L"{\"action\":\"setDiscrete\",\"monitorId\":" + quote(monitorId) +
                L",\"setting\":" + quote(field) + L",\"value\":" + std::to_wstring(value) + L"}";
            request = L"displayCommand";
            kind = L"display";
        }
        else if (action.starts_with(L"displayApplyProfile:"))
        {
            const auto profileId = _wtoi(action.substr(20).c_str());
            payload = L"{\"action\":\"applyProfile\",\"profileId\":" + std::to_wstring(profileId) + L"}";
            request = L"displayCommand";
            kind = L"display";
        }
        if (!request.empty())
        {
            const auto id = client.Request(request, Cards::WideToUtf8(payload), kind);
            if (action == L"seek" || action.rfind(L"setVolume:", 0) == 0 ||
                action == L"displayLinkedBrightness" || action.rfind(L"displayBrightness:", 0) == 0 ||
                action.rfind(L"displayContrast:", 0) == 0 || action.rfind(L"displayVolume:", 0) == 0)
                pendingSliders[action] = id;
        }
    }

    void CardHost::Impl::OnHideCards(const std::wstring& reason) { HideAll(reason, true); }

    static RECT MenuAnchor(const CardWindow& card, const std::wstring& action)
    {
        const auto bounds = card.Bounds();
        for (const auto& region : card.Regions().All())
            if (region.action == action)
                return RECT{ bounds.left + static_cast<LONG>(std::lround(region.bounds.left * card.DpiScale())),
                    bounds.top + static_cast<LONG>(std::lround(region.bounds.top * card.DpiScale())),
                    bounds.left + static_cast<LONG>(std::lround(region.bounds.right * card.DpiScale())),
                    bounds.top + static_cast<LONG>(std::lround(region.bounds.bottom * card.DpiScale())) };
        return bounds;
    }

    // The menu is drawn by the shared popup window; selection is turned back into
    // the same cardRequest a card widget would send.
    // A device list is built from the current audio snapshot, so the menu always
    // shows what the engine just reported.
    void CardHost::Impl::ShowDeviceMenu(const std::wstring& flow)
    {
        auto* card = Card(Kind::Device);
        if (!card || !card->Visible()) return;
        if (groupMoving) StopGroupMotion(true);
        const auto& endpoints = flow == L"input" ? snapshot.audio.inputs : snapshot.audio.outputs;
        std::vector<Layout::Region> items;
        for (const auto& endpoint : endpoints)
        {
            Layout::Region item;
            item.id = static_cast<int>(items.size()) + 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = true;
            item.selected = endpoint.isDefault;
            item.focusable = true;
            item.action = L"selectDevice:" + flow + L":" + endpoint.id;
            item.name = endpoint.isDefault ? endpoint.name + L"（默认）" : endpoint.name;
            items.push_back(std::move(item));
        }
        if (items.empty())
        {
            Layout::Region item;
            item.id = 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = false;
            item.name = L"没有可用设备";
            items.push_back(std::move(item));
        }
        OpenMenu(flow, items, MenuAnchor(*card, L"showDevices:" + flow));
    }

    void CardHost::Impl::ShowSourceMenu()
    {
        auto* card = Card(Kind::Media);
        if (!card || !card->Visible()) return;
        if (groupMoving) StopGroupMotion(true);
        std::vector<Layout::Region> items;
        for (const auto& source : snapshot.media.sources)
        {
            Layout::Region item;
            item.id = static_cast<int>(items.size()) + 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = true;
            item.selected = source.id == snapshot.media.selectedSourceId;
            item.focusable = true;
            item.action = L"selectSource:" + source.id;
            item.name = source.label.empty() ? source.id : source.label;
            items.push_back(std::move(item));
        }
        if (items.empty())
        {
            Layout::Region item;
            item.id = 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = false;
            item.name = L"没有可切换的播放源";
            items.push_back(std::move(item));
        }
        OpenMenu(L"sources", items, MenuAnchor(*card, L"showSources"));
    }

    void CardHost::Impl::ShowDisplayMenu(const std::wstring& menu)
    {
        auto* card = Card(Kind::Display);
        if (!card || !card->Visible()) return;
        if (groupMoving) StopGroupMotion(true);
        std::vector<Layout::Region> items;
        const auto addItem = [&](const std::wstring& action, const std::wstring& name, bool selected)
        {
            Layout::Region item;
            item.id = static_cast<int>(items.size()) + 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = true;
            item.selected = selected;
            item.focusable = true;
            item.action = action;
            item.name = name;
            items.push_back(std::move(item));
        };
        if (menu == L"displayMenu:profiles")
        {
            for (const auto& profile : snapshot.display.profiles)
                addItem(L"displayApplyProfile:" + std::to_wstring(profile.id),
                    profile.name.empty() ? L"配置 " + std::to_wstring(profile.id) : profile.name, false);
        }
        else if (menu.starts_with(L"displayMenu:"))
        {
            const auto rest = menu.substr(12);
            const auto colon = rest.rfind(L':');
            const auto monitorId = colon == std::wstring::npos ? rest : rest.substr(0, colon);
            const auto field = colon == std::wstring::npos ? std::wstring{} : rest.substr(colon + 1);
            const DisplayMonitorState* monitor = nullptr;
            for (const auto& candidate : snapshot.display.monitors)
                if (candidate.id == monitorId) { monitor = &candidate; break; }
            if (monitor)
            {
                const auto addOption = [&](int value, const std::wstring& label, bool selected)
                {
                    addItem(L"displaySet:" + monitor->id + L":" + field + L":" + std::to_wstring(value),
                        label, selected);
                };
                if (field == L"inputSource")
                {
                    for (const auto& option : monitor->inputSources)
                        addOption(option.value, option.label, option.value == monitor->inputSource);
                }
                else if (field == L"colorTemperature")
                {
                    for (const auto& option : monitor->colorTemperatures)
                        addOption(option.value, option.label, option.value == monitor->colorTemperature);
                }
                else if (field == L"powerState")
                {
                    for (const auto& option : monitor->powerStates)
                        addOption(option.value, option.label, option.value == monitor->powerState);
                }
                else if (field == L"orientation")
                {
                    const wchar_t* labels[] = { L"横向", L"纵向", L"横向（翻转）", L"纵向（翻转）" };
                    for (int value = 0; value < 4; ++value)
                        addOption(value, labels[value], value == monitor->orientation);
                }
                else if (field == L"refreshRate")
                {
                    for (const int rate : monitor->refreshRates)
                        addOption(rate, std::to_wstring(rate) + L" Hz", rate == monitor->refreshRate);
                }
            }
        }
        if (items.empty())
        {
            Layout::Region item;
            item.id = 1;
            item.type = Layout::RegionType::MenuItem;
            item.enabled = false;
            item.name = L"没有可用选项";
            items.push_back(std::move(item));
        }
        OpenMenu(menu, items, MenuAnchor(*card, menu));
    }

    // A menu selection re-enters the ordinary card action path.
    void CardHost::Impl::OnCardAction(const std::wstring& action, const std::wstring& name)
    {
        UNREFERENCED_PARAMETER(name);
        if (action.rfind(L"display", 0) == 0)
        {
            OnRequest(action, L"");
            return;
        }
        if (action.rfind(L"selectDevice:", 0) == 0)
        {
            const std::wstring rest = action.substr(13);
            const auto split = rest.find(L':');
            if (split == std::wstring::npos) return;
            const std::wstring flow = rest.substr(0, split);
            const std::wstring id = rest.substr(split + 1);
            const std::wstring payload = L"{\"flow\":" + Protocol::JsonString(flow) +
                L",\"deviceId\":" + Protocol::JsonString(id) + L"}";
            client.Request(L"selectDevice", Cards::WideToUtf8(payload), L"audio");
            return;
        }
        if (action.rfind(L"selectSource:", 0) == 0)
        {
            const std::wstring id = action.substr(13);
            const std::wstring payload = L"{\"action\":\"selectSource\",\"sourceId\":" +
                Protocol::JsonString(id) + L"}";
            client.Request(L"mediaCommand", Cards::WideToUtf8(payload), L"media");
        }
    }

    void CardHost::Impl::OpenMenu(const std::wstring& menu, const std::vector<Layout::Region>& items,
        RECT anchor)
    {
        if (items.empty()) return;
        if (!popup) popup = std::make_unique<CardPopup>();
        const auto environment = BuildEnvironment();
        if (!popup->Create(instance, environment))
        {
            popup.reset();
            return;
        }
        popup->SetWheelHandler([this](POINT point, int delta) { return OnWheel(point, delta); });
        popup->SetActivation([this]
        {
            auto command = std::make_unique<Command>();
            command->kind = COMMAND_MENU_ACTIVATE;
            Post(std::move(command));
        });
        popupMenu = menu;
        popupAnchor = anchor;
        popup->Show(menu, items, anchor, Offscreen());
        ConfigureBackdrop();
    }

    void CardHost::Impl::ActivateMenu()
    {
        if (!popup || !popup->Visible()) return;
        const int index = popup->ActivateSelected();
        const auto items = popup->Items();
        const std::wstring menu = popupMenu;
        CloseMenu();
        if (index < 0 || index >= static_cast<int>(items.size())) return;
        const std::wstring& action = items[static_cast<size_t>(index)].action;
        OnCardAction(action, items[static_cast<size_t>(index)].name);
    }

    void CardHost::Impl::CloseMenu(bool animate)
    {
        if (popup) popup->Hide(animate);
        popupMenu.clear();
        ConfigureBackdrop();
    }

    bool CardHost::Impl::MenuContains(POINT point) const
    {
        return popup && popup->Contains(point);
    }

    bool CardHost::Impl::EscapeCard()
    {
        // A menu belongs to the owning card, so Escape closes the menu first and
        // only a second Escape closes the whole group.
        if (popup && popup->Visible())
        {
            CloseMenu();
            return true;
        }
        return false;
    }

    void CardHost::Impl::OnOpenSettings()
    {
        HideAll(L"settings", false);
        // Media owns the settings window; the card asks it to start WinUI on demand.
        client.Request(L"openSettings");
    }

    void CardHost::Impl::OnLayoutInvalidated()
    {
        if (!visible) { ScheduleWarmup(); return; }
        // WM_DPICHANGED can arrive synchronously inside DeferWindowPos. Finish
        // that transaction before applying a new group layout and cached bounds.
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_PLACE;
        Post(std::move(command));
    }

    void CardHost::Impl::Run(std::promise<bool> ready)
    {
        threadId = GetCurrentThreadId();
        // The card thread owns its own STA apartment. RoInitialize is idempotent
        // per apartment and this thread never initialized MFC.
        const HRESULT apartment = RoInitialize(RO_INIT_SINGLETHREADED);
        if (FAILED(apartment)) { ready.set_value(false); return; }
        // Destroy Runtime (including its dispatcher) before uninitializing COM.
        struct Apartment { ~Apartment() { RoUninitialize(); } } apartmentLifetime;
        Runtime runtime;
        if (FAILED(runtime.Initialize())) { ready.set_value(false); return; }

        WNDCLASSEXW definition{ sizeof(definition) };
        definition.lpfnWndProc = [](HWND window, UINT message, WPARAM keys, LPARAM position) -> LRESULT
        {
            auto* self = reinterpret_cast<CardHost::Impl*>(GetWindowLongPtrW(window, GWLP_USERDATA));
            if (!self) return DefWindowProcW(window, message, keys, position);
            switch (message)
            {
            case WM_CARD_PIPE_WAKE:
                self->OnPipeMessages();
                return 0;
            case WM_CARD_WHEEL:
                if (self->visible)
                {
                    const auto generation = static_cast<uint32_t>(uint64_t(keys) >> 32);
                    if (generation != self->dispatchedWheelGeneration) self->pageWheel.Reset();
                    self->dispatchedWheelGeneration = generation;
                    const auto target = reinterpret_cast<HWND>(position);
                    self->RouteWheel(target, GET_WHEEL_DELTA_WPARAM(keys));
                }
                return 0;
            case WM_CARD_POINTER:
                if (self->visible) self->OnGlobalPointer(UnpackPoint(static_cast<uint64_t>(position)), keys != 0);
                return 0;
            case WM_CARD_KEY:
                if (self->visible && !self->EscapeCard()) self->HideAll(L"escape", true);
                return 0;
            case WM_CARD_BACKDROP:
                self->backdropConfigurePending = false;
                self->ConfigureBackdrop();
                return 0;
            case WM_CARD_TASK:
                self->OnTask();
                return 0;
            case WM_SETTINGCHANGE:
            case WM_THEMECHANGED:
                self->DetectEnvironment();
                self->UpdateEnvironment(true);
                if (self->visible) self->PlaceGroup(false, false);
                else self->ScheduleWarmup();
                return 0;
            case WM_DISPLAYCHANGE:
                self->StopBackdrop(true, false, true);
                if (self->visible) self->PlaceGroup(false, false);
                else self->ScheduleWarmup();
                return 0;
            case WM_NULL:
                if (self->Offscreen() && keys == ProbeIdleTimer)
                {
                    // A synchronous query can overtake posted commands. Retry once
                    // the STA has drained them, without advancing the idle timer.
                    std::lock_guard lock(self->queueGate);
                    if (!self->queue.empty()) return 0;
                    return self->device || self->graphics.Ready() || self->compositor ? 2 : 1;
                }
                return DefWindowProcW(window, message, keys, position);
            case WM_TIMER:
                if (keys == IdleTimer)
                {
                    self->OnIdle(GetTickCount64());
                }
                else if (keys == ProbeIdleTimer && self->Offscreen())
                {
                    self->OnIdle(self->idleDeadline);
                }
                else if (keys == BackdropIdleTimer)
                {
                    // Ignore a stale queued timer after a reopen or a new hide.
                    if (self->backdropIdleDeadline && GetTickCount64() >= self->backdropIdleDeadline &&
                        !self->visible && !self->groupMoving && !self->backdrop.Running())
                        self->StopBackdrop(false, false, true);
                }
                else if (keys == DiscoveryTimer)
                {
                    const auto deadline = self->discoveryDeadline.load();
                    const auto now = GetTickCount64();
                    if (deadline && (now >= deadline || !SetTimer(window, DiscoveryTimer, static_cast<UINT>(deadline - now), nullptr)))
                        self->HideAll(L"discovery-expired", false);
                }
                else if (keys == WarmupTimer) self->WarmHiddenCards();
                else if (keys == AiUsageTimer)
                {
                    if (self->visible && self->snapshot.CanDisplay(Kind::AiUsage))
                        self->client.Request(L"getAiUsage", {}, L"aiUsage");
                    else KillTimer(window, AiUsageTimer);
                }
                return 0;
            default:
                return DefWindowProcW(window, message, keys, position);
            }
        };
        definition.hInstance = instance;
        definition.lpszClassName = L"TaskBarWidgetsCardHost";
        RegisterClassExW(&definition);

        window = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, definition.lpszClassName, L"", WS_POPUP, 0, 0, 0, 0, nullptr,
            nullptr, instance, nullptr);
        if (!window)
        {
            graphics.Release();
            ready.set_value(false);
            return;
        }
        SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));

        // The taskbar may post commands as soon as the STA has a message
        // window. Device creation stays on this STA, off the taskbar's path.
        ready.set_value(true);

        if (UsesPipe()) client.Start(window);
        DetectEnvironment();
        // The first configuration chooses the rasterizer. An earlier explicit
        // open can still initialize immediately with the current defaults.

        MSG message{};
        for (;;)
        {
            HANDLE timers[2]{};
            DWORD count = 0, groupIndex = MAXIMUM_WAIT_OBJECTS, backdropIndex = MAXIMUM_WAIT_OBJECTS;
            if (groupMoving && groupTimer) { groupIndex = count; timers[count++] = groupTimer; }
            if (backdropTimerArmed && backdropTimer) { backdropIndex = count; timers[count++] = backdropTimer; }
            const DWORD result = MsgWaitForMultipleObjectsEx(count, timers,
                INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            if (result == WAIT_FAILED) break;
            // Bound message draining so both timers progress under input, while
            // servicing input first even when a timer is continuously ready.
            bool quit = false;
            for (int dispatched = 0; dispatched < 16 && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE); ++dispatched)
            {
                if (message.message == WM_QUIT) { quit = true; break; }
                TranslateMessage(&message);
                DispatchMessageW(&message);
                if (hookThread.joinable()) PublishHookBounds();
            }
            if (quit) break;
            if (groupMoving && (result == WAIT_OBJECT_0 + groupIndex ||
                WaitForSingleObject(groupTimer, 0) == WAIT_OBJECT_0))
            {
                GroupFrame();
                if (hookThread.joinable()) PublishHookBounds();
            }
            if (backdropTimerArmed && (result == WAIT_OBJECT_0 + backdropIndex ||
                WaitForSingleObject(backdropTimer, 0) == WAIT_OBJECT_0)) BackdropTick();
        }

        // Teardown: stop producers first, then release device-bound resources.
        CancelWarmup();
        StopGroupMotion(false);
        if (groupTimer) { CloseHandle(groupTimer); groupTimer = nullptr; }
        client.Stop();
        UninstallHooks();
        ReleaseCardGraphics();
        if (backdropTimer) { CloseHandle(backdropTimer); backdropTimer = nullptr; }
        if (window)
        {
            SetWindowLongPtrW(window, GWLP_USERDATA, 0);
            DestroyWindow(window);
            window = nullptr;
        }
    }

    // ---- CardHost facade ----------------------------------------------------

    CardHost::CardHost() : impl(std::make_shared<Impl>()) {}
    CardHost::~CardHost() { Stop(); }

    bool CardHost::Start(HWND owner, HINSTANCE instance, Mode mode)
    {
        impl->mode = mode;
        return impl->Start(owner, instance);
    }

    void CardHost::Stop() { impl->Stop(); }

    void CardHost::PrepareOpen()
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_PREPARE;
        impl->Post(std::move(command));
    }

    void CardHost::Toggle(POINT anchor)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_TOGGLE;
        command->anchor = anchor;
        impl->Post(std::move(command));
    }

    void CardHost::Show(POINT anchor)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_SHOW;
        command->anchor = anchor;
        impl->Post(std::move(command));
    }

    void CardHost::Hide(const wchar_t* reason)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_HIDE;
        command->reason = reason ? reason : L"";
        impl->Post(std::move(command));
    }

    bool CardHost::Visible() const { return impl->visible && !impl->discoveryDeadline; }

    BackdropDiagnostics CardHost::BackdropStatus() const
    {
        std::lock_guard lock(impl->backdropMutex);
        return impl->backdropDiagnostics;
    }

    void CardHost::ApplyConfig(const Config& config)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_CONFIG;
        command->config = config;
        impl->Post(std::move(command));
    }

    void CardHost::PreviewMica(bool vivid, const MicaTuning& tuning, const MaterialSettings& material)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_PREVIEW;
        command->previewMica = true;
        command->previewTuning = tuning;
        command->previewMaterial = material;
        command->previewVivid = vivid;
        impl->Post(std::move(command));
    }

    void CardHost::PreviewTheme(bool darkMode, bool enabled)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_PREVIEW;
        command->setTheme = true;
        command->previewTheme = enabled;
        command->previewDark = darkMode;
        impl->Post(std::move(command));
    }

    void CardHost::ClearPreview()
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_CLEAR_PREVIEW;
        impl->Post(std::move(command));
    }

    void CardHost::Refresh()
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_PLACE;
        impl->Post(std::move(command));
    }

    void CardHost::SetOwner(HWND owner)
    {
        auto command = std::make_unique<Command>();
        command->kind = COMMAND_OWNER;
        command->owner = owner;
        impl->Post(std::move(command));
    }

    bool CardsAvailable() { return true; }
}
