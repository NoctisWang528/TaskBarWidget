using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.Media.Peripherals;

public sealed record PeripheralIdentityEvidence
{
    public string ContainerId { get; init; } = "";
    public string BluetoothAddress { get; init; } = "";
    public string UniqueSerial { get; init; } = "";
    public string SerialScope { get; init; } = "";
    public string UnitId { get; init; } = "";
    public string UnitScope { get; init; } = "";
    public string EndpointPath { get; init; } = "";
    [JsonInclude] internal string[] AdditionalEndpointPaths { get; init; } = [];
    public bool ContainerIsDevice { get; init; }
    [JsonInclude] internal string NativeSerialId { get; init; } = "";
    [JsonInclude] internal bool SerialCollision { get; init; }
}

public sealed record PeripheralBatteryReading
{
    [JsonPropertyName("role")] public string Role { get; init; } = "main";
    [JsonPropertyName("percentage")] public int? Percentage { get; init; }
    [JsonPropertyName("levelText")] public string? LevelText { get; init; }
    [JsonPropertyName("estimated")] public bool Estimated { get; init; }
    [JsonPropertyName("charging")] public bool? Charging { get; init; }
    internal bool HasValue => Percentage is >= 0 and <= 100 || !string.IsNullOrWhiteSpace(LevelText);
}

public sealed record PeripheralDeviceSnapshot
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("brand")] public string Brand { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "unknown";
    [JsonPropertyName("iconKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IconKind { get; init; }
    [JsonPropertyName("connection")] public string Connection { get; init; } = "unknown";
    [JsonPropertyName("state")] public string State { get; init; } = "unavailable";
    [JsonPropertyName("batteries")] public PeripheralBatteryReading[] Batteries { get; init; } = [];
    [JsonPropertyName("updatedAt")] public DateTimeOffset? UpdatedAt { get; init; }
    [JsonPropertyName("stale")] public bool Stale { get; init; }
    [JsonPropertyName("showInCard")] public bool ShowInCard { get; init; }
    [JsonPropertyName("isHistory"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsHistory { get; init; }
    [JsonIgnore] internal DateTimeOffset? LastSeen { get; init; }
    [JsonPropertyName("canRead")] public bool CanRead { get; init; }
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("compatibility")] public string Compatibility { get; init; } = "identityOnly";
    [JsonPropertyName("modelIdentity"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelIdentity { get; init; }
    [JsonIgnore] internal bool ModelIdentityConfirmed { get; init; }
    // Proven protocol/USB identities used only to retain existing local selections.
    [JsonIgnore] internal string[] LegacyIds { get; init; } = [];
    [JsonIgnore] internal PeripheralIdentityEvidence? Identity { get; init; }
    [JsonIgnore] internal int NameQuality { get; init; }
    [JsonIgnore] internal int KindQuality { get; init; }

    internal bool HasReading => Batteries.Any(b => b.HasValue);

    internal bool SameReading(PeripheralDeviceSnapshot previous)
    {
        // DateTimeOffset equality by itself discards a change in the serialized offset.
        if (UpdatedAt?.Offset != previous.UpdatedAt?.Offset) return false;
        if (this == previous) return true;
        if (!Batteries.AsSpan().SequenceEqual(previous.Batteries)) return false;
        // Match record fields by default, ignoring only discovery metadata kept off the wire.
        return (this with {
            Batteries = previous.Batteries, ModelIdentityConfirmed = previous.ModelIdentityConfirmed,
            LegacyIds = previous.LegacyIds, Identity = previous.Identity,
            NameQuality = previous.NameQuality, KindQuality = previous.KindQuality, LastSeen = previous.LastSeen
        }) == previous;
    }
}

public sealed record PeripheralBatterySnapshot
{
    [JsonPropertyName("version")] public int Version { get; init; } = 2;
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("mode")] public string Mode { get; init; } = "compact";
    [JsonPropertyName("hideDisconnected")] public bool HideDisconnected { get; init; }
    [JsonPropertyName("refreshing")] public bool Refreshing { get; init; }
    [JsonPropertyName("error")] public string Error { get; init; } = "";
    [JsonPropertyName("devices")] public PeripheralDeviceSnapshot[] Devices { get; init; } = [];
    [JsonPropertyName("aliases")] public Dictionary<string, string> Aliases { get; init; } = new(StringComparer.Ordinal);

    [JsonPropertyName("forgottenIds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ForgottenIds { get; init; }

    internal bool SameContent(PeripheralBatterySnapshot previous)
    {
        if (!ForgottenIds.AsSpan().SequenceEqual(previous.ForgottenIds)) return false;
        if (Devices.Length != previous.Devices.Length || Aliases.Count != previous.Aliases.Count ||
            (this with { Revision = previous.Revision, Devices = previous.Devices, Aliases = previous.Aliases,
                ForgottenIds = previous.ForgottenIds }) != previous)
            return false;
        foreach (var (from, to) in Aliases)
            if (!previous.Aliases.TryGetValue(from, out var target) || target != to) return false;
        for (var i = 0; i < Devices.Length; ++i)
            if (!Devices[i].SameReading(previous.Devices[i])) return false;
        return true;
    }
}

public sealed class PeripheralBatterySettings
{
    public string Mode { get; set; } = "compact";
    public bool HideDisconnected { get; set; }
    public bool HeadsetControlEnabled { get; set; }
    public bool VendorExtensionsEnabled { get; set; }
    public bool AirPodsAdvertisementEnabled { get; set; } = true;
    public List<string> Order { get; set; } = [];
    public Dictionary<string, bool> CardVisibility { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("iconOverrides")]
    public Dictionary<string, string> IconOverrides { get; set; } = new(StringComparer.Ordinal);

    public PeripheralBatterySettings Clone()
    {
        var copy = (PeripheralBatterySettings)MemberwiseClone();
        copy.Order = [.. Order ?? []];
        copy.CardVisibility = new(CardVisibility ?? [], StringComparer.Ordinal);
        copy.IconOverrides = new(IconOverrides ?? [], StringComparer.Ordinal);
        return copy;
    }

    // The service already resolved which endpoints to poll. Providers only
    // need permission flags, never the device order, labels or appearance.
    internal PeripheralBatterySettings CloneForPolling() => new()
    {
        HeadsetControlEnabled = HeadsetControlEnabled, VendorExtensionsEnabled = VendorExtensionsEnabled,
        AirPodsAdvertisementEnabled = AirPodsAdvertisementEnabled
    };

    public void Normalize() => Normalize(null);

    internal void Normalize(Func<string, string>? canonicalIconId)
    {
        Mode = Mode == "detailed" ? "detailed" : "compact";
        Order = (Order ?? []).Where(PeripheralIdentity.IsValid).Distinct(StringComparer.Ordinal).Take(256).ToList();
        CardVisibility = (CardVisibility ?? []).Where(p => PeripheralIdentity.IsValid(p.Key)).Take(256)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        IconOverrides = PeripheralPreferences.NormalizeIcons(IconOverrides, canonicalIconId);
    }
}

public static class PeripheralIdentity
{
    internal static string Brand(string name, string identity = "", string source = "")
    {
        // Match a complete product token. Underscores separate model names,
        // while "Frog", "Rogue" and a longer VID are not vendor evidence.
        static bool Token(string text, string word)
        {
            for (var start = 0; start < text.Length;)
            {
                var at = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return false;
                var end = at + word.Length;
                if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) &&
                    (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
                start = end;
            }
            return false;
        }

        bool Vendor(string vid) => identity.Contains("|vid=" + vid + "|", StringComparison.OrdinalIgnoreCase) ||
            Token(identity, "VID_" + vid);
        bool Name(string word) => Token(name, word);

        if (source is "hidpp20" or "hidpp10" || Vendor("046d")) return "logitech";
        if (Vendor("1532")) return "razer";
        if (source.StartsWith("rog_", StringComparison.OrdinalIgnoreCase)) return "asusrog";

        // Apple's proximity frame format also carries Beats. Only the actual
        // model decoder can assign a brand based on an advertisement alone.
        if (Name("Beats") || Name("BeatsX") || name.StartsWith("Powerbeats", StringComparison.OrdinalIgnoreCase)) return "beats";
        if (Name("AirPods")) return "apple";
        if (Name("Logitech") || Name("Logi") || Name("Logicool") || name.StartsWith("罗技", StringComparison.Ordinal)) return "logitech";
        if (Name("Razer") || name.StartsWith("雷蛇", StringComparison.Ordinal)) return "razer";
        if (Name("ROG") || Name("Republic of Gamers") || name.StartsWith("玩家国度", StringComparison.Ordinal) ||
            name.StartsWith("夜魔", StringComparison.Ordinal)) return "asusrog";
        if (Name("Xiaomi") || Name("Redmi") || name.StartsWith("小米", StringComparison.Ordinal)) return "xiaomi";
        return "";
    }

    public static string FromKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim().ToLowerInvariant())))[..32].ToLowerInvariant();
    public static bool IsValid(string? id) => PeripheralPreferences.IsValidId(id);
}

internal static class PeripheralPollSchedule
{
    internal const int FailureLimit = 4;
    internal static int DelaySeconds(int failures) => failures switch
    {
        <= 0 => 0, 1 => 60, 2 => 120, 3 => 300, _ => 900
    };
}

internal interface IPeripheralBatteryProvider : IAsyncDisposable
{
    event Action? DevicesChanged;
    Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> deviceIds,
        PeripheralBatterySettings settings, CancellationToken cancellationToken);
}

internal interface IPeripheralBatteryIdle
{
    Task SuspendAsync();
}

internal interface IPeripheralBatteryRetirements
{
    // Exact identities disproven by the most recent successful discovery.
    // Retires cached presentation only; user selections remain untouched.
    IReadOnlySet<string> RetiredDeviceIds { get; }
}

internal interface IPeripheralBatteryNotifications
{
    event Action<PeripheralDeviceSnapshot>? ReadingChanged;
    Task SetDemandAsync(IReadOnlySet<string> deviceIds, CancellationToken cancellationToken);
}
