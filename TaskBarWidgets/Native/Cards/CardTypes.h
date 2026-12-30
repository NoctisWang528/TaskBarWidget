#pragma once
// Native quick-card data model shared by the card STA thread, the pipe client
// and the painters. Every structure here is an immutable-once-published value:
// the UI thread replaces a whole field and never mutates state another thread
// still holds.

#include <algorithm>
#include <cstdint>
#include <map>
#include <optional>
#include <string>
#include <vector>

namespace Cards
{
    enum class Kind
    {
        Weather = 0,
        Traffic = 1,
        Device = 2,
        Media = 3,
        Update = 4,
        PeripheralBattery = 5,
        AiUsage = 6,
        Display = 7,
    };

    inline constexpr Kind AllKinds[]{ Kind::Weather, Kind::Traffic, Kind::Device, Kind::Media,
        Kind::Update, Kind::PeripheralBattery, Kind::AiUsage, Kind::Display };

    const wchar_t* IdOf(Kind kind);
    bool KindFromId(const std::wstring& id, Kind& kind);

    enum class MaterialKind { Mica, LiquidGlass, Solid };
    MaterialKind MaterialFromId(const std::wstring& id);
    const wchar_t* IdOf(MaterialKind kind);

    struct MaterialSettings
    {
        MaterialKind kind{ MaterialKind::Mica };
        double glassBlur{ 0.35 };
        static constexpr double DefaultStrength = .70, DefaultOpacity = 1.;
        double glassStrength{ DefaultStrength };
        double glassOpacity{ DefaultOpacity };
        void Set(const std::wstring& id, double blur, double strength = DefaultStrength, double opacity = DefaultOpacity);
    };

    struct MicaTuning
    {
        bool vivid{ true };
        double tint{ 0.10 };
        double luminosity{ 0.85 };
        double darkTint{ 0.15 };
        double darkLuminosity{ 0.90 };
        double TintFor(bool dark) const { return dark ? darkTint : tint; }
        double LuminosityFor(bool dark) const { return dark ? darkLuminosity : luminosity; }
    };

    // Persisted quick-card configuration. Layout, visibility and the Mica
    // parameters all come from here; none of it is re-derived natively.
    struct Config
    {
        std::vector<std::wstring> order{ L"weather", L"traffic", L"device", L"media", L"peripheralBattery", L"aiUsage", L"display" };
        std::map<std::wstring, int> columns{ { L"weather", 0 }, { L"traffic", 1 }, { L"device", 0 }, { L"media", 1 }, { L"peripheralBattery", 0 }, { L"aiUsage", 1 }, { L"display", 0 } };
        std::map<std::wstring, bool> enabled{ { L"weather", false }, { L"traffic", true }, { L"device", true }, { L"media", true }, { L"peripheralBattery", true }, { L"aiUsage", true }, { L"display", true } };
        std::wstring resourceMode{ L"Resident" };
        int animationSpeedPercent{150};
        int animationFps{0}; // 0 follows the monitor refresh rate.
        std::wstring font{ L"Microsoft YaHei UI" };
        MicaTuning mica{};
        MaterialSettings material{};
        long long revision{ 0 };

        bool IsEnabled(Kind kind) const;
        int ColumnFor(Kind kind) const;
        bool OnDemand() const;
        void SetAnimation(double speedPercent, double fps);
    };

    struct MediaSource
    {
        std::wstring id;
        std::wstring label;
        std::wstring iconDataUrl;
    };

    struct MediaState
    {
        std::wstring title;
        std::wstring artist;
        std::wstring source;
        std::wstring selectedSourceId;
        std::wstring coverDataUrl;
        std::wstring coverKey;
        double position{ 0 };
        double duration{ 0 };
        bool isPlaying{ false };
        bool canPrevious{ false };
        bool canNext{ false };
        bool canPlayPause{ false };
        bool canSeek{ false };
        std::vector<MediaSource> sources;
        long long revision{ -1 };
    };

    struct AudioEndpoint
    {
        std::wstring id;
        std::wstring name;
        bool isDefault{ false };
        bool isCommunications{ false };
        bool isMuted{ false };
        bool canControl{ true };
        double volume{ 0 };
    };

    struct AudioState
    {
        std::vector<AudioEndpoint> outputs;
        std::vector<AudioEndpoint> inputs;
        std::wstring message;
        long long revision{ -1 };

        // Rendering, keyboard input and commands must resolve the very same
        // endpoint, including the legacy fallback when no default is marked.
        static const AudioEndpoint* ActiveEndpoint(const std::vector<AudioEndpoint>& devices)
        {
            for (const auto& device : devices) if (device.isDefault) return &device;
            return devices.empty() ? nullptr : &devices.front();
        }
    };

    struct LyricLine
    {
        std::wstring text;
        std::wstring translation;
        double scan{ 0 };
    };

    // Structured card lyrics frame, renderVersion 2. The front-end only lays out
    // and animates what this carries; it never queries lyrics itself.
    struct LyricsState
    {
        long long revision{ -1 };
        std::wstring trackId;
        bool available{ false };
        bool isPlaying{ false };
        bool isPureMusic{ false };
        bool translationMode{ false };
        bool animateTransition{ true };
        int currentLineIndex{ -1 };
        double progress{ 0 };
        double wordScan{ -1 };
        std::wstring scene;
        std::wstring current;
        std::wstring next;
        std::wstring currentTranslation;
        std::wstring nextTranslation;
        std::wstring fontFamily;
        double fontSize{ 13 };
        int fontWeight{ 600 };
        bool fontItalic{ false };
        bool fontUnderline{ false };
        bool fontStrikeOut{ false };
        std::wstring textShadow;
        std::wstring textAlignment;
        double layoutScalePercent{ 100 };
    };

    struct TrafficDay
    {
        bool operator==(const TrafficDay&) const = default;
        int week{ 0 };
        int weekday{ 0 };
        std::wstring date;
        bool isFuture{ false };
        bool known{ false };
        bool isToday{ false };
        double totalKiB{ 0 };
        int level{ -1 };
        std::optional<double> uploadKiB; // Absent for mixed history and older peers.
        std::wstring Breakdown() const;
    };

    struct TrafficState
    {
        std::wstring today;
        std::wstring scopeLabel;
        std::vector<TrafficDay> days;
        int weeks{ 12 }; // Payloads before scroll support had twelve columns.
        int weeksBack{};
        int maxWeeksBack{};
        double peakKiB{ 0 };
        long long revision{ -1 };
        bool available{ false };

        int CellId(const TrafficDay& day) const;
        const TrafficDay* Selected() const;
        bool IsVisibleSelection(const TrafficDay* day) const;
        std::wstring SelectedUsage() const;
        void Select(const std::wstring& date);
        void FollowToday() { selection.reset(); }
        void RefreshSelection();

    private:
        // Keep the last reading for the chosen date even outside the viewport.
        std::optional<TrafficDay> selection;
    };

    struct WeatherAlert
    {
        std::wstring type;
        std::wstring publishedAt;
        std::wstring typeName;
        std::wstring level;
        std::wstring title;
        std::wstring text;
        std::wstring severity;
    };

    struct WeatherForecastDay
    {
        std::wstring min;
        std::wstring max;
        std::wstring dayKind;
        std::wstring nightKind;
        std::wstring weatherDay;
        std::wstring weatherNight;
        std::wstring date;
        std::wstring sunrise;
        std::wstring sunset;
        std::wstring uvIndex;
        std::wstring precipitation;
        std::wstring precipProbability;
    };

    struct WeatherHour
    {
        std::wstring time;
        std::wstring temperature;
        std::wstring conditionKind;
        std::wstring precipitation;
        std::wstring precipProbability;
    };

    struct WeatherState
    {
        std::wstring provider;
        std::wstring city;
        std::wstring cityId;
        std::wstring region;
        std::wstring lastSuccessCity;
        std::wstring lastSuccessCityId;
        std::wstring lastAttempt;
        std::wstring lastSuccess;
        std::wstring state;
        std::wstring message;
        std::wstring temperature;
        std::wstring feelsLike;
        std::wstring weather;
        std::wstring conditionKind;
        std::wstring humidity;
        std::wstring wind;
        std::wstring windScale;
        std::wstring windSpeed;
        std::wstring observedAt;
        std::wstring precipitation;
        std::wstring precipProbability;
        std::wstring uvIndex;
        std::wstring sunrise;
        std::wstring sunset;
        std::wstring hourlyError;
        std::wstring airQuality;
        std::wstring airLevel;
        std::wstring airCategory;
        std::wstring airIndexCode;
        std::wstring airIndexName;
        std::wstring airPublishedAt;
        std::wstring airError;
        std::wstring airAttribution;
        std::wstring pm25;
        std::wstring pm10;
        std::wstring pm25Unit;
        std::wstring pm10Unit;
        std::wstring alertsError;
        std::wstring alertsAttribution;
        bool stale{ false };
        bool updating{ false };
        bool hasData{ false };
        bool forecastView{ false };
        int forecastOffset{ 0 };
        int PageSize() const { return forecastView ? 5 : 6; }
        int PageItemCount() const { return forecastView ? static_cast<int>(forecast.size()) :
            (std::min)(24, static_cast<int>(hourly.size())); }
        int ClampOffset(int offset) const
        {
            const int last = PageItemCount() ? (PageItemCount() - 1) / PageSize() * PageSize() : 0;
            return std::clamp(offset / PageSize() * PageSize(), 0, last);
        }
        std::vector<WeatherHour> hourly;
        std::vector<WeatherForecastDay> forecast;
        std::vector<WeatherAlert> alerts;
        long long revision{ -1 };
    };

    struct PeripheralBatteryReading
    {
        std::wstring role;
        std::optional<int> percentage;
        std::wstring levelText;
        bool estimated{ false };
        std::optional<bool> charging;
        bool operator==(const PeripheralBatteryReading&) const = default;
    };

    struct PeripheralDevice
    {
        std::wstring id, name, kind, connection, state, updatedAt, source, compatibility;
        std::vector<PeripheralBatteryReading> batteries;
        bool stale{ false }, showInCard{ false }, canRead{ false };
        std::wstring brand; // Optional provider identity; empty in older snapshots.
        bool isHistory{ false };
        bool Eligible(bool hideDisconnected) const;
    };

    struct PeripheralBatteryState
    {
        long long revision{ -1 };
        std::wstring mode{ L"compact" }, error;
        bool hideDisconnected{ false }, refreshing{ false };
        std::vector<PeripheralDevice> devices;
        std::map<std::wstring, std::wstring> aliases; // Validated, flattened provenance from Media.
        std::vector<const PeripheralDevice*> Selected() const;
        int PageSize() const { return mode == L"detailed" ? 4 : 3; }
        int PageCount() const;
        int ClampPage(int page) const;
        bool Visible() const;
        bool SameAppearance(const PeripheralBatteryState& other, int page = 0) const;
    };

    struct AiQuota
    {
        std::wstring id, label;
        double usedPercent{ 0 };
        int windowMinutes{ 0 };
        std::optional<long long> resetsAt;
    };
    bool IsAiProviderId(const std::wstring& id);
    bool IsAiApiProviderId(const std::wstring& id);
    std::wstring AiServiceId(const std::wstring& providerId);
    struct AiProvider
    {
        std::wstring id, name, mode, serviceId;
    };
    struct AiBalance
    {
        std::wstring currency, available, label;
    };
    struct AiUsageState
    {
        long long revision{ -1 };
        std::wstring providerId, providerName, status{ L"idle" }, error, updatedAt;
        std::vector<AiQuota> quotas;
        std::vector<AiProvider> providers;
        std::vector<AiBalance> balances;
        bool showApi{ false };
        std::map<std::wstring, bool> enabledServices;
        bool activityUtc{ false };
        std::wstring sourceLabel, historyNote, quotaNote, activityUnit{ L"tokens" };
        std::vector<const AiProvider*> VisibleProviders() const;
        bool ProviderVisible(const std::wstring& id) const;
        bool Visible() const;
        std::wstring AdjacentProviderId(int direction) const;
        std::map<std::wstring, long long> days;
        std::optional<long long> lifetimeTokens, peakDailyTokens;
    };

    struct UpdateState
    {
        long long revision{ -1 };
        std::wstring phase;
        std::wstring currentVersion;
        std::wstring latestVersion;
        std::wstring message;
        std::wstring error;
        std::int64_t bytesDownloaded{ 0 };
        std::int64_t totalBytes{ 0 };
        bool canDownload{ false };
        bool canInstall{ false };
        bool Visible() const;
        int ProgressPercent() const;
    };

    struct DisplayOption
    {
        int value{ 0 };
        std::wstring label;
    };

    struct DisplayState;

    struct DisplayMonitorState
    {
        std::wstring id;
        int number{ 0 };
        std::wstring name;
        std::wstring communication;
        bool supportsBrightness{ false }, supportsContrast{ false }, supportsVolume{ false };
        bool supportsInputSource{ false }, supportsRotation{ false }, supportsRefreshRate{ false };
        bool supportsColorTemperature{ false }, supportsPowerState{ false };
        bool showBrightness{ false }, showContrast{ false }, showVolume{ false };
        bool showInputSource{ false }, showRotation{ false }, showRefreshRate{ false };
        bool showColorTemperature{ false }, showPowerState{ false };
        int brightness{ 0 }, contrast{ 0 }, volume{ 0 };
        bool hasBrightness{ false }, hasContrast{ false }, hasVolume{ false };
        int inputSource{ 0 };
        std::wstring inputSourceLabel;
        std::vector<DisplayOption> inputSources;
        int colorTemperature{ 0 };
        std::wstring colorTemperatureLabel;
        std::vector<DisplayOption> colorTemperatures;
        int powerState{ 0 };
        std::wstring powerStateLabel;
        std::vector<DisplayOption> powerStates;
        int orientation{ 0 };
        int refreshRate{ -1 };
        std::vector<int> refreshRates;
        bool excludedFromSync{ false };
        bool brightnessLinked{ false };
        bool sharesDisplaySource{ false };
        bool IsLinkedTarget(const DisplayState& state) const;
    };

    struct DisplayProfileSummary
    {
        int id{ 0 };
        std::wstring name;
    };

    struct DisplayState
    {
        long long revision{ -1 };
        std::wstring status;
        bool refreshing{ false };
        bool linked{ false };
        bool linkedAvailable{ false };
        int linkedBrightness{ 0 };
        int linkedCount{ 0 };
        int excludedCount{ 0 };
        bool showProfileSwitcher{ true };
        bool showIdentify{ true };
        std::vector<DisplayProfileSummary> profiles;
        std::vector<DisplayMonitorState> monitors;
    };

    // Whole replaceable snapshot: new lyrics can never evict audio state because
    // every part carries its own revision.
    struct Snapshot
    {
        Config config;
        MediaState media;
        AudioState audio;
        LyricsState lyrics;
        TrafficState traffic;
        WeatherState weather;
        UpdateState update;
        PeripheralBatteryState peripheralBattery;
        AiUsageState aiUsage;
        DisplayState display;
        std::wstring statusText;
        int toolWindowTheme{ 0 }; // AppSettings: System=0, Light=1, Dark=2.
        bool connected{ false };

        bool CanDisplay(Kind kind) const;
    };

    enum class RequestKind
    {
        GetAudio,
        SelectDevice,
        SetVolume,
        SetMute,
        MediaCommand,
        GetTrafficHistory,
        GetWeatherStatus,
        OpenUpdateConfirm,
        OpenSettings,
        SubscribeLyrics,
    };
}
