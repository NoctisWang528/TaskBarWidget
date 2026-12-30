using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskbarLyrics.App;
using TaskBarWidgets.Media.Updates;
using TaskBarWidgets.Media.Peripherals;

namespace TaskBarWidgets.Media.Integration;

internal sealed record CardStatePayload(
    string statusText, bool connected, int toolWindowTheme, object? quickCards, MediaControlPayload media,
    object lyrics, object audio, object? traffic, object? weather, object update,
    PeripheralBatterySnapshot? peripheralBattery, object? aiUsage, object? display);

// A writer owns one instance per pipe connection. These immutable sections are
// replaced as a unit by their owners. Null in a negotiated push means retain
// the previous section. A real reset is represented by a new, empty section.
internal sealed class CardSectionDelta
{
    private object? _configuration, _traffic, _weather, _aiUsage, _display;
    private PeripheralBatterySnapshot? _peripherals;

    internal CardStatePayload Filter(CardStatePayload state) => state with
    {
        quickCards = Changed(ref _configuration, state.quickCards),
        traffic = Changed(ref _traffic, state.traffic),
        weather = Changed(ref _weather, state.weather),
        peripheralBattery = Changed(ref _peripherals, state.peripheralBattery),
        aiUsage = Changed(ref _aiUsage, state.aiUsage),
        display = Changed(ref _display, state.display)
    };

    private static T? Changed<T>(ref T? previous, T? next) where T : class
    {
        if (ReferenceEquals(previous, next)) return null;
        previous = next;
        return next;
    }
}

// Builds the complete card snapshot. Each part carries its own revision so the
// native front-end can ignore an older part without dropping a newer one: a new
// lyric frame can never evict the audio state.
internal sealed class CardSnapshotBuilder(AppSettings initial)
{
    private long _trafficRevision;
    private long _weatherRevision;
    private long _audioRevision;
    private long _mediaRevision;
    // The dispatcher owns settings. The command pipe can reconnect on a
    // worker thread and must see the revision and its entire body together.
    private long _configurationRevision = 1;
    private volatile object _configuration = DescribeConfiguration(initial, 1);
    private long _weatherSourceRevision = -1;
    private object? _lastTraffic;
    private object? _lastWeather;
    private AiUsageSnapshot? _usageSource;
    private object? _lastUsage;

    internal long TrafficRevision => Interlocked.Read(ref _trafficRevision);
    internal long WeatherRevision => Interlocked.Read(ref _weatherRevision);
    internal long AudioRevision => Interlocked.Read(ref _audioRevision);

    // Parse before advancing the revision so a failed request preserves the last view.
    internal object SetTraffic(JsonElement payload) => SetTraffic(TrafficHeatmap.Parse(payload));

    internal object SetTraffic(TrafficHeatmap heatmap)
    {
        var revision = Interlocked.Increment(ref _trafficRevision);
        return _lastTraffic = DescribeTraffic(heatmap, revision);
    }

    internal object SetWeather(JsonElement payload)
    {
        var status = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("status", out var nested)
            && nested.ValueKind == JsonValueKind.Object ? nested : payload;
        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("revision", out var revision) && revision.ValueKind == JsonValueKind.Number &&
            revision.TryGetInt64(out var sourceRevision))
        {
            if (sourceRevision <= _weatherSourceRevision && _lastWeather is not null) return _lastWeather;
            _weatherSourceRevision = sourceRevision;
        }
        Interlocked.Increment(ref _weatherRevision);
        return _lastWeather = DescribeWeather(payload);
    }

    internal void BumpAudio() => Interlocked.Increment(ref _audioRevision);
    internal object Configuration => _configuration;
    internal void SetConfiguration(AppSettings settings) =>
        _configuration = DescribeConfiguration(settings, ++_configurationRevision);

    internal CardStatePayload Build(AppSettings settings, MediaControlPayload controls, CardFrame? frame,
        AudioSnapshot? audio, UpdateSnapshot? update, bool connected,
        PeripheralBatterySnapshot? peripherals = null, AiUsageSnapshot? aiUsage = null,
        object? display = null) => new(
            statusText: connected ? "" : "媒体服务正在连接…",
            connected: connected,
            toolWindowTheme: (int)settings.ToolWindowTheme,
            quickCards: Configuration,
            media: DescribeMedia(controls),
            lyrics: DescribeLyrics(frame),
            audio: DescribeAudio(audio),
            traffic: _lastTraffic,
            weather: _lastWeather,
            update: DescribeUpdate(update),
            peripheralBattery: peripherals ?? new PeripheralBatterySnapshot(),
            aiUsage: CachedAiUsage(aiUsage),
            display: display);

    private object? CachedAiUsage(AiUsageSnapshot? snapshot)
    {
        if (!ReferenceEquals(snapshot, _usageSource))
        {
            _lastUsage = snapshot is null ? null : DescribeAiUsage(snapshot);
            _usageSource = snapshot;
        }
        return _lastUsage;
    }

    internal static object DescribeAiUsage(AiUsageSnapshot snapshot) => new
    {
        revision = snapshot.Revision, providerId = snapshot.ProviderId, providerName = snapshot.ProviderName,
        status = snapshot.Status, error = snapshot.Error, updatedAt = snapshot.UpdatedAt,
        quotas = snapshot.Quotas.Select(quota => new { id = quota.Id, label = quota.Label,
            usedPercent = quota.UsedPercent, windowMinutes = quota.WindowMinutes, resetsAt = quota.ResetsAt }).ToArray(),
        days = snapshot.Days?.Select(day => new { date = day.Date, tokens = day.Tokens }).ToArray(),
        lifetimeTokens = snapshot.LifetimeTokens, peakDailyTokens = snapshot.PeakDailyTokens,
        providers = snapshot.Providers.Select(provider => new { id = provider.Id, name = provider.Name,
            mode = provider.Mode, serviceId = provider.ServiceId }).ToArray(),
        showApi = snapshot.ShowApi,
        enabledServices = snapshot.EnabledServices,
        balances = snapshot.Balances.Select(balance => new { currency = balance.Currency, available = balance.Available, label = balance.Label }).ToArray(),
        sourceLabel = snapshot.SourceLabel, historyNote = snapshot.HistoryNote, quotaNote = snapshot.QuotaNote,
        activityUnit = snapshot.ActivityUnit, hasCredential = snapshot.HasCredential,
        activityUtc = snapshot.ActivityUtc,
        credentialKind = snapshot.CredentialKind, projectId = snapshot.ProjectId,
    };

    private static object DescribeConfiguration(AppSettings settings, long revision) => new
        {
            order = settings.QuickCardOrder.ToArray(),
            columns = new Dictionary<string, int>(settings.QuickCardColumns),
            enabled = new Dictionary<string, bool>(settings.QuickCardEnabled),
            resourceMode = settings.QuickCardResourceMode.ToString(),
            animationSpeedPercent = settings.QuickCardAnimationSpeedPercent,
            animationFps = settings.QuickCardAnimationFps,
            font = settings.CardFontFamily,
            revision,
            material = settings.CardMaterial,
            glassBlur = settings.CardGlassBlur,
            glassStrength = settings.CardGlassStrength,
            glassOpacity = settings.CardGlassOpacity,
            mica = new
            {
                vivid = settings.CardMicaVivid,
                tintOpacity = settings.CardMicaTintOpacity,
                luminosityOpacity = settings.CardMicaLuminosityOpacity,
                darkTintOpacity = settings.CardMicaDarkTintOpacity,
                darkLuminosityOpacity = settings.CardMicaDarkLuminosityOpacity,
            },
        };

    internal object DescribeAudio(AudioSnapshot? snapshot, bool operationSucceeded = true, string? message = null)
    {
        static object Endpoint(AudioEndpoint item) => new
        {
            id = item.Id, name = item.Name, isDefault = item.IsDefault,
            isCommunications = item.IsCommunications, volume = item.Volume / 100.0,
            isMuted = item.IsMuted, canControl = item.CanControl,
        };
        return new
        {
            revision = Interlocked.Read(ref _audioRevision),
            outputs = snapshot?.Outputs.Select(Endpoint).ToArray() ?? [],
            inputs = snapshot?.Inputs.Select(Endpoint).ToArray() ?? [],
            operationSucceeded,
            message,
        };
    }

    // Controls, cover and source icons change independently of lyrics.
    internal MediaControlPayload DescribeMedia(MediaControlPayload controls) =>
        controls with { revision = ++_mediaRevision };

    // The card front-end consumes the same renderVersion 2 frame the WinUI card
    // did; it never re-queries or re-matches lyrics.
    internal object DescribeLyrics(CardFrame? frame)
    {
        if (frame is null) return new { revision = -1, scene = "noPlayback" };
        var lyrics = frame.lyrics;
        var style = frame.style;
        return new
        {
            renderVersion = frame.renderVersion,
            revision = frame.revision,
            trackId = frame.trackId,
            available = frame.available,
            isPlaying = frame.isPlaying,
            current = lyrics.current,
            next = lyrics.next,
            progress = lyrics.progress,
            currentLineIndex = lyrics.currentLineIndex,
            isPureMusic = lyrics.isPureMusic,
            currentTranslation = lyrics.currentTranslation,
            nextTranslation = lyrics.nextTranslation,
            translationMode = lyrics.translationMode,
            animateTransition = lyrics.animateTransition,
            wordScanProgress = lyrics.wordScanProgress,
            scene = lyrics.scene,
            nativeAppearance = NativeAppearanceJson.Normalize(frame.nativeAppearance),
            style = new
            {
                fontFamily = style.fontFamily,
                layoutScalePercent = style.layoutScalePercent,
                fontSize = style.fontSize,
                fontWeight = style.fontWeight,
                fontItalic = Boolean(frame.nativeAppearance, "fontItalic"),
                fontUnderline = Boolean(frame.nativeAppearance, "fontUnderline"),
                fontStrikeOut = Boolean(frame.nativeAppearance, "fontStrikeOut"),
                primaryColor = style.primaryColor,
                secondaryColor = style.secondaryColor,
                translationColor = style.translationColor,
                wordScanOverlayColor = style.wordScanOverlayColor,
                textShadow = style.textShadow,
                textAlignment = style.textAlignment,
            },
        };
    }

    internal object DescribeUpdate(UpdateSnapshot? snapshot) => new
    {
        revision = snapshot?.Revision ?? 0,
        phase = snapshot?.Phase ?? "idle",
        currentVersion = snapshot?.CurrentVersion ?? "",
        latestVersion = snapshot?.LatestVersion ?? "",
        message = snapshot?.Message ?? "",
        error = snapshot?.Error ?? "",
        bytesDownloaded = snapshot?.BytesDownloaded ?? 0,
        totalBytes = snapshot?.TotalBytes ?? 0,
        canDownload = snapshot?.CanDownload ?? false,
        canInstall = snapshot?.CanInstall ?? false,
    };

    private readonly record struct TrafficDayPayload(
        int week, int weekday, DateOnly date, bool isFuture, bool known, bool isToday, double totalKiB, int level,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? uploadKiB);

    private static object DescribeTraffic(TrafficHeatmap heatmap, long revision)
    {
        var days = new TrafficDayPayload[heatmap.Days.Count];
        for (var i = 0; i < days.Length; i++)
        {
            var day = heatmap.Days[i];
            days[i] = new(day.Week, day.Weekday, day.Date, day.IsFuture, day.TotalKiB is not null,
                day.Date == heatmap.Today, day.TotalKiB ?? 0, heatmap.LevelFor(day), day.UploadKiB);
        }
        return new
        {
            revision,
            today = heatmap.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            scopeLabel = heatmap.ScopeLabel,
            weeks = heatmap.Weeks,
            weeksBack = heatmap.WeeksBack,
            maxWeeksBack = heatmap.MaxWeeksBack,
            totalKiB = heatmap.TotalKiB,
            peakKiB = heatmap.PeakKiB,
            available = true,
            days,
        };
    }

    // Weather keeps its existing native payload; only the shape the card reads is
    // added here so the front-end never parses provider-specific fields.
    internal object DescribeWeather(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("status", out var status) &&
            status.ValueKind == JsonValueKind.Object) payload = status;
        var details = payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("details", out var value) && value.ValueKind == JsonValueKind.Object
            ? value : default;
        var current = details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("current", out var item) && item.ValueKind == JsonValueKind.Object
            ? item : default;
        var city = payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("city", out var cityValue) && cityValue.ValueKind == JsonValueKind.Object
            ? cityValue : default;
        var lastCity = payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("lastSuccessCity", out var lastCityValue) && lastCityValue.ValueKind == JsonValueKind.Object
            ? lastCityValue : default;
        var temperature = Text(current, "temperature");
        if (temperature.Length == 0) temperature = Text(payload, "temperature");
        return new
        {
            revision = WeatherRevision,
            provider = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("provider", out var provider) &&
                provider.ValueKind == JsonValueKind.Number && provider.TryGetInt32(out var providerId)
                ? providerId == 1 ? "和风天气" : "中国天气网" : Text(payload, "provider"),
            city = Text(city, "name"),
            cityId = Text(city, "id"),
            region = Text(city, "region"),
            lastSuccessCity = Text(lastCity, "name"),
            lastSuccessCityId = Text(lastCity, "id"),
            lastAttempt = Text(payload, "lastAttempt"),
            lastSuccess = Text(payload, "lastSuccess"),
            state = Text(payload, "state"),
            message = Text(payload, "message"),
            temperature,
            feelsLike = Text(current, "feelsLike"),
            weather = Text(current, "weather"),
            conditionKind = Text(current, "conditionKind"),
            humidity = Text(current, "humidity"),
            windDirection = Text(current, "windDirection"),
            windScale = Text(current, "windScale"),
            windSpeed = Text(current, "windSpeed"),
            observedAt = Text(current, "observedAt"),
            stale = Boolean(payload, "stale"),
            updating = Boolean(payload, "updating"),
            hasData = temperature.Length > 0,
            details = details.ValueKind == JsonValueKind.Object ? (JsonElement?)details.Clone() : null,
        };
    }

    private static string Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "";

    private static bool Boolean(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind is JsonValueKind.True or JsonValueKind.False && property.GetBoolean();
}
