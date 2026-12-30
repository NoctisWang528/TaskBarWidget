using TaskBarWidgets.Contracts;

namespace TaskbarLyrics.App;

// Persisted display-control configuration. Runtime hardware values live in
// DisplayControlService and the separate cache state file.
public sealed class DisplayControlSettings
{
    public const int DefaultRefreshDelaySeconds = DisplayControlCatalog.DefaultRefreshDelaySeconds;
    public const int MaximumRefreshDelaySeconds = DisplayControlCatalog.MaximumRefreshDelaySeconds;
    public const int MaximumCustomNameLength = DisplayControlCatalog.MaximumCustomNameLength;
    public const int MaximumProfileNameLength = DisplayControlCatalog.MaximumProfileNameLength;

    public int MonitorRefreshDelaySeconds { get; set; } = DefaultRefreshDelaySeconds;
    public bool MaxCompatibilityMode { get; set; }
    public bool RestoreSettingsOnStartup { get; set; }
    public bool ShowProfileSwitcher { get; set; } = true;
    public bool ShowIdentifyMonitorsButton { get; set; } = true;
    public bool LinkedLevelsActive { get; set; }
    public List<string> ExcludedFromSyncMonitorIds { get; set; } = [];
    public List<DisplayMonitorPreference> Monitors { get; set; } = [];
    public List<CustomVcpMapping> CustomVcpMappings { get; set; } = [];
    public List<DisplayProfile> Profiles { get; set; } = [];
    public int NextProfileId { get; set; } = 1;

    public void Normalize()
    {
        MonitorRefreshDelaySeconds = Math.Clamp(MonitorRefreshDelaySeconds, 0, MaximumRefreshDelaySeconds);
        ExcludedFromSyncMonitorIds = (ExcludedFromSyncMonitorIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var monitors = new List<DisplayMonitorPreference>();
        var seenMonitors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Monitors ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id)) continue;
            item.Id = item.Id.Trim();
            if (!seenMonitors.Add(item.Id)) continue;
            item.Name = (item.Name ?? "").Trim();
            item.MonitorNumber = Math.Max(0, item.MonitorNumber);
            monitors.Add(item);
        }
        Monitors = monitors;

        var mappings = new List<CustomVcpMapping>();
        foreach (var item in CustomVcpMappings ?? [])
        {
            if (item is null || string.IsNullOrWhiteSpace(item.CustomName)) continue;
            var name = item.CustomName.Trim();
            if (name.Length > MaximumCustomNameLength) name = name[..MaximumCustomNameLength];
            item.CustomName = name;
            item.Value = Math.Clamp(item.Value, 0, 0xFFFF);
            if (!item.ApplyToAll)
            {
                item.TargetMonitorId = (item.TargetMonitorId ?? "").Trim();
                if (item.TargetMonitorId.Length == 0) continue;
            }
            mappings.Add(item);
        }
        CustomVcpMappings = mappings
            .GroupBy(item => (item.VcpCode, item.Value, item.ApplyToAll,
                Scope: item.ApplyToAll ? "" : item.TargetMonitorId.ToUpperInvariant()))
            .Select(group => group.Last())
            .ToList();

        var profiles = new List<DisplayProfile>();
        var seenProfileIds = new HashSet<int>();
        var maximumId = 0;
        foreach (var profile in Profiles ?? [])
        {
            if (profile is null) continue;
            profile.Name = (profile.Name ?? "").Trim();
            if (profile.Name.Length > MaximumProfileNameLength) profile.Name = profile.Name[..MaximumProfileNameLength];
            if (profile.Name.Length == 0) continue;
            profile.MonitorSettings ??= [];
            var settings = new List<DisplayProfileMonitorSetting>();
            var seenSettings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var setting in profile.MonitorSettings)
            {
                if (setting is null || string.IsNullOrWhiteSpace(setting.MonitorId)) continue;
                setting.MonitorId = setting.MonitorId.Trim();
                if (!seenSettings.Add(setting.MonitorId)) continue;
                setting.Brightness = ClampPercent(setting.Brightness);
                setting.Contrast = ClampPercent(setting.Contrast);
                setting.Volume = ClampPercent(setting.Volume);
                if (setting.ColorTemperatureVcp is int color) setting.ColorTemperatureVcp = Math.Clamp(color, 0, 0xFFFF);
                if (setting.Brightness is null && setting.Contrast is null && setting.Volume is null &&
                    setting.ColorTemperatureVcp is null) continue;
                settings.Add(setting);
            }
            profile.MonitorSettings = settings;
            if (settings.Count == 0) continue;
            if (profile.Id < 0) profile.Id = 0;
            if (profile.Id > 0 && !seenProfileIds.Add(profile.Id)) profile.Id = 0;
            profiles.Add(profile);
            maximumId = Math.Max(maximumId, profile.Id);
        }
        var nextId = Math.Max(Math.Max(NextProfileId, 1), maximumId + 1);
        foreach (var profile in profiles)
        {
            if (profile.Id > 0) continue;
            profile.Id = nextId++;
        }
        NextProfileId = nextId;
        Profiles = profiles;
    }

    public DisplayControlSettings Clone() => new()
    {
        MonitorRefreshDelaySeconds = MonitorRefreshDelaySeconds,
        MaxCompatibilityMode = MaxCompatibilityMode,
        RestoreSettingsOnStartup = RestoreSettingsOnStartup,
        ShowProfileSwitcher = ShowProfileSwitcher,
        ShowIdentifyMonitorsButton = ShowIdentifyMonitorsButton,
        LinkedLevelsActive = LinkedLevelsActive,
        ExcludedFromSyncMonitorIds = [.. ExcludedFromSyncMonitorIds],
        Monitors = Monitors.Select(item => item.Clone()).ToList(),
        CustomVcpMappings = CustomVcpMappings.Select(item => item.Clone()).ToList(),
        Profiles = Profiles.Select(item => item.Clone()).ToList(),
        NextProfileId = NextProfileId,
    };

    internal static int? ClampPercent(int? value) =>
        value is int number ? Math.Clamp(number, 0, 100) : null;

    internal DisplayMonitorPreference? FindMonitor(string id) =>
        Monitors.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));

    internal bool IsExcluded(string id) =>
        ExcludedFromSyncMonitorIds.Contains(id, StringComparer.OrdinalIgnoreCase);
}

public sealed class DisplayMonitorPreference
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int MonitorNumber { get; set; }
    public bool IsHidden { get; set; }
    public bool EnableContrast { get; set; }
    public bool EnableVolume { get; set; }
    public bool EnableInputSource { get; set; }
    public bool EnableRotation { get; set; }
    public bool EnableRefreshRate { get; set; }
    public bool EnableColorTemperature { get; set; }
    public bool EnablePowerState { get; set; }
    public DateTimeOffset? LastSeenUtc { get; set; }

    public DisplayMonitorPreference Clone() => (DisplayMonitorPreference)MemberwiseClone();
}

public sealed class CustomVcpMapping
{
    public int VcpCode { get; set; }
    public int Value { get; set; }
    public string CustomName { get; set; } = "";
    public bool ApplyToAll { get; set; } = true;
    public string TargetMonitorId { get; set; } = "";

    public CustomVcpMapping Clone() => (CustomVcpMapping)MemberwiseClone();
}

public sealed class DisplayProfile
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedDate { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastModified { get; set; } = DateTimeOffset.UtcNow;
    public List<DisplayProfileMonitorSetting> MonitorSettings { get; set; } = [];

    public DisplayProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        CreatedDate = CreatedDate,
        LastModified = LastModified,
        MonitorSettings = MonitorSettings.Select(item => item.Clone()).ToList(),
    };
}

public sealed class DisplayProfileMonitorSetting
{
    public string MonitorId { get; set; } = "";
    public int? Brightness { get; set; }
    public int? Contrast { get; set; }
    public int? Volume { get; set; }
    public int? ColorTemperatureVcp { get; set; }

    public DisplayProfileMonitorSetting Clone() => (DisplayProfileMonitorSetting)MemberwiseClone();
}

internal sealed class DisplayControlState
{
    public Dictionary<string, DisplayMonitorSavedState> Monitors { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public List<string> CrashBlockedEdids { get; set; } = [];

    internal void Normalize()
    {
        Monitors = Monitors is null
            ? new(StringComparer.OrdinalIgnoreCase)
            : new(Monitors.Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        CrashBlockedEdids = (CrashBlockedEdids ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}

internal sealed class DisplayMonitorSavedState
{
    public int? Brightness { get; set; }
    public int? Contrast { get; set; }
    public int? Volume { get; set; }
    public int? ColorTemperature { get; set; }
    public int? RefreshRate { get; set; }
    public Dictionary<string, KnownGoodVcpFeature> KnownGood { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class KnownGoodVcpFeature
{
    public int Code { get; set; }
    public int Current { get; set; }
    public int Maximum { get; set; }
}
