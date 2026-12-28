using TaskBarWidgets.Contracts;
using Endpoint = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Endpoint;

namespace TaskBarWidgets.Media.Peripherals;

// One bounded history per physical device. Percentage and charging may arrive
// in separate reports, from different sources and in either order.
internal sealed class PeripheralReadings
{
    private readonly Dictionary<string, Sample> _roles = new(StringComparer.Ordinal);
    internal const int MaximumRoles = 8;

    // The public fields are the v2 cache format. Endpoint numbers only make
    // sense within this process and must never be written to disk.
    internal sealed record Sample
    {
        public PeripheralBatteryReading Reading { get; init; } = new();
        public DateTimeOffset? UpdatedAt { get; init; }
        public string Source { get; init; } = "";
        public DateTimeOffset? ChargingUpdatedAt { get; init; }
        public string ChargingSource { get; init; } = "";
        internal Endpoint? ValueOwner { get; init; }
        internal Endpoint? ChargingOwner { get; init; }

        internal static bool IsMissingPart(PeripheralDeviceSnapshot item, PeripheralBatteryReading reading) =>
            ExplicitPart(item.Source, reading.Role) &&
            !reading.HasValue && !reading.Charging.HasValue &&
            item is { State: "online", Stale: false, UpdatedAt: not null, HasReading: true };

        public static Sample From(PeripheralDeviceSnapshot item, PeripheralBatteryReading reading, Endpoint? owner)
        {
            // An explicit unknown in a complete multi-part report differs
            // from a partial update which omits the role entirely.
            var value = reading.HasValue || IsMissingPart(item, reading);
            var charging = reading.Charging.HasValue;
            return new()
            {
                Reading = reading, UpdatedAt = value ? item.UpdatedAt : null,
                Source = value ? item.Source : "", ValueOwner = value ? owner : null,
                ChargingUpdatedAt = charging ? item.UpdatedAt : null,
                ChargingSource = charging ? item.Source : "", ChargingOwner = charging ? owner : null
            };
        }
    }

    internal static int Priority(string source) => source switch
    {
        "" or "windows" => 0,
        "windows-property" or "windows-battery" or "ble-bas" or "bluetooth-bas" or "xinput" or "winrt-battery" or "battery-report" => 1,
        _ => source.StartsWith("windows", StringComparison.OrdinalIgnoreCase) ? 1 : 2
    };

    private static bool Wins(DateTimeOffset? at, string source, DateTimeOffset? previousAt, string previousSource)
    {
        if (at != previousAt) return Nullable.Compare(at, previousAt) > 0;
        var rank = Priority(source).CompareTo(Priority(previousSource));
        return rank != 0 ? rank > 0 : string.CompareOrdinal(source, previousSource) <= 0;
    }

    private static bool Numbered(string role) => PeripheralBatteryRole.Number(role) != 0;

    private static bool ExplicitPart(string source, string role) =>
        role is "left" or "right" or "case" || (source is "bluetooth-bas" or "standard-hid") && Numbered(role);

    private static bool WindowsSet(string source) => source is "windows-pnp" or "bluetooth-bas" or "windows-gamepad";

    // Windows publishes a complete set of numbered BAS characteristics or a
    // single fallback main value. They are alternative views of one endpoint.
    // Other providers may deliver individual parts and must keep their history.
    private bool AcceptWindowsSet(Endpoint endpoint, PeripheralDeviceSnapshot item)
    {
        List<string>? retired = null;
        foreach (var (role, sample) in _roles)
        {
            if (sample.ValueOwner is { } owner && owner != endpoint) continue;
            if (!WindowsSet(sample.Source) || role != "main" && !Numbered(role)) continue;
            if (item.Batteries.Any(b => b.Role == role)) continue;
            if (item.Stale || item.State != "online" || !item.HasReading ||
                !Wins(item.UpdatedAt, item.Source, sample.UpdatedAt, sample.Source)) return false;
            (retired ??= []).Add(role);
        }
        if (retired is not null)
            foreach (var role in retired) _roles.Remove(role);
        return true;
    }

    internal void Observe(Endpoint endpoint, PeripheralDeviceSnapshot item)
    {
        if (WindowsSet(item.Source) && item.Batteries.All(b => b.Role == "main" || Numbered(b.Role)) &&
            !AcceptWindowsSet(endpoint, item)) return;
        foreach (var reading in item.Batteries.Take(MaximumRoles))
            if (reading.HasValue || reading.Charging.HasValue || Sample.IsMissingPart(item, reading))
                Merge(Sample.From(item, reading, endpoint));
    }

    internal void Merge(Sample incoming)
    {
        var role = incoming.Reading.Role;
        if (!_roles.TryGetValue(role, out var old))
        {
            if (_roles.Count < MaximumRoles) _roles.Add(role, incoming);
            return;
        }

        var merged = old;
        var clearsPart = incoming.UpdatedAt.HasValue && !incoming.Reading.HasValue &&
            incoming.Source == old.Source && ExplicitPart(incoming.Source, role);
        var freshValue = (incoming.Reading.HasValue || clearsPart) &&
            Wins(incoming.UpdatedAt, incoming.Source, old.UpdatedAt, old.Source);
        if (freshValue)
            merged = merged with { Reading = incoming.Reading with { Charging = old.Reading.Charging },
                UpdatedAt = incoming.UpdatedAt, Source = incoming.Source, ValueOwner = incoming.ValueOwner };
        var chargingAt = incoming.ChargingUpdatedAt;
        var chargingSource = incoming.ChargingSource;
        var chargingOwner = incoming.ChargingOwner;
        var hasChargingUpdate = incoming.Reading.Charging.HasValue || chargingAt.HasValue || chargingSource.Length > 0;
        if (!hasChargingUpdate && freshValue && incoming.Source == old.ChargingSource)
        {
            // Unknown from the same source clears its previous charging flag.
            hasChargingUpdate = true;
            chargingAt = incoming.UpdatedAt;
            chargingSource = incoming.Source;
            chargingOwner = incoming.ValueOwner;
        }
        if (hasChargingUpdate && Wins(chargingAt, chargingSource, old.ChargingUpdatedAt, old.ChargingSource))
            merged = merged with { Reading = merged.Reading with { Charging = incoming.Reading.Charging },
                ChargingUpdatedAt = chargingAt, ChargingSource = chargingSource, ChargingOwner = chargingOwner };
        _roles[role] = merged;
    }

    // Dictionary slot reuse after a main/numbered transition must not
    // change which cell is chosen automatically by the ring.
    private IEnumerable<Sample> Ordered() => _roles.Count > 1 && _roles.Keys.Any(Numbered)
        ? _roles.Values.OrderBy(s => PeripheralBatteryRole.Number(s.Reading.Role))
        : _roles.Values;

    internal Sample[] Export() => Ordered().ToArray();

    internal readonly record struct View(PeripheralBatteryReading[] Batteries, DateTimeOffset? UpdatedAt, string? Source, bool Stale);

    internal View Present(Endpoint[] owners, IReadOnlyDictionary<Endpoint, PeripheralDeviceSnapshot> endpoints)
    {
        // Preserve history when the whole device is unavailable. Otherwise
        // never let a connected sibling make offline readings appear current.
        var fresh = owners.Any(CurrentValue);
        var selected = this;
        // A previous connection can expose one aggregate battery for a set of
        // cells. Do not mix its cached total with the live split view, or vice
        // versa. A cached left ear can still accompany a partial right update.
        bool SupersededCache(Sample sample) => sample.ValueOwner is null && sample.Reading.HasValue &&
            (sample.Reading.Role == "main" || owners.Any(owner => Current(owner) &&
                endpoints[owner].Batteries.Any(b => b.Role == "main" && b.HasValue)));
        if (fresh && _roles.Values.Any(r => SupersededCache(r) || Inactive(r.ValueOwner) || Inactive(r.ChargingOwner)))
        {
            selected = new();
            foreach (var sample in _roles.Values)
            {
                if (SupersededCache(sample) || Inactive(sample.ValueOwner)) continue;
                var dropCharging = Inactive(sample.ChargingOwner);
                if (dropCharging && !sample.Reading.HasValue && sample.UpdatedAt is null) continue;
                selected.Merge(dropCharging
                    ? sample with { Reading = sample.Reading with { Charging = null },
                        ChargingUpdatedAt = null, ChargingSource = "", ChargingOwner = null }
                    : sample);
            }
            // A less recent live source can take over a lost endpoint's role.
            // A charging-only endpoint contributes just the flags it reported.
            foreach (var owner in owners)
                if (Current(owner)) selected.Observe(owner, endpoints[owner]);
        }
        var values = selected._roles.Values;
        var latest = values.Where(r => r.Reading.HasValue).OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => Priority(r.Source)).ThenBy(r => r.Source, StringComparer.Ordinal).FirstOrDefault();
        var active = owners.Any(Current);
        return new(selected.Ordered().Select(r => !active && r.Reading.Charging.HasValue
            ? r.Reading with { Charging = null } : r.Reading).ToArray(), latest?.UpdatedAt, latest?.Source,
            !fresh || latest is null || values.Any(r => r.Reading.HasValue && r.ValueOwner is null ||
                r.Reading.Charging.HasValue && r.ChargingOwner is null));

        bool Current(Endpoint owner) => endpoints[owner] is { State: "online", Stale: false };
        bool CurrentValue(Endpoint owner) => Current(owner) && endpoints[owner].HasReading;
        bool Inactive(Endpoint? owner) => owner is { } endpoint && (!owners.Contains(endpoint) || !CurrentValue(endpoint));
    }
}
