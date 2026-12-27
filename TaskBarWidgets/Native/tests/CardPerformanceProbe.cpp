#include "CardPch.h"
#include "CardMaterial.h"
#include "TrafficCalendarFixture.h"
#include "CardRuntime.h"
#include "CardWindow.h"
#include "CardHost.h"
#include <psapi.h>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <locale>
#include <sstream>
#include <stdexcept>

namespace
{
    using Clock = std::chrono::steady_clock;
    using CardList = std::vector<std::unique_ptr<Cards::CardWindow>>;

    struct Services : Cards::CardHostServices
    {
        void OnRequest(const std::wstring&, const std::wstring&) override {}
        void OnHideCards(const std::wstring&) override {}
        void OnOpenSettings() override {}
        void OnLayoutInvalidated() override {}
    };

    void Require(bool condition, const char* message)
    {
        if (!condition) throw std::runtime_error(message);
    }

    double Milliseconds(Clock::time_point since)
    {
        return std::chrono::duration<double, std::milli>(Clock::now() - since).count();
    }

    void Pump(unsigned milliseconds)
    {
        const auto deadline = Clock::now() + std::chrono::milliseconds(milliseconds);
        do
        {
            MSG message{};
            while (Clock::now() < deadline && PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
            {
                if (message.message == WM_QUIT)
                {
                    PostQuitMessage(static_cast<int>(message.wParam));
                    throw std::runtime_error("Card measurement interrupted by WM_QUIT");
                }
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
            if (Clock::now() < deadline)
                MsgWaitForMultipleObjectsEx(0, nullptr, 5, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        } while (Clock::now() < deadline);
    }

    struct Sample
    {
        SIZE_T privateBytes{}, workingSet{}, privateWorkingSet{};
        double cpuMs{};
    };

    Sample ReadSample()
    {
        PROCESS_MEMORY_COUNTERS_EX2 memory{};
        memory.cb = sizeof(memory);
        Require(K32GetProcessMemoryInfo(GetCurrentProcess(),
            reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&memory), sizeof(memory)) != FALSE,
            "Read card measurement process memory");
        FILETIME created{}, exited{}, kernel{}, user{};
        Require(GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user) != FALSE,
            "Read card measurement process CPU time");
        const auto ticks = [](FILETIME time) {
            return (static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
        };
        return {memory.PrivateUsage, memory.WorkingSetSize, memory.PrivateWorkingSetSize, (ticks(kernel) + ticks(user)) / 10000.0};
    }

    void WriteSample(std::ostream& output, const Sample& sample)
    {
        output << "{\"privateBytes\":" << sample.privateBytes
            << ",\"privateWorkingSet\":" << sample.privateWorkingSet
            << ",\"workingSet\":" << sample.workingSet << ",\"cpuMs\":" << sample.cpuMs << '}';
    }

    uint64_t Paints(const CardList& cards)
    {
        uint64_t count{};
        for (const auto& card : cards) count += card->ContentPaintCount();
        return count;
    }

    // This measures HWND visibility only, including synchronous Show/Hide work.
    // It is neither animation completion nor a GPU/presentation timestamp.
    double SetVisible(CardList& cards, bool visible)
    {
        const auto started = Clock::now();
        for (auto& card : cards)
        {
            if (visible) card->Show(true);
            else card->Hide(true);
        }
        while (!std::all_of(cards.begin(), cards.end(), [visible](const auto& card) {
            return card->Visible() == visible && (IsWindowVisible(card->Handle()) != FALSE) == visible;
        }))
        {
            Require(Milliseconds(started) < 2000, "Card HWND visibility did not settle within two seconds");
            Pump(5);
        }
        return Milliseconds(started);
    }
}

static Cards::MaterialSettings ProbeMaterial()
{
    Cards::MaterialSettings material;
    wchar_t mode[32]{};
    const DWORD length = GetEnvironmentVariableW(L"TASKBARWIDGETS_PROBE_MATERIAL", mode, ARRAYSIZE(mode));
    if (length && length < ARRAYSIZE(mode)) material.Set(mode, .35);
    return material;
}

// Caller owns the STA apartment and initialized process-wide WinUiRuntime.
// Writes only outputPath, after all owned windows/graphics/dispatcher are released.
// Throws on initialization, visibility, measurement or output failure.
void MeasureCardPerformance(const wchar_t* outputPath)
{
    Require(outputPath && *outputPath, "Card measurement requires a JSON output path");
    std::ostringstream stages;
    stages.imbue(std::locale::classic());
    stages << std::fixed << std::setprecision(3);
    const auto started = Clock::now();
    const auto baseline = ReadSample();
    uint64_t totalPaints{};
    const auto material = ProbeMaterial();
    double cardPreparationMs{};
    size_t trafficDays{};
    {
        Cards::Runtime runtime;
        winrt::check_hresult(runtime.Initialize());
        Cards::Graphics graphics;
        Require(graphics.Initialize(Cards::Graphics::DriverFor(material.kind)), "Card measurement graphics initialization");
        auto compositor = winrt::Windows::UI::Composition::Compositor();
        std::wstring error;
        auto device = graphics.CreateGraphicsDevice(compositor, error);
        Require(device != nullptr, "Card measurement composition device initialization");
        Cards::CardEnvironment environment;
        environment.graphics = &graphics;
        environment.material = material;
        environment.compositor = compositor;
        environment.device = device;
        environment.dark = true;
        environment.reducedMotion = false;
        environment.highContrast = false;
        Services services;
        Cards::Snapshot snapshot;
        snapshot.media.title = L"Deterministic card measurement";
        snapshot.media.artist = L"Synthetic artist";
        snapshot.media.duration = 180;
        snapshot.media.position = 10;
        snapshot.media.canPlayPause = snapshot.media.canSeek = true;
        snapshot.media.revision = 1;
        snapshot.lyrics.current = L"A synthetic lyric line";
        snapshot.lyrics.next = L"The next synthetic lyric line";
        snapshot.lyrics.available = true;
        snapshot.lyrics.currentLineIndex = 0;
        snapshot.lyrics.wordScan = 0.2;
        snapshot.lyrics.revision = 1;
        snapshot.weather.hasData = true;
        snapshot.weather.city = L"Fixture city";
        snapshot.weather.temperature = L"23";
        snapshot.weather.conditionKind = L"clear";
        snapshot.traffic = Cards::Tests::TrafficCalendar();
        snapshot.traffic.revision = 1;
        CardList cards;
        // Keep every HWND above and left of the entire virtual desktop.
        const LONG x = GetSystemMetrics(SM_XVIRTUALSCREEN) - 4096;
        const LONG y = GetSystemMetrics(SM_YVIRTUALSCREEN) - 4096;
        const auto preparationStarted = Clock::now();
        for (auto kind : {Cards::Kind::Weather, Cards::Kind::Traffic, Cards::Kind::Device, Cards::Kind::Media})
        {
            auto card = std::make_unique<Cards::CardWindow>(kind, services);
            Require(card->Create(environment, GetModuleHandleW(nullptr)), "Create offscreen measurement card");
            card->SetSnapshot(snapshot);
            const LONG width = static_cast<LONG>(Cards::Layout::WidthDip(kind));
            const LONG height = static_cast<LONG>(Cards::Layout::DefaultHeightDip(kind));
            card->Place(RECT{x, y, x + width, y + height}, 1.0f);
            card->Paint();
            Require(!IsWindowVisible(card->Handle()), "Measurement card must begin hidden");
            cards.push_back(std::move(card));
        }
        cardPreparationMs = Milliseconds(preparationStarted);
        for (const auto& card : cards)
        {
            if (card->CardKind() != Cards::Kind::Traffic) continue;
            const auto& regions = card->Regions().All();
            trafficDays = std::count_if(regions.begin(), regions.end(),
                [](const auto& region) { return region.type == Cards::Layout::RegionType::Cell; });
            Require(card->Regions().Find(Cards::Layout::TrafficPrevious) != nullptr,
                "Card measurement requires the current scrollable traffic calendar");
        }
        Require(trafficDays == Cards::Layout::TrafficWeeks * 7, "Expected a full calendar in the card measurement");
        bool first = true;
        const auto stage = [&](const char* name, auto action) {
            const auto before = ReadSample();
            const auto paints = Paints(cards);
            const auto stageStarted = Clock::now();
            const double visibilityMs = action();
            Pump(2000);
            const auto after = ReadSample();
            if (!first) stages << ',';
            first = false;
            stages << "{\"name\":\"" << name << "\",\"elapsedMs\":" << Milliseconds(stageStarted)
                << ",\"hwndVisibilitySettlementMs\":" << visibilityMs << ",\"baseline\":";
            WriteSample(stages, before);
            stages << ",\"final\":";
            WriteSample(stages, after);
            stages << ",\"cpuDeltaMs\":" << after.cpuMs - before.cpuMs
                << ",\"privateBytesDelta\":" << static_cast<int64_t>(after.privateBytes) - static_cast<int64_t>(before.privateBytes)
                << ",\"workingSetDelta\":" << static_cast<int64_t>(after.workingSet) - static_cast<int64_t>(before.workingSet)
                << ",\"contentPaintCount\":" << Paints(cards)
                << ",\"contentPaintDelta\":" << Paints(cards) - paints << '}';
        };
        stage("hidden", [&] { return SetVisible(cards, false); });
        stage("visibleStatic", [&] { return SetVisible(cards, true); });
        stage("mediaPlaying", [&] {
            snapshot.media.isPlaying = snapshot.lyrics.isPlaying = true;
            ++snapshot.media.revision; ++snapshot.lyrics.revision;
            cards.back()->SetSnapshot(snapshot);
            return SetVisible(cards, true);
        });
        stage("rapidToggles", [&] {
            snapshot.media.isPlaying = snapshot.lyrics.isPlaying = false;
            ++snapshot.media.revision; ++snapshot.lyrics.revision;
            cards.back()->SetSnapshot(snapshot);
            for (int i = 0; i < 19; ++i)
            {
                for (auto& card : cards) { if (i % 2) card->Show(true); else card->Hide(true); }
                Pump(80);
            }
            // The twentieth request shows the cards; preceding requests intentionally interrupt.
            return SetVisible(cards, true);
        });
        stage("hiddenAfterToggles", [&] { return SetVisible(cards, false); });
        totalPaints = Paints(cards);
    }
    Pump(2000);
    const auto final = ReadSample();
    const double elapsed = Milliseconds(started);
    std::ofstream output(std::filesystem::path(outputPath), std::ios::binary | std::ios::trunc);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output.imbue(std::locale::classic());
    output << std::fixed << std::setprecision(3)
        << "{\"schemaVersion\":1,\"sequence\":\"cards-v1\",\"offscreen\":true,"
        << "\"timingScope\":\"HWND visibility only; not animation completion or presented frames\","
        << "\"dwellMs\":2000,\"toggleCount\":20,\"toggleIntervalMs\":80,"
        << "\"scale\":1,\"dark\":true,\"reducedMotion\":false,\"highContrast\":false,"
        << "\"material\":\"" << Cards::WideToUtf8(Cards::IdOf(material.kind)) << "\","
        << "\"trafficDays\":" << trafficDays << ','
        << "\"cardPreparationMs\":" << cardPreparationMs << ','
        << "\"elapsedMs\":" << elapsed << ",\"baseline\":";
    WriteSample(output, baseline);
    output << ",\"final\":";
    WriteSample(output, final);
    output << ",\"cpuDeltaMs\":" << final.cpuMs - baseline.cpuMs
        << ",\"privateBytesDelta\":" << static_cast<int64_t>(final.privateBytes) - static_cast<int64_t>(baseline.privateBytes)
        << ",\"workingSetDelta\":" << static_cast<int64_t>(final.workingSet) - static_cast<int64_t>(baseline.workingSet)
        << ",\"contentPaintCount\":" << totalPaints << ",\"stages\":[" << stages.str() << "]}\n";
    output.close();
}

std::vector<HWND> ProbeWindows(const wchar_t* className);

// Exercise the same STA, layout, HWNDs and timers as the taskbar, with no
// backend, hooks, live capture or foreground activation. Never infer displayed
// frame rate from these offscreen window position timestamps.
void MeasureCardHost(const wchar_t* outputPath, bool resident, bool naturalExpiry)
{
    const auto before = ReadSample();
    Cards::CardHost host;
    const auto started = Clock::now();
    Require(host.Start(nullptr, GetModuleHandleW(nullptr), Cards::CardHost::Mode::Offscreen), "Start isolated card host");
    const double startMs = Milliseconds(started);
    const auto ready = ReadSample();
    const auto hosts = ProbeWindows(L"TaskBarWidgetsCardHost");
    Require(hosts.size() == 1, "Expected one isolated card host");
    const auto tid = GetWindowThreadProcessId(hosts.front(), nullptr);
    const auto windows = [tid] {
        std::vector<HWND> found;
        EnumThreadWindows(tid, [](HWND window, LPARAM data) -> BOOL {
            wchar_t name[80]{};
            GetClassNameW(window, name, ARRAYSIZE(name));
            if (wcscmp(name, L"TaskBarWidgetsCardWindow") == 0)
                reinterpret_cast<std::vector<HWND>*>(data)->push_back(window);
            return TRUE;
        }, reinterpret_cast<LPARAM>(&found));
        return found;
    };
    Cards::Config config;
    config.material = ProbeMaterial();
    config.resourceMode = resident ? L"Resident" : L"OnDemand";
    for (auto& [id, enabled] : config.enabled) enabled = true;
    config.SetAnimation(150, 120);
    host.ApplyConfig(config);
    Pump(1500);
    const auto preloaded = ReadSample();
    auto cards = windows();
    Require(cards.size() == 4 && !host.Visible(), "Expected four preloaded cards");
    const POINT anchor{ GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN) };
    std::ofstream output(std::filesystem::path(outputPath), std::ios::binary | std::ios::trunc);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output.imbue(std::locale::classic());
    output << std::fixed << std::setprecision(3)
        << "{\"schemaVersion\":1,\"sequence\":\"host-v1\",\"offscreen\":true,\"mode\":\""
        << (resident ? "Resident" : "OnDemand") << "\",\"material\":\"" << Cards::WideToUtf8(Cards::IdOf(config.material.kind))
        << "\",\"naturalIdle\":" << (naturalExpiry ? "true" : "false")
        << ",\"targetFps\":120,\"speedPercent\":150,\"startMs\":" << startMs << ",\"before\":";
    WriteSample(output, before);
    output << ",\"ready\":"; WriteSample(output, ready);
    output << ",\"preloaded\":"; WriteSample(output, preloaded);
    winrt::handle timer{CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS)};
    Require(static_cast<bool>(timer), "Create profile sampling timer");
    const auto sampleDelay = [&] {
        LARGE_INTEGER due{};
        due.QuadPart = -4000; // 0.4 ms without changing system timer resolution.
        Require(SetWaitableTimer(timer.get(), &due, 0, nullptr, nullptr, FALSE) &&
            WaitForSingleObject(timer.get(), 1000) == WAIT_OBJECT_0, "Wait for sample");
    };
    const auto open = [&] {
        const auto click = Clock::now();
        host.Toggle(anchor);
        for (;;)
        {
            if (cards.size() != 4) cards = windows();
            if (cards.size() == 4 && std::all_of(cards.begin(), cards.end(), IsWindowVisible)) break;
            Require(Milliseconds(click) < 5000, "Opening the card group timed out");
            sampleDelay();
        }
        const double visibleMs = Milliseconds(click);
        double lastMove = 0, firstMove = 0;
        RECT previous{};
        Require(GetWindowRect(cards.front(), &previous), "Read initial bounds");
        std::vector<double> intervals;
        while (Milliseconds(click) < visibleMs + 350)
        {
            sampleDelay();
            RECT current{};
            Require(GetWindowRect(cards.front(), &current), "Read card position");
            if (current.top == previous.top) continue;
            const double now = Milliseconds(click);
            if (lastMove > 0) intervals.push_back(now - lastMove);
            else firstMove = now;
            lastMove = now;
            previous = current;
        }
        output << "{\"allVisibleMs\":" << visibleMs << ",\"firstMoveMs\":" << firstMove
            << ",\"lastMoveMs\":" << lastMove << ",\"positionIntervalsMs\":[";
        for (size_t i = 0; i < intervals.size(); ++i) output << (i ? "," : "") << intervals[i];
        output << "]}";
    };
    const auto hide = [&] {
        host.Toggle(anchor);
        const auto since = Clock::now();
        do
        {
            Require(Milliseconds(since) < 5000, "Hiding the card group timed out");
            Pump(5);
        } while (host.Visible() || std::any_of(cards.begin(), cards.end(), IsWindowVisible));
    };
    output << ",\"opens\":[";
    for (int i = 0; i < 10; ++i)
    {
        if (i) output << ',';
        open();
        hide();
    }
    output << "],\"hiddenAfterToggle\":";
    const auto hidden = Clock::now();
    Pump(1500);
    WriteSample(output, ReadSample());
    output.flush();
    if (naturalExpiry)
    {
        // A newer settings revision is not an interaction. It must not
        // restart the ten-minute countdown while the card group is hidden.
        while (Milliseconds(hidden) < 300000) Pump(500);
        Require(windows().size() == 4, "Cards retired before the midpoint");
        config.revision = 2;
        host.ApplyConfig(config);
        while (Milliseconds(hidden) < 610000 && (resident || !windows().empty())) Pump(500);
        Require(Milliseconds(hidden) >= 599000, "Cards released before the configured idle timeout");
    }
    else
    {
        Require(PostMessageW(hosts.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0), "Dispatch idle timer");
    }
    Pump(1500);
    const auto afterIdle = ReadSample();
    output << ",\"hiddenWaitMs\":" << Milliseconds(hidden) << ",\"afterIdle\":";
    WriteSample(output, afterIdle);
    cards = windows();
    Require(cards.size() == (resident ? 4u : 0u), "Resource mode did not retain/release hidden cards");
    output << ",\"idleWindowCount\":" << cards.size() << ",\"reopen\":";
    open();
    hide();
    if (!resident && !naturalExpiry)
    {
        // Keep the original unassisted reopen above. These are separate input
        // scenarios measured from release after a known synthetic press delay.
        output << ",\"presses\":[";
        for (const int delay : {80, 250})
        {
            Require(PostMessageW(hosts.front(), WM_TIMER, Cards::CardHost::ProbeIdleTimer, 0), "Dispatch press test expiry");
            const auto retiring = Clock::now();
            do
            {
                Pump(10);
                cards = windows();
                Require(Milliseconds(retiring) < 5000, "Retiring press fixture timed out");
            } while (!cards.empty());
            Pump(250);
            const auto pressed = Clock::now();
            host.PrepareOpen();
            while (Milliseconds(pressed) < delay) sampleDelay();
            Require(!host.Visible(), "Unconfirmed press showed the group");
            if (delay != 80) output << ',';
            output << "{\"pressMs\":" << Milliseconds(pressed) << ",\"release\":";
            open();
            hide();
            output << '}';
        }
        output << ']';
    }
    host.Stop();
    Pump(1000);
    output << ",\"stopped\":";
    WriteSample(output, ReadSample());
    output << "}\n";
    output.close();
}

// Synthetic scene on the card STA. No HWND, screen capture, or application settings.
// Measure CPU submission and driver allocations, not presentation time or display FPS.
void MeasureCalendarLenses(const wchar_t* outputPath)
{
    using namespace Cards;
    Runtime runtime;
    winrt::check_hresult(runtime.Initialize());
    Graphics graphics;
    auto compositor = winrt::Windows::UI::Composition::Compositor();
    std::wstring error;
    auto device = graphics.CreateGraphicsDevice(compositor, error);
    Require(device != nullptr, "Glass probe device");
    std::ofstream output(std::filesystem::path(outputPath), std::ios::binary | std::ios::trunc);
    output.exceptions(std::ios::failbit | std::ios::badbit);
    output.imbue(std::locale::classic());
    output << std::fixed << std::setprecision(4)
        << "{\"schemaVersion\":1,\"sequence\":\"calendar-lens-v1\",\"offscreen\":true,\"samples\":[";
    bool first = true;
    for (const float scale : {1.f, 1.5f, 2.f})
    for (const int weeks : {Layout::TrafficWeeks, 12})
    {
        const UINT width = static_cast<UINT>(384 * scale), height = static_cast<UINT>(400 * scale);
        std::vector<uint32_t> pixels(width * height);
        for (UINT i = 0; i < pixels.size(); ++i)
            pixels[i] = 0xff000000u | ((i * 16777619u) & 0xffffffu);
        Microsoft::WRL::ComPtr<ID2D1Bitmap1> source;
        winrt::check_hresult(graphics.ResourceContext()->CreateBitmap(D2D1::SizeU(width, height),
            pixels.data(), width * 4, D2D1::BitmapProperties1(D2D1_BITMAP_OPTIONS_NONE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED)), &source));
        std::vector<GlassControl> cells(weeks * 7);
        const float size = weeks == 12 ? 21.f : 19.f;
        for (int i = 0; i < static_cast<int>(cells.size()); ++i)
        {
            auto& cell = cells[i];
            cell.kind = GlassControl::Kind::Cell;
            cell.id = 800 + i;
            const float x = 40 + i / 7 * (size + 4), y = 76 + i % 7 * (size + 4);
            cell.bounds = {x, y, x + size, y + size};
            cell.radius = 4.f;
        }
        GlassControls lenses;
        const auto start = Clock::now();
        lenses.Update(graphics, compositor, device, cells, scale, true, false);
        const auto render = [&](uint64_t revision) {
            const auto begin = Clock::now();
            Require(lenses.RenderBackdrop(graphics, compositor, device, source.Get(), revision), "Render calendar lenses");
            return Milliseconds(begin);
        };
        render(1);
        const auto preparedMs = Milliseconds(start);
        // Also time an unchanged scene, as when the producer has no new frame.
        // Batch short calls to avoid charging the clock query to each tick.
        constexpr int staticPolls = 50000;
        const auto steady = Clock::now();
        const auto initialDraws = GlassRenderStats().controlCount;
        for (int i = 0; i < staticPolls; ++i)
            Require(lenses.RenderBackdrop(graphics, compositor, device, source.Get(), 1), "reuse unchanged scene");
        const auto staticPollNs = Milliseconds(steady) * 1e6 / staticPolls;
        Require(GlassRenderStats().controlCount == initialDraws && !GlassRenderStats().lastControlRefresh,
            "unchanged scene unexpectedly refreshed a lens");
        if (!first) output << ',';
        first = false;
        output << "{\"scale\":" << scale << ",\"cells\":" << cells.size()
            << ",\"prepareMs\":" << preparedMs << ",\"staticPollNs\":" << staticPollNs;
        Pump(64);
        const Sample before = ReadSample();
        output << ",\"localVideoBytes\":" << graphics.LocalVideoMemoryUsage() << ",\"before\":";
        WriteSample(output, before);
        output << ",\"submitMs\":[";
        const auto prior = GlassRenderStats().controlCount;
        constexpr int frames = 32;
        for (int i = 0; i < frames; ++i)
        {
            // Give both renderers enough time to submit the next full refresh.
            if (i) { Pump(38); output << ','; }
            output << render(2 + i);
            Require(GlassRenderStats().lastControlRefresh > 0, "Missing calendar refresh");
        }
        const auto after = ReadSample();
        output << "],\"draws\":" << GlassRenderStats().controlCount - prior
            << ",\"cpuMs\":" << after.cpuMs - before.cpuMs << ",\"after\":";
        WriteSample(output, after);
        output << '}';
        lenses.Release();
        graphics.TrimResources();
    }
    output << "]}\n";
    output.close();
}
