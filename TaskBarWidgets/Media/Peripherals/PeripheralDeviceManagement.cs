using System.IO;

namespace TaskBarWidgets.Media.Peripherals;

// Only explicit choices are settings. Discovery evidence and battery history
// remain disposable cache data. Neither map contains raw hardware identifiers.
internal sealed class PeripheralDeviceDecisions
{
    public Dictionary<string, string> Confirmed { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> ForgottenThrough { get; init; } = new(StringComparer.Ordinal);

    internal PeripheralDeviceDecisions Clone() => new()
    {
        Confirmed = new(Confirmed ?? [], StringComparer.Ordinal),
        ForgottenThrough = new(ForgottenThrough ?? [], StringComparer.Ordinal)
    };

    internal void Normalize()
    {
        var resolver = new PeripheralIdentityResolver();
        resolver.LoadAliases(Confirmed);
        var clean = resolver.Aliases;
        Confirmed.Clear();
        foreach (var pair in clean) Confirmed.Add(pair.Key, pair.Value);
        foreach (var id in ForgottenThrough.Keys.Where(id => !PeripheralIdentity.IsValid(id)).ToArray())
            ForgottenThrough.Remove(id);
        if (ForgottenThrough.Count > PeripheralIdentityResolver.MaximumAliases)
            foreach (var id in ForgottenThrough.OrderByDescending(kv => kv.Value)
                .Skip(PeripheralIdentityResolver.MaximumAliases).Select(kv => kv.Key).ToArray())
                ForgottenThrough.Remove(id);
    }
}

internal sealed partial class PeripheralBatteryService
{
    private PeripheralDeviceDecisions _decisions;

    private void RestoreAliasesLocked(Dictionary<string, string> cached, DateTimeOffset writtenAt)
    {
        // The settings commit can outlive a crash before the next cache write.
        bool ForgottenSince(string id) => _decisions.ForgottenThrough.TryGetValue(id, out var at) && at >= writtenAt;
        foreach (var (id, target) in cached.ToArray())
            if (ForgottenSince(id) || ForgottenSince(target)) cached.Remove(id);
        foreach (var (id, target) in _decisions.Confirmed) cached[id] = target;
        _resolver.LoadAliases(cached, _decisions.Confirmed.Keys);
    }

    // Providers may keep an offline endpoint in their inventory for a long
    // time. Suppress that echo, but accept the next actual connection.
    private bool ForgottenOffline(PeripheralDeviceSnapshot item)
    {
        return item.State == "disconnected" && !CanPoll(item) && AwaitingReconnect(_resolver.ResolveId(item.Id));
    }

    private bool AwaitingReconnect(string id) =>
        _decisions.ForgottenThrough.ContainsKey(id) && !_devices.ContainsKey(id);

    private bool PresentTarget(string id) => _routes.Any(route => route.Value == id &&
        _endpoints[route.Key] is { State: "online" or "sleeping" } or { State: "unavailable", CanRead: true });

    private static void RemoveBindings(HashSet<string> removed, Dictionary<string, string> links)
    {
        foreach (var (from, to) in links.ToArray())
            if (removed.Contains(from) || removed.Contains(to)) links.Remove(from);
    }

    internal PeripheralBatterySettings ManageDevices(string operation, string[] ids, string? targetId,
        Func<PeripheralBatterySettings, PeripheralDeviceDecisions, bool> save)
    {
        if (operation is not ("merge" or "forget") || ids is not { Length: > 0 and <= 256 } ||
            !ids.All(PeripheralIdentity.IsValid) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            (operation == "merge" ? !PeripheralIdentity.IsValid(targetId) || ids.Contains(targetId) : targetId is not null))
            throw new ArgumentException("设备操作或选择无效。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Validate the precise rows that were confirmed. An old alias must
            // never make a delayed command remove a different, retained device.
            var visible = Snapshot.Devices.ToDictionary(d => d.Id, StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (!visible.TryGetValue(id, out var row) || row.State != "disconnected" || _resolver.ResolveId(id) != id)
                    throw new InvalidOperationException("设备状态已改变，请重新选择已断开的记录。");
                if (targetId is null && _taskbar.Contains(id))
                    throw new InvalidOperationException("请先取消任务栏或状态环中的固定选择。");
            }
            var choices = _decisions.Clone();
            var settings = _settings.Clone();
            var aliases = _resolver.Aliases;
            if (targetId is not null)
            {
                if (!visible.TryGetValue(targetId, out var target) || target.State == "disconnected" || target.IsHistory ||
                    _resolver.ResolveId(targetId) != targetId || !PresentTarget(targetId))
                    throw new InvalidOperationException("目标设备已断开或不存在。");
                RequireCompatibleDevices(ids.Append(targetId), visible);
                foreach (var id in ids)
                {
                    choices.Confirmed[id] = targetId;
                    aliases[id] = targetId;
                }
                if (choices.Confirmed.Count > PeripheralIdentityResolver.MaximumAliases)
                    throw new InvalidOperationException("已达到可保存的合并数量。");
                choices.Normalize();
                var proposed = new PeripheralIdentityResolver();
                proposed.LoadAliases(aliases, choices.Confirmed.Keys);
                if (ids.Any(id => proposed.ResolveId(id) != targetId))
                    throw new InvalidOperationException("合并关系已改变，请刷新后重试。");
                aliases = proposed.Aliases;
                settings = proposed.NormalizeSettings(settings);
            }
            else
            {
                var at = _clock.GetUtcNow();
                var removed = ids.ToHashSet(StringComparer.Ordinal);
                // Clear all inbound links, including earlier automatic aliases.
                // No stale alias may absorb a different device after reconnection.
                removed.UnionWith(aliases.Where(pair => removed.Contains(pair.Value)).Select(pair => pair.Key));
                RemoveBindings(removed, choices.Confirmed);
                RemoveBindings(removed, aliases);
                settings.Order.RemoveAll(removed.Contains);
                foreach (var id in removed)
                {
                    settings.IconOverrides.Remove(id);
                    settings.CardVisibility.Remove(id);
                    choices.ForgottenThrough[id] = at;
                }
                choices.Normalize();
            }

            // Commit preferences and the decision in the same atomic settings
            // write. Nothing is published if storage cannot accept the change.
            if (!save(settings.Clone(), choices.Clone())) throw new IOException("保存外设设置失败。");
            _decisions = choices;
            _settings = settings;
            _resolver.LoadAliases(aliases, choices.Confirmed.Keys);
            if (targetId is not null)
            {
                foreach (var (endpoint, old) in _routes) _routes[endpoint] = _resolver.ResolveId(old);
                MigrateEntitiesLocked();
                _historical.Remove(targetId);
                RebuildEntityLocked(targetId);
            }
            else
            {
                foreach (var id in ids)
                {
                    _devices.Remove(id);
                    _historical.Remove(id);
                    _identities.Remove(id);
                    _readings.Remove(id);
                }
                foreach (var endpoint in _routes.Where(p => ids.Contains(p.Value)).Select(p => p.Key).ToArray())
                {
                    _attempts.Remove(endpoint);
                    _notificationVersions.Remove(endpoint);
                    if (CanPoll(_endpoints[endpoint]))
                    {
                        // A powered-off receiver may announce the next connection
                        // only through ReadAsync. Keep demand, not its last value.
                        _endpoints[endpoint] = _endpoints[endpoint] with { Batteries = [], UpdatedAt = null, Stale = true };
                        continue;
                    }
                    _routes.Remove(endpoint);
                    _endpoints.Remove(endpoint);
                }
            }
            // An older discovery/read batch must not undo this command.
            if (_cycleStop is not null)
            {
                _discoverPending = true;
                _cycleStop.Cancel();
            }
            _cacheDirty = true;
            _nextCacheWrite = default;
            PublishLocked(Snapshot.Refreshing, Snapshot.Error);
            Signal();
            return _settings.Clone();
        }
    }

    private void RequireCompatibleDevices(IEnumerable<string> ids, Dictionary<string, PeripheralDeviceSnapshot> rows)
    {
        var evidence = new List<PeripheralIdentityEvidence>();
        string? kind = null;
        foreach (var id in ids)
        {
            var item = rows[id];
            if (item.Kind is not ("" or "unknown"))
            {
                if (kind is not null && kind != item.Kind) throw new InvalidOperationException("设备类型不一致。");
                kind = item.Kind;
            }
            var facts = _identities.GetValueOrDefault(id, []);
            if (facts.Any(a => evidence.Any(b => PeripheralIdentityResolver.EntityConflicts(a, b))))
                throw new InvalidOperationException("设备身份冲突，不能合并。");
            evidence.AddRange(facts);
        }
    }
}
