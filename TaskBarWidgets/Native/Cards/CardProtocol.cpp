#include "CardPch.h"
#include "CardProtocol.h"
#include "CardHost.h"
#include "CardText.h"
#include "../Ipc/NativeMediaJson.h"
#include "../Ipc/PeripheralAliasesJson.h"
#include "../Ipc/PeripheralPresentation.h"

#include <winrt/Windows.Data.Json.h>

using namespace winrt::Windows::Data::Json;

namespace Cards::Protocol
{
    namespace
    {
        std::wstring Text(const JsonObject& object, const wchar_t* key, const std::wstring& fallback = L"")
        {
            if (!object) return fallback;
            if (!object.HasKey(key)) return fallback;
            try { return object.GetNamedString(key).c_str(); }
            catch (...) { return fallback; }
        }

        double Number(const JsonObject& object, const wchar_t* key, double fallback = 0)
        {
            if (!object || !object.HasKey(key)) return fallback;
            try
            {
                const double value = object.GetNamedNumber(key);
                return std::isfinite(value) ? value : fallback;
            }
            catch (...) { return fallback; }
        }

        int Integer(const JsonObject& object, const wchar_t* key, int fallback = 0)
        {
            const double value = Number(object, key, static_cast<double>(fallback));
            return static_cast<int>(value);
        }

        bool Boolean(const JsonObject& object, const wchar_t* key, bool fallback = false)
        {
            if (!object || !object.HasKey(key)) return fallback;
            try { return object.GetNamedBoolean(key); }
            catch (...) { return fallback; }
        }

        JsonObject Object(const JsonObject& parent, const wchar_t* key)
        {
            if (!parent || !parent.HasKey(key)) return nullptr;
            try
            {
                const auto value = parent.GetNamedValue(key);
                return value.ValueType() == JsonValueType::Object ? value.GetObject() : nullptr;
            }
            catch (...) { return nullptr; }
        }

        JsonArray Array(const JsonObject& parent, const wchar_t* key)
        {
            if (!parent || !parent.HasKey(key)) return nullptr;
            try
            {
                const auto value = parent.GetNamedValue(key);
                return value.ValueType() == JsonValueType::Array ? value.GetArray() : nullptr;
            }
            catch (...) { return nullptr; }
        }

        std::vector<std::wstring> Strings(const JsonObject& parent, const wchar_t* key)
        {
            std::vector<std::wstring> result;
            const auto array = Array(parent, key);
            if (!array) return result;
            for (const auto& entry : array)
            {
                if (entry.ValueType() != JsonValueType::String) continue;
                try { result.push_back(entry.GetString().c_str()); }
                catch (...) { }
            }
            return result;
        }

        std::vector<DisplayOption> Options(const JsonObject& parent, const wchar_t* key)
        {
            std::vector<DisplayOption> result;
            const auto array = Array(parent, key);
            if (!array) return result;
            for (const auto& entry : array)
            {
                if (entry.ValueType() != JsonValueType::Object) continue;
                const auto item = entry.GetObject();
                DisplayOption option;
                option.value = Integer(item, L"value");
                option.label = Text(item, L"label");
                result.push_back(std::move(option));
            }
            return result;
        }

        bool MicaTuningFrom(const JsonObject& parent, MicaTuning& tuning)
        {
            const auto mica = Object(parent, L"mica");
            if (!mica) return false;
            tuning.vivid = Boolean(mica, L"vivid", tuning.vivid);
            tuning.tint = Number(mica, L"tintOpacity", tuning.tint);
            tuning.luminosity = Number(mica, L"luminosityOpacity", tuning.luminosity);
            tuning.darkTint = Number(mica, L"darkTintOpacity", tuning.darkTint);
            tuning.darkLuminosity = Number(mica, L"darkLuminosityOpacity", tuning.darkLuminosity);
            const auto clamp = [](double value) { return std::isfinite(value) ? std::clamp(value, 0.0, 1.0) : 0.0; };
            tuning.tint = clamp(tuning.tint);
            tuning.luminosity = clamp(tuning.luminosity);
            tuning.darkTint = clamp(tuning.darkTint);
            tuning.darkLuminosity = clamp(tuning.darkLuminosity);
            return true;
        }

        bool ConfigFrom(const JsonObject& quickCards, Config& config)
        {
            if (!quickCards) return false;
            const auto revision = static_cast<long long>(Number(quickCards, L"revision", -1));
            if (revision >= 0 && revision <= config.revision) return false;
            const auto order = Strings(quickCards, L"order");
            if (!order.empty()) config.order = order;
            if (std::find(config.order.begin(), config.order.end(), L"peripheralBattery") == config.order.end())
                config.order.push_back(L"peripheralBattery");
            if (std::find(config.order.begin(), config.order.end(), L"aiUsage") == config.order.end())
                config.order.push_back(L"aiUsage");
            if (std::find(config.order.begin(), config.order.end(), L"display") == config.order.end())
                config.order.push_back(L"display");
            if (const auto columns = Object(quickCards, L"columns"))
            {
                for (auto& [id, column] : config.columns)
                    column = Integer(columns, id.c_str(), column);
            }
            if (const auto enabled = Object(quickCards, L"enabled"))
            {
                for (auto& [id, enabledValue] : config.enabled)
                    enabledValue = Boolean(enabled, id.c_str(), enabledValue);
            }
            const auto mode = Text(quickCards, L"resourceMode");
            if (!mode.empty()) config.resourceMode = mode;
            config.SetAnimation(Number(quickCards, L"animationSpeedPercent", config.animationSpeedPercent),
                Number(quickCards, L"animationFps", config.animationFps));
            const auto font = Text(quickCards, L"font");
            if (!font.empty()) config.font = font;
            MicaTuningFrom(quickCards, config.mica);
            const MaterialSettings defaults{};
            config.material.Set(Text(quickCards, L"material"),
                Number(quickCards, L"glassBlur", defaults.glassBlur),
                Number(quickCards, L"glassStrength", defaults.glassStrength),
                Number(quickCards, L"glassOpacity", defaults.glassOpacity));
            config.revision = revision >= 0 ? revision : config.revision + 1;
            return true;
        }

        bool MediaFrom(const JsonObject& media, MediaState& state)
        {
            if (!media) return false;
            const long long revision = static_cast<long long>(Number(media, L"revision", -1));
            if (revision >= 0 && revision < state.revision) return false;
            state.revision = revision;
            state.title = Text(media, L"title");
            state.artist = Text(media, L"artist");
            state.source = Text(media, L"source");
            state.position = Number(media, L"positionSeconds");
            state.duration = Number(media, L"durationSeconds");
            state.isPlaying = Boolean(media, L"isPlaying");
            state.canPrevious = Boolean(media, L"canPrevious");
            state.canNext = Boolean(media, L"canNext");
            state.canPlayPause = Boolean(media, L"canPlayPause");
            state.canSeek = Boolean(media, L"canSeek");
            state.selectedSourceId = Text(media, L"selectedSourceId");
            const auto cover = Text(media, L"coverDataUrl", state.coverDataUrl);
            if (cover != state.coverDataUrl)
            {
                state.coverDataUrl = cover;
                state.coverKey = std::to_wstring(state.revision) + L"|" + std::to_wstring(cover.size());
            }
            const auto oldSources = std::move(state.sources);
            state.sources.clear();
            if (const auto sources = Array(media, L"sources"))
            {
                for (const auto& entry : sources)
                {
                    if (entry.ValueType() != JsonValueType::Object) continue;
                    const auto item = entry.GetObject();
                    MediaSource source;
                    source.id = Text(item, L"id", Text(item, L"Id"));
                    source.label = Text(item, L"label");
                    const auto old = std::find_if(oldSources.begin(), oldSources.end(), [&](const auto& previous) { return previous.id == source.id; });
                    source.iconDataUrl = Text(item, L"iconDataUrl", old != oldSources.end() ? old->iconDataUrl : L"");
                    if (!source.id.empty()) state.sources.push_back(std::move(source));
                }
            }
            return true;
        }

        bool AudioFrom(const JsonObject& audio, AudioState& state)
        {
            if (!audio) return false;
            const auto read = [](const JsonArray& array, std::vector<AudioEndpoint>& target)
            {
                target.clear();
                if (!array) return;
                for (const auto& entry : array)
                {
                    if (entry.ValueType() != JsonValueType::Object) continue;
                    const auto item = entry.GetObject();
                    AudioEndpoint endpoint;
                    endpoint.id = Text(item, L"id");
                    endpoint.name = Text(item, L"name");
                    endpoint.isDefault = Boolean(item, L"isDefault");
                    endpoint.isCommunications = Boolean(item, L"isCommunications");
                    endpoint.isMuted = Boolean(item, L"isMuted");
                    endpoint.canControl = Boolean(item, L"canControl", true);
                    endpoint.volume = std::clamp(Number(item, L"volume"), 0.0, 1.0);
                    if (!endpoint.id.empty()) target.push_back(std::move(endpoint));
                }
            };
            const long long revision = static_cast<long long>(Number(audio, L"revision", -1));
            if (revision >= 0 && revision <= state.revision) return false;
            read(Array(audio, L"outputs"), state.outputs);
            read(Array(audio, L"inputs"), state.inputs);
            state.message = Text(audio, L"message");
            if (revision >= 0) state.revision = revision;
            return true;
        }

        bool LyricsFrom(const JsonObject& lyrics, LyricsState& state)
        {
            if (!lyrics) return false;
            const long long revision = static_cast<long long>(Number(lyrics, L"revision", -1));
            if (revision >= 0 && revision < state.revision) return false;
            state.revision = revision;
            state.trackId = Text(lyrics, L"trackId");
            state.available = Boolean(lyrics, L"available");
            state.isPlaying = Boolean(lyrics, L"isPlaying");
            // CardSnapshotBuilder flattens the lines; raw renderVersion 2 frames
            // carry the same fields under lyrics. Accept both at this boundary.
            const auto nested = Object(lyrics, L"lyrics");
            const auto lines = nested ? nested : lyrics;
            state.translationMode = Boolean(lines, L"translationMode");
            state.animateTransition = Boolean(lines, L"animateTransition", true);
            state.currentLineIndex = Integer(lines, L"currentLineIndex", -1);
            state.progress = std::clamp(Number(lines, L"progress"), 0.0, 1.0);
            state.wordScan = Number(lines, L"wordScanProgress", -1);
            state.scene = Text(lines, L"scene");
            state.current = Text(lines, L"current");
            state.next = Text(lines, L"next");
            state.currentTranslation = Text(lines, L"currentTranslation");
            state.nextTranslation = Text(lines, L"nextTranslation");
            state.isPureMusic = Boolean(lines, L"isPureMusic");
            if (const auto style = Object(lyrics, L"style"))
            {
                const auto font = Text(style, L"fontFamily");
                if (!font.empty()) state.fontFamily = font;
                state.fontSize = Number(style, L"fontSize", state.fontSize);
                state.fontWeight = NativeMedia::Json::FontWeight(style, L"fontWeight", state.fontWeight);
                // The taskbar also receives this style. Card ink follows its own theme.
                state.textShadow = Text(style, L"textShadow");
                state.textAlignment = Text(style, L"textAlignment");
                state.layoutScalePercent = Number(style, L"layoutScalePercent", state.layoutScalePercent);
            }
            if (const auto appearance = Object(lyrics, L"nativeAppearance"))
            {
                const auto family = Text(appearance, L"fontFamily");
                if (!family.empty()) state.fontFamily = family;
                const double size = Number(appearance, L"fontSize");
                if (size > 0) state.fontSize = size;
                if (Number(appearance, L"fontWeight") > 0 || !Text(appearance, L"fontWeight").empty())
                    state.fontWeight = NativeMedia::Json::FontWeight(appearance, L"fontWeight", state.fontWeight);
                state.fontItalic = Boolean(appearance, L"fontItalic");
                state.fontUnderline = Boolean(appearance, L"fontUnderline");
                state.fontStrikeOut = Boolean(appearance, L"fontStrikeOut");
            }
            return true;
        }

        bool TrafficFrom(const JsonObject& traffic, TrafficState& state)
        {
            if (!traffic) return false;
            const long long revision = static_cast<long long>(Number(traffic, L"revision", -1));
            if (revision >= 0 && revision <= state.revision) return false;
            state.revision = revision;
            state.today = Text(traffic, L"today");
            state.scopeLabel = Text(traffic, L"scopeLabel");
            state.weeks = std::clamp(Integer(traffic, L"weeks", 12), 1, 52);
            state.maxWeeksBack = std::max(0, Integer(traffic, L"maxWeeksBack", 0));
            state.weeksBack = std::clamp(Integer(traffic, L"weeksBack", 0), 0, state.maxWeeksBack);
            state.days.clear();
            state.days.reserve(state.weeks * 7);
            if (const auto days = Array(traffic, L"days"))
            {
                for (const auto& entry : days)
                {
                    if (entry.ValueType() != JsonValueType::Object) continue;
                    const auto item = entry.GetObject();
                    TrafficDay day;
                    day.week = Integer(item, L"week");
                    day.weekday = Integer(item, L"weekday");
                    if (day.week < 0 || day.week >= state.weeks || day.weekday < 0 || day.weekday >= 7) continue;
                    day.date = Text(item, L"date");
                    day.isFuture = Boolean(item, L"isFuture");
                    day.known = Boolean(item, L"known");
                    day.isToday = Boolean(item, L"isToday");
                    const double total = Number(item, L"totalKiB", -1);
                    const double upload = Number(item, L"uploadKiB", -1);
                    day.totalKiB = std::max(0., total);
                    // Keep the existing total even if a peer sends a bad optional split.
                    if (day.known && !day.isFuture && upload >= 0 && upload <= total &&
                        total <= 9007199254740991. && std::trunc(total) == total && std::trunc(upload) == upload)
                        day.uploadKiB = upload;
                    day.level = Integer(item, L"level", -1);
                    state.days.push_back(std::move(day));
                }
            }
            state.peakKiB = Number(traffic, L"peakKiB");
            state.available = Boolean(traffic, L"available", !state.days.empty());
            state.RefreshSelection();
            return true;
        }

        bool WeatherFrom(const JsonObject& payload, WeatherState& target)
        {
            if (!payload) return false;
            const auto status = Object(payload, L"status");
            const auto weather = status ? status : payload;
            const long long revision = static_cast<long long>(Number(weather, L"revision", -1));
            if (revision >= 0 && revision <= target.revision) return false;
            // These are complete weather blocks. Absent details clear old values
            // instead of relabelling the previous city's data as a new result.
            WeatherState state;
            state.forecastView = target.forecastView;
            state.forecastOffset = target.forecastOffset;
            state.revision = revision;
            state.provider = Text(weather, L"provider");
            if (state.provider.empty())
            {
                const int provider = Integer(weather, L"provider", -1);
                if (provider == 0) state.provider = L"中国天气网";
                else if (provider == 1) state.provider = L"和风天气";
            }
            state.city = Text(weather, L"city");
            state.cityId = Text(weather, L"cityId");
            state.region = Text(weather, L"region");
            if (const auto city = Object(weather, L"city"))
            {
                state.city = Text(city, L"name");
                state.cityId = Text(city, L"id");
                state.region = Text(city, L"region");
            }
            state.lastSuccessCity = Text(weather, L"lastSuccessCity");
            state.lastSuccessCityId = Text(weather, L"lastSuccessCityId");
            if (const auto city = Object(weather, L"lastSuccessCity"))
            {
                state.lastSuccessCity = Text(city, L"name");
                state.lastSuccessCityId = Text(city, L"id");
            }
            state.lastAttempt = Text(weather, L"lastAttempt");
            state.lastSuccess = Text(weather, L"lastSuccess");
            state.state = Text(weather, L"state");
            state.message = Text(weather, L"message");
            state.stale = Boolean(weather, L"stale") || (!state.cityId.empty() &&
                !state.lastSuccessCityId.empty() && state.cityId != state.lastSuccessCityId);
            state.updating = Boolean(weather, L"updating");
            state.temperature = Text(weather, L"temperature");
            state.feelsLike = Text(weather, L"feelsLike");
            state.weather = Text(weather, L"weather");
            state.conditionKind = Text(weather, L"conditionKind");
            state.humidity = Text(weather, L"humidity");
            state.wind = Text(weather, L"windDirection");
            state.observedAt = Text(weather, L"observedAt");
            if (const auto details = Object(weather, L"details"))
            {
                if (const auto current = Object(details, L"current"))
                {
                    state.temperature = Text(current, L"temperature", state.temperature);
                    state.feelsLike = Text(current, L"feelsLike", state.feelsLike);
                    state.weather = Text(current, L"weather", state.weather);
                    state.conditionKind = Text(current, L"conditionKind", state.conditionKind);
                    state.humidity = Text(current, L"humidity", state.humidity);
                    state.wind = Text(current, L"windDirection", state.wind);
                    state.windScale = Text(current, L"windScale");
                    state.windSpeed = Text(current, L"windSpeed");
                    state.observedAt = Text(current, L"observedAt", state.observedAt);
                    state.precipitation = Text(current, L"precipitation");
                    state.precipProbability = Text(current, L"precipProbability");
                    state.uvIndex = Text(current, L"uvIndex");
                    state.sunrise = Text(current, L"sunrise");
                    state.sunset = Text(current, L"sunset");
                }
                if (const auto air = Object(details, L"airQuality"))
                {
                    state.airQuality = Text(air, L"aqi");
                    state.airLevel = Text(air, L"level");
                    state.airCategory = Text(air, L"category");
                    state.airIndexCode = Text(air, L"indexCode");
                    state.airIndexName = Text(air, L"indexName");
                    state.airPublishedAt = Text(air, L"publishedAt");
                    state.airError = Text(air, L"error");
                    state.airAttribution = Text(air, L"attribution");
                    state.pm25 = Text(air, L"pm25");
                    state.pm10 = Text(air, L"pm10");
                    state.pm25Unit = Text(air, L"pm25Unit");
                    state.pm10Unit = Text(air, L"pm10Unit");
                }
                state.hourlyError = Text(details, L"hourlyError");
                if (const auto hourly = Array(details, L"hourly"))
                {
                    for (const auto& entry : hourly)
                    {
                        if (state.hourly.size() >= 24) break;
                        if (entry.ValueType() != JsonValueType::Object) continue;
                        const auto item = entry.GetObject();
                        WeatherHour hour;
                        hour.time = Text(item, L"time");
                        hour.temperature = Text(item, L"temperature");
                        hour.conditionKind = Text(item, L"conditionKind");
                        hour.precipitation = Text(item, L"precipitation");
                        hour.precipProbability = Text(item, L"precipProbability");
                        if (!hour.time.empty() && !hour.temperature.empty()) state.hourly.push_back(std::move(hour));
                    }
                }
                state.alertsError = Text(details, L"alertsError");
                state.alertsAttribution = Text(details, L"alertsAttribution");
                if (const auto forecast = Array(details, L"forecast"))
                {
                    for (const auto& entry : forecast)
                    {
                        if (entry.ValueType() != JsonValueType::Object) continue;
                        const auto item = entry.GetObject();
                        if (state.forecast.size() >= 7) break;
                        WeatherForecastDay day;
                        day.min = Text(item, L"min");
                        day.max = Text(item, L"max");
                        day.dayKind = Text(item, L"conditionDayKind");
                        day.nightKind = Text(item, L"conditionNightKind");
                        day.weatherDay = Text(item, L"weatherDay");
                        day.weatherNight = Text(item, L"weatherNight");
                        day.date = Text(item, L"date");
                        day.sunrise = Text(item, L"sunrise");
                        day.sunset = Text(item, L"sunset");
                        day.uvIndex = Text(item, L"uvIndex");
                        day.precipitation = Text(item, L"precipitation");
                        day.precipProbability = Text(item, L"precipProbability");
                        state.forecast.push_back(std::move(day));
                    }
                }
                if (const auto alerts = Array(details, L"alerts"))
                {
                    for (const auto& entry : alerts)
                    {
                        if (entry.ValueType() != JsonValueType::Object) continue;
                        const auto item = entry.GetObject();
                        WeatherAlert alert;
                        alert.type = Text(item, L"type");
                        alert.typeName = Text(item, L"typeName");
                        alert.level = Text(item, L"level");
                        alert.title = Text(item, L"title");
                        alert.text = Text(item, L"text");
                        alert.severity = Text(item, L"severity");
                        alert.publishedAt = Text(item, L"publishedAt");
                        state.alerts.push_back(std::move(alert));
                    }
                }
            }
            state.hasData = Boolean(weather, L"hasData", !state.temperature.empty() && state.temperature != L"--");
            target = std::move(state);
            return true;
        }

        bool PeripheralFrom(const JsonObject& object, PeripheralBatteryState& target)
        {
            if (!object) return false;
            PeripheralTaskbar::AliasMap aliases;
            try
            {
                aliases = PeripheralTaskbar::MergeAliases(target.aliases, PeripheralTaskbar::ReadAliases(object),
                    PeripheralTaskbar::ReadForgottenIds(object));
            }
            catch (...) { return false; }
            const double revision = Number(object, L"revision", -1);
            if (revision < 0 || revision > 9007199254740991.0 || std::floor(revision) != revision ||
                revision <= target.revision) return false;
            PeripheralBatteryState state;
            state.aliases = aliases;
            state.revision = static_cast<long long>(revision);
            state.mode = Text(object, L"mode") == L"detailed" ? L"detailed" : L"compact";
            state.hideDisconnected = Boolean(object, L"hideDisconnected");
            state.refreshing = Boolean(object, L"refreshing");
            state.error = Text(object, L"error");
            const auto devices = Array(object, L"devices");
            if (!devices) return false;
            if (devices.Size() > 1024) return false;
            for (const auto& entry : devices)
            {
                if (entry.ValueType() != JsonValueType::Object) continue;
                const auto item = entry.GetObject();
                PeripheralDevice device;
                device.id = Text(item, L"id");
                if (Number(object, L"version", -1) == 2 && !PeripheralTaskbar::ValidId(device.id)) return false;
                const auto canonicalId = PeripheralTaskbar::ResolveAlias(aliases, device.id);
                if (Number(object, L"version", -1) == 2 || !aliases.empty())
                {
                    if (std::any_of(state.devices.begin(), state.devices.end(),
                        [&](const auto& prior) { return prior.id == canonicalId; })) return false;
                }
                device.id = canonicalId;
                if (device.id.empty() || std::any_of(state.devices.begin(), state.devices.end(),
                    [&](const auto& prior) { return prior.id == device.id; })) continue;
                device.name = Text(item, L"name");
                device.kind = PeripheralTaskbar::DisplayKind(Text(item, L"kind"), Text(item, L"iconKind"));
                device.brand = Text(item, L"brand");
                device.connection = Text(item, L"connection"); device.state = Text(item, L"state");
                device.updatedAt = Text(item, L"updatedAt"); device.source = Text(item, L"source");
                device.compatibility = Text(item, L"compatibility");
                device.stale = Boolean(item, L"stale"); device.showInCard = Boolean(item, L"showInCard");
                if (item.HasKey(L"isHistory") && item.GetNamedValue(L"isHistory").ValueType() != JsonValueType::Boolean)
                    return false;
                device.isHistory = Boolean(item, L"isHistory");
                device.canRead = Boolean(item, L"canRead");
                const bool live = PeripheralTaskbar::IsLive(device);
                if (const auto batteries = Array(item, L"batteries"))
                for (const auto& value : batteries)
                {
                    if (value.ValueType() != JsonValueType::Object) continue;
                    const auto battery = value.GetObject();
                    PeripheralBatteryReading reading;
                    reading.role = Text(battery, L"role"); reading.levelText = Text(battery, L"levelText");
                    reading.estimated = Boolean(battery, L"estimated");
                    const double percentage = Number(battery, L"percentage", -1);
                    if (percentage >= 0 && percentage <= 100 && std::floor(percentage) == percentage)
                        reading.percentage = static_cast<int>(percentage);
                    if (live && battery.HasKey(L"charging") && battery.GetNamedValue(L"charging").ValueType() == JsonValueType::Boolean)
                        reading.charging = battery.GetNamedBoolean(L"charging");
                    device.batteries.push_back(std::move(reading));
                }
                state.devices.push_back(std::move(device));
            }
            target = std::move(state);
            return true;
        }

        std::optional<long long> TokenCount(const JsonObject& object, const wchar_t* key)
        {
            const double value = Number(object, key, -1);
            if (!std::isfinite(value) || value < 0 || value > 9007199254740991.0 || std::floor(value) != value) return {};
            return static_cast<long long>(value);
        }
        std::wstring AiText(const JsonObject& object, const wchar_t* key, size_t limit = 256)
        {
            auto value = Text(object, key);
            if (value.size() > limit) value.resize(limit);
            return value;
        }

        bool AiUsageFrom(const JsonObject& object, AiUsageState& target)
        {
            if (!object) return false;
            const auto revision = TokenCount(object, L"revision");
            if (!revision || *revision <= target.revision) return false;
            AiUsageState state;
            state.revision = *revision;
            state.providerId = AiText(object, L"providerId", 64);
            if (!state.providerId.empty() && !IsAiProviderId(state.providerId)) return false;
            state.providerName = AiText(object, L"providerName", 128);
            state.status = AiText(object, L"status", 16); state.error = AiText(object, L"error", 1024); state.updatedAt = AiText(object, L"updatedAt", 64);
            state.showApi = Boolean(object, L"showApi");
            if (const auto enabled = Object(object, L"enabledServices"))
                for (const wchar_t* id : { L"openai", L"deepseek", L"gemini", L"claude" })
                    state.enabledServices[id] = Boolean(enabled, id);
            state.activityUtc = Boolean(object, L"activityUtc");
            state.sourceLabel = AiText(object, L"sourceLabel");
            state.historyNote = AiText(object, L"historyNote", 1024);
            state.quotaNote = AiText(object, L"quotaNote", 1024);
            state.activityUnit = Text(object, L"activityUnit") == L"requests" ? L"requests" : L"tokens";
            if (const auto providers = Array(object, L"providers")) for (const auto& entry : providers)
            {
                if (entry.ValueType() != JsonValueType::Object || state.providers.size() >= 8) continue;
                const auto item = entry.GetObject();
                AiProvider provider;
                provider.id = AiText(item, L"id", 64);
                if (!IsAiProviderId(provider.id) || std::any_of(state.providers.begin(), state.providers.end(),
                    [&](const auto& prior) { return prior.id == provider.id; })) continue;
                provider.mode = AiText(item, L"mode", 16);
                if (provider.mode != (IsAiApiProviderId(provider.id) ? L"api" : L"subscription")) continue;
                provider.name = AiText(item, L"name", 128); provider.serviceId = AiServiceId(provider.id);
                state.providers.push_back(std::move(provider));
            }
            if (const auto balances = Array(object, L"balances")) for (const auto& entry : balances)
            {
                if (entry.ValueType() != JsonValueType::Object || state.balances.size() >= 16) continue;
                const auto item = entry.GetObject();
                AiBalance balance;
                balance.currency = Text(item, L"currency"); balance.available = Text(item, L"available");
                // Monetary values remain exact strings. Reject oversize values
                // instead of truncating digits into a different amount.
                if (balance.currency.size() > 16 || balance.available.size() > 128) continue;
                balance.label = AiText(item, L"label", 128);
                if (!balance.available.empty() && !balance.currency.empty()) state.balances.push_back(std::move(balance));
            }
            state.lifetimeTokens = TokenCount(object, L"lifetimeTokens"); state.peakDailyTokens = TokenCount(object, L"peakDailyTokens");
            if (const auto quotas = Array(object, L"quotas")) for (const auto& entry : quotas)
            {
                if (entry.ValueType() != JsonValueType::Object || state.quotas.size() >= 16) continue;
                const auto item = entry.GetObject();
                const double used = Number(item, L"usedPercent", -1);
                if (!std::isfinite(used) || used < 0 || used > 100) continue;
                AiQuota quota;
                quota.id = AiText(item, L"id", 64); quota.label = AiText(item, L"label", 128); quota.usedPercent = used;
                quota.windowMinutes = static_cast<int>(std::clamp(Number(item, L"windowMinutes"), 0.0, 525600.0));
                quota.resetsAt = TokenCount(item, L"resetsAt"); state.quotas.push_back(std::move(quota));
            }
            if (const auto days = Array(object, L"days")) for (const auto& entry : days)
            {
                if (entry.ValueType() != JsonValueType::Object) continue;
                const auto item = entry.GetObject(); const auto date = Text(item, L"date"); const auto tokens = TokenCount(item, L"tokens");
                if (tokens && date.size() == 10 && date[4] == L'-' && date[7] == L'-') state.days[date] = *tokens;
                if (state.days.size() >= 4096) break;
            }
            target = std::move(state); return true;
        }

        bool UpdateFrom(const JsonObject& update, UpdateState& state)
        {
            if (!update) return false;
            const long long revision = static_cast<long long>(Number(update, L"revision", -1));
            if (revision >= 0 && revision <= state.revision) return false;
            state.revision = revision;
            state.phase = Text(update, L"phase");
            state.currentVersion = Text(update, L"currentVersion");
            state.latestVersion = Text(update, L"latestVersion");
            state.message = Text(update, L"message");
            state.error = Text(update, L"error");
            state.bytesDownloaded = static_cast<std::int64_t>(Number(update, L"bytesDownloaded"));
            state.totalBytes = static_cast<std::int64_t>(Number(update, L"totalBytes"));
            state.canDownload = Boolean(update, L"canDownload");
            state.canInstall = Boolean(update, L"canInstall");
            return true;
        }

        bool DisplayFrom(const JsonObject& display, DisplayState& state)
        {
            if (!display) return false;
            const long long revision = static_cast<long long>(Number(display, L"revision", -1));
            if (revision >= 0 && revision <= state.revision) return false;
            if (revision >= 0) state.revision = revision;
            state.status = Text(display, L"status");
            state.refreshing = Boolean(display, L"refreshing");
            state.linked = Boolean(display, L"linked");
            state.linkedAvailable = Boolean(display, L"linkedAvailable");
            state.linkedBrightness = std::clamp(Integer(display, L"linkedBrightness"), 0, 100);
            state.linkedCount = (std::max)(0, Integer(display, L"linkedCount"));
            state.excludedCount = (std::max)(0, Integer(display, L"excludedCount"));
            state.showProfileSwitcher = Boolean(display, L"showProfileSwitcher", true);
            state.showIdentify = Boolean(display, L"showIdentify", true);
            state.profiles.clear();
            if (const auto profiles = Array(display, L"profiles"))
            {
                for (const auto& entry : profiles)
                {
                    if (entry.ValueType() != JsonValueType::Object) continue;
                    const auto item = entry.GetObject();
                    DisplayProfileSummary profile;
                    profile.id = Integer(item, L"id");
                    profile.name = Text(item, L"name");
                    if (profile.id > 0) state.profiles.push_back(std::move(profile));
                }
            }
            state.monitors.clear();
            if (const auto monitors = Array(display, L"monitors"))
            {
                for (const auto& entry : monitors)
                {
                    if (entry.ValueType() != JsonValueType::Object) continue;
                    const auto item = entry.GetObject();
                    DisplayMonitorState monitor;
                    monitor.id = Text(item, L"id");
                    if (monitor.id.empty()) continue;
                    monitor.number = Integer(item, L"number");
                    monitor.name = Text(item, L"name");
                    monitor.communication = Text(item, L"communication");
                    monitor.supportsBrightness = Boolean(item, L"supportsBrightness");
                    monitor.supportsContrast = Boolean(item, L"supportsContrast");
                    monitor.supportsVolume = Boolean(item, L"supportsVolume");
                    monitor.supportsInputSource = Boolean(item, L"supportsInputSource");
                    monitor.supportsRotation = Boolean(item, L"supportsRotation");
                    monitor.supportsRefreshRate = Boolean(item, L"supportsRefreshRate");
                    monitor.supportsColorTemperature = Boolean(item, L"supportsColorTemperature");
                    monitor.supportsPowerState = Boolean(item, L"supportsPowerState");
                    monitor.showBrightness = Boolean(item, L"showBrightness");
                    monitor.showContrast = Boolean(item, L"showContrast");
                    monitor.showVolume = Boolean(item, L"showVolume");
                    monitor.showInputSource = Boolean(item, L"showInputSource");
                    monitor.showRotation = Boolean(item, L"showRotation");
                    monitor.showRefreshRate = Boolean(item, L"showRefreshRate");
                    monitor.showColorTemperature = Boolean(item, L"showColorTemperature");
                    monitor.showPowerState = Boolean(item, L"showPowerState");
                    monitor.brightness = std::clamp(Integer(item, L"brightness"), 0, 100);
                    monitor.contrast = std::clamp(Integer(item, L"contrast"), 0, 100);
                    monitor.volume = std::clamp(Integer(item, L"volume"), 0, 100);
                    monitor.hasBrightness = Boolean(item, L"hasBrightness");
                    monitor.hasContrast = Boolean(item, L"hasContrast");
                    monitor.hasVolume = Boolean(item, L"hasVolume");
                    monitor.inputSource = Integer(item, L"inputSource");
                    monitor.inputSourceLabel = Text(item, L"inputSourceLabel");
                    monitor.inputSources = Options(item, L"inputSources");
                    monitor.colorTemperature = Integer(item, L"colorTemperature");
                    monitor.colorTemperatureLabel = Text(item, L"colorTemperatureLabel");
                    monitor.colorTemperatures = Options(item, L"colorTemperatures");
                    monitor.powerState = Integer(item, L"powerState");
                    monitor.powerStateLabel = Text(item, L"powerStateLabel");
                    monitor.powerStates = Options(item, L"powerStates");
                    monitor.orientation = std::clamp(Integer(item, L"orientation"), 0, 3);
                    monitor.refreshRate = Integer(item, L"refreshRate", -1);
                    if (const auto rates = Array(item, L"refreshRates"))
                    {
                        for (const auto& rate : rates)
                        {
                            if (rate.ValueType() != JsonValueType::Number) continue;
                            try { monitor.refreshRates.push_back(static_cast<int>(rate.GetNumber())); }
                            catch (...) {}
                        }
                    }
                    monitor.excludedFromSync = Boolean(item, L"excludedFromSync");
                    monitor.brightnessLinked = Boolean(item, L"brightnessLinked");
                    monitor.sharesDisplaySource = Boolean(item, L"sharesDisplaySource");
                    state.monitors.push_back(std::move(monitor));
                }
            }
            return true;
        }
    }

    std::wstring JsonString(const std::wstring& value)
    {
        std::wstring escaped;
        escaped.reserve(value.size() + 8);
        for (const wchar_t character : value)
        {
            switch (character)
            {
            case L'"': escaped += L"\\\""; break;
            case L'\\': escaped += L"\\\\"; break;
            case L'\n': escaped += L"\\n"; break;
            case L'\r': escaped += L"\\r"; break;
            case L'\t': escaped += L"\\t"; break;
            default:
                if (character < 0x20) { wchar_t buffer[8]{}; swprintf_s(buffer, L"\\u%04x", character); escaped += buffer; }
                else escaped += character;
                break;
            }
        }
        return L"\"" + escaped + L"\"";
    }

    Message Parse(const std::string& utf8)
    {
        Message message;
        message.raw = Utf8ToWide(utf8);
        try
        {
            const auto object = JsonObject::Parse(message.raw);
            if (Integer(object, L"version", -1) != 1) return message;
            message.action = Text(object, L"action");
            if (const auto type = Text(object, L"type"); type != L"command") return message;
            if (message.action == L"cardSnapshot")
                message.kind = Kind::Snapshot;
            else if (message.action == L"cardReply")
            {
                message.kind = Kind::Reply;
                message.requestId = Text(object, L"requestId");
                message.success = Boolean(object, L"success");
                message.error = Text(object, L"error");
            }
            else if (message.action == L"connectionStarted" ||
                message.action == L"cardReady" || message.action == L"shutdown")
                message.kind = Kind::Event;
            else
                return message;
            if (const auto payload = Object(object, L"payload"))
            {
                message.payloadJson = std::wstring(payload.Stringify().c_str());
                message.hasPayload = true;
            }
        }
        catch (...) { message.kind = Kind::Unknown; }
        return message;
    }

    void ResetRevisions(Snapshot& target)
    {
        target.config.revision = -1;
        target.media.revision = -1;
        target.audio.revision = -1;
        target.lyrics.revision = -1;
        target.traffic.revision = -1;
        target.weather.revision = -1;
        target.update.revision = -1;
        target.peripheralBattery.revision = -1;
        target.aiUsage.revision = -1;
        target.display.revision = -1;
    }

    bool ApplySnapshot(Snapshot& target, const std::wstring& payloadJson, Changes& changes)
    {
        try
        {
            const auto payload = JsonObject::Parse(payloadJson);
            if (!payload) return false;
            if (const auto quickCards = Object(payload, L"quickCards"))
                changes.config = ConfigFrom(quickCards, target.config);
            if (const auto media = Object(payload, L"media"))
                changes.media = MediaFrom(media, target.media);
            if (const auto audio = Object(payload, L"audio"))
                changes.audio = AudioFrom(audio, target.audio);
            if (const auto lyrics = Object(payload, L"lyrics"))
                changes.lyrics = LyricsFrom(lyrics, target.lyrics);
            if (const auto traffic = Object(payload, L"traffic"))
                changes.traffic = TrafficFrom(traffic, target.traffic);
            if (const auto weather = Object(payload, L"weather"))
                changes.weather = WeatherFrom(weather, target.weather);
            if (const auto update = Object(payload, L"update"))
                changes.update = UpdateFrom(update, target.update);
            if (const auto peripherals = Object(payload, L"peripheralBattery"))
                changes.peripheralBattery = PeripheralFrom(peripherals, target.peripheralBattery);
            if (const auto aiUsage = Object(payload, L"aiUsage"))
                changes.aiUsage = AiUsageFrom(aiUsage, target.aiUsage);
            if (const auto display = Object(payload, L"display"))
                changes.display = DisplayFrom(display, target.display);
            const auto status = Text(payload, L"statusText");
            if (status != target.statusText) { target.statusText = status; changes.status = true; }
            const int theme = std::clamp(Integer(payload, L"toolWindowTheme", target.toolWindowTheme), 0, 2);
            if (theme != target.toolWindowTheme) { target.toolWindowTheme = theme; changes.theme = true; }
            target.connected = Boolean(payload, L"connected", true);
            return true;
        }
        catch (...) { return false; }
    }

    Reply ParseReply(const Message& message)
    {
        Reply reply;
        reply.requestId = message.requestId;
        reply.success = message.success;
        reply.error = message.error;
        reply.payloadJson = message.payloadJson;
        return reply;
    }

    bool ApplyAudioReply(AudioState& target, const std::wstring& payloadJson)
    {
        try
        {
            const auto payload = JsonObject::Parse(payloadJson);
            if (AudioFrom(payload, target)) return true;
            // The writer can publish the new endpoints before their command
            // reply. Keep the reply's outcome even when that revision is applied.
            if (Number(payload, L"revision", -1) != target.revision) return false;
            const auto message = Text(payload, L"message");
            if (target.message == message) return false;
            target.message = message;
            return true;
        }
        catch (...) { return false; }
    }

    bool ApplyTrafficReply(TrafficState& target, const std::wstring& payloadJson)
    {
        try { return TrafficFrom(JsonObject::Parse(payloadJson), target); }
        catch (...) { return false; }
    }

    bool ApplyWeatherReply(WeatherState& target, const std::wstring& payloadJson)
    {
        try
        {
            const auto payload = JsonObject::Parse(payloadJson);
            if (!payload) return false;
            return WeatherFrom(payload, target);
        }
        catch (...) { return false; }
    }

    bool ApplyUpdateReply(UpdateState& target, const std::wstring& payloadJson)
    {
        try
        {
            const auto payload = JsonObject::Parse(payloadJson);
            if (!payload) return false;
            Protocol::Changes changes;
            UNREFERENCED_PARAMETER(changes);
            return UpdateFrom(payload, target);
        }
        catch (...) { return false; }
    }

    bool ApplyPeripheralBatteryReply(PeripheralBatteryState& target, const std::wstring& payloadJson)
    {
        try { return PeripheralFrom(JsonObject::Parse(payloadJson), target); }
        catch (...) { return false; }
    }

    bool ApplyAiUsageReply(AiUsageState& target, const std::wstring& payloadJson)
    {
        try { return AiUsageFrom(JsonObject::Parse(payloadJson), target); }
        catch (...) { return false; }
    }

    bool ApplyDisplayReply(DisplayState& target, const std::wstring& payloadJson)
    {
        try { return DisplayFrom(JsonObject::Parse(payloadJson), target); }
        catch (...) { return false; }
    }

    bool ApplyMediaReply(MediaState& target, const std::wstring& payloadJson)
    {
        try { return MediaFrom(JsonObject::Parse(payloadJson), target); }
        catch (...) { return false; }
    }
}

bool Cards::ReadCardConfiguration(const JsonObject& message, Config& config)
{
    // Older media helpers could put quickCards on a display frame. A current
    // helper sends it on initialize, then as the payload of the explicit command.
    auto quick = Protocol::Object(message, L"quickCards");
    if (!quick && Protocol::Text(message, L"action") == L"quickCards")
        quick = Protocol::Object(message, L"payload");
    if (!quick) return false;
    Config next;
    next.columns[L"peripheralBattery"] = 1; // legacy control fallback
    next.revision = config.revision;
    if (!Protocol::ConfigFrom(quick, next)) return false;
    config = std::move(next);
    return true;
}
