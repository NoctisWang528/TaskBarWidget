using System.IO;
using System.Text.Json;
using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralDeviceManagementTests
{
    private static string Id(int n) => n.ToString("x32");
    private static readonly string Old = Id(1), Other = Id(2), Target = Id(3), Legacy = Id(4);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;

    private static PeripheralDeviceSnapshot Online(string id, int percentage = 76) => new()
    {
        Id = id, Name = "Twin", Kind = "mouse", State = "online", CanRead = true,
        Source = "fake", Compatibility = "implemented", UpdatedAt = At,
        Batteries = [new() { Percentage = percentage }]
    };

    private static PeripheralDeviceSnapshot Offline(string id) => Online(id) with
    {
        State = "disconnected", Stale = true, CanRead = false, UpdatedAt = At.AddMinutes(-1),
        Batteries = [new() { Percentage = 21, Charging = true }]
    };

    [Fact]
    public async Task MergeMovesTaskbarDemandAndEarlierAliasesWithoutRevivingCharging()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.Configure(new() { Order = [Old], IconOverrides = new() { [Old] = "pen" },
            CardVisibility = new() { [Old] = false } }, false, false, false);
        service.SetTaskbarDemand([Old]);
        var charging = Online(Old) with { LegacyIds = [Legacy], UpdatedAt = At.AddMinutes(-1),
            Batteries = [new() { Percentage = 21, Charging = true }] };
        await provider.Discover(service, charging, Online(Target));
        Assert.Equal(Old, service.ResolveId(Legacy));
        Assert.True(Assert.Single(service.Snapshot.Devices.Single(d => d.Id == Old).Batteries).Charging);
        await provider.Discover(service, Online(Target));
        var lost = service.Snapshot.Devices.Single(d => d.Id == Old);
        Assert.Equal("disconnected", lost.State);
        Assert.True(lost.Stale);
        Assert.Equal(21, Assert.Single(lost.Batteries).Percentage);
        Assert.Null(lost.Batteries[0].Charging);
        Assert.DoesNotContain(Target, provider.LastRead);

        var result = service.ManageDevices("merge", [Old], Target, (_, _) => true);
        Assert.Equal(Target, Assert.Single(result.Order));
        Assert.False(result.CardVisibility[Target]);
        Assert.Equal("pen", result.IconOverrides[Target]);
        Assert.Equal(Target, service.Snapshot.Aliases[Old]);
        Assert.Equal(Target, service.Snapshot.Aliases[Legacy]);
        var merged = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(Target, merged.Id);
        Assert.Equal("pen", merged.IconKind);
        Assert.Equal(76, Assert.Single(merged.Batteries).Percentage);
        Assert.Null(merged.Batteries[0].Charging);
        await provider.Discover(service, Offline(Old), Online(Target));
        Assert.Equal(Target, Assert.Single(provider.LastRead));
        Assert.Single(service.Snapshot.Devices);

        await provider.Discover(service, Offline(Target));
        service.SetTaskbarDemand([]);
        Assert.Equal("disconnected", Assert.Single(service.Snapshot.Devices).State);
        Reject(service, "forget", [Old]);
        Reject(service, "forget", [Legacy]);
        Assert.Equal(Target, Assert.Single(service.Snapshot.Devices).Id);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("forget")]
    public async Task BatchCommitsOnlyAfterSaveAndKeepsExplicitTargetPreferences(string operation)
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.Configure(new() { Order = [Old, Other, Target],
            IconOverrides = new() { [Old] = "pen", [Other] = "watch", [Target] = "tablet" },
            CardVisibility = new() { [Old] = true, [Other] = false, [Target] = false } },
            false, false, false);
        service.SetSettingsActive(true);
        await provider.Discover(service, Offline(Old), Offline(Other) with { Kind = "unknown" }, Online(Target));
        var before = service.Snapshot;
        var target = operation == "merge" ? Target : null;
        var saves = 0;
        bool Save(PeripheralBatterySettings settings, PeripheralDeviceDecisions decisions)
        {
            Assert.Same(before, service.Snapshot);
            Assert.Equal(Old, service.ResolveId(Old));
            Assert.NotNull(decisions);
            CheckSettings(settings);
            return ++saves == 2;
        }
        static void CheckSettings(PeripheralBatterySettings settings)
        {
            Assert.Equal(Target, Assert.Single(settings.Order));
            Assert.Equal(new KeyValuePair<string, string>(Target, "tablet"), Assert.Single(settings.IconOverrides));
            Assert.Equal(new KeyValuePair<string, bool>(Target, false), Assert.Single(settings.CardVisibility));
        }

        Assert.Throws<IOException>(() => service.ManageDevices(operation, [Old, Other], target, Save));
        Assert.Same(before, service.Snapshot);
        await provider.Discover(service, Offline(Old), Offline(Other) with { Kind = "unknown" }, Online(Target));
        Assert.True(before.SameContent(service.Snapshot));
        before = service.Snapshot;
        CheckSettings(service.ManageDevices(operation, [Old, Other], target, Save));
        Assert.Equal(2, saves);
        var kept = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(Target, kept.Id);
        Assert.False(kept.ShowInCard);
        Assert.Equal("tablet", kept.IconKind);
        if (operation == "merge")
        {
            Assert.Equal(Target, service.ResolveId(Old));
            Assert.Equal(Target, service.ResolveId(Other));
        }
        await provider.Discover(service, Offline(Old), Offline(Other), Online(Target));
        Assert.Equal(Target, Assert.Single(service.Snapshot.Devices).Id);
    }

    [Fact]
    public async Task SavedDecisionsOverrideAnOlderCacheAndAllowRediscoveryOnlyAfterReconnect()
    {
        JsonElement settings = default, decisions = default;
        bool Save(PeripheralBatterySettings next, PeripheralDeviceDecisions changes)
        {
            settings = JsonSerializer.SerializeToElement(next);
            decisions = JsonSerializer.SerializeToElement(changes);
            return true;
        }
        var provider = new Provider();
        var rows = new[] { Offline(Old), Offline(Other), Online(Target) };
        await using (var service = new PeripheralBatteryService([provider], null))
        {
            service.Configure(new() { Order = [Other, Old], IconOverrides = new() { [Old] = "watch", [Other] = "pen" } },
                false, false, false);
            service.SetSettingsActive(true);
            await provider.Discover(service, rows);
            service.ManageDevices("merge", [Old], Target, Save);
            service.ManageDevices("forget", [Other], null, Save);
            Assert.Equal(Target, Assert.Single(service.Snapshot.Devices).Id);
        }

        // Simulate exit after saving settings but before the next cache flush.
        var directory = Directory.CreateTempSubdirectory("tbw-decisions-");
        try
        {
            var path = Path.Combine(directory.FullName, "cache.json");
            var devices = rows.Select(device => new { device });
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { version = 2, devices }));
            var restarted = new Provider();
            await using var restored = new PeripheralBatteryService([restarted], path,
                decisions: decisions.Deserialize<PeripheralDeviceDecisions>()!);
            restored.Configure(settings.Deserialize<PeripheralBatterySettings>()!, false, false, false);
            restored.Start();
            await Until(() => restored.Snapshot.Devices.Length > 0);
            var cached = Assert.Single(restored.Snapshot.Devices);
            Assert.Equal(Target, cached.Id);
            Assert.Equal("watch", cached.IconKind);
            Assert.Equal(Target, restored.ResolveId(Old));
            Assert.Equal(76, Assert.Single(cached.Batteries).Percentage);
            Assert.Null(cached.Batteries[0].Charging);

            restored.SetSettingsActive(true);
            await restarted.Discover(restored, rows);
            Assert.Equal(Target, Assert.Single(restored.Snapshot.Devices).Id);
            await restarted.Discover(restored, Online(Other, 93), Online(Target));
            var returned = Assert.Single(restored.Snapshot.Devices, d => d.Id == Other);
            Assert.Equal("online", returned.State);
            Assert.Equal(93, Assert.Single(returned.Batteries).Percentage);
            Assert.Null(returned.IconKind);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ConfirmationRechecksConnectionsAndPinsForTheEntireBatch()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetSettingsActive(true);
        await provider.Discover(service, Offline(Old), Offline(Other), Online(Target));
        string[] selected = [Old, Other];
        await provider.Discover(service, Offline(Old), Online(Other), Online(Target));
        Reject(service, "forget", selected);
        Reject(service, "merge", selected, Target);
        await provider.Discover(service, Offline(Old), Offline(Other));
        Reject(service, "merge", selected, Target);

        service.Configure(new() { CardVisibility = new() { [Other] = true } }, false, false, false);
        service.SetTaskbarDemand([Other]);
        Reject(service, "forget", selected);
        service.SetTaskbarDemand([]);
        var result = service.ManageDevices("forget", selected, null, (_, _) => true);
        Assert.Empty(result.CardVisibility);
        Assert.Equal(Target, Assert.Single(service.Snapshot.Devices).Id);
    }

    [Fact]
    public async Task InvalidRequestsAndConflictingIdentitiesNeverReachSave()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetSettingsActive(true);
        var old = Offline(Old) with { Identity = new() { BluetoothAddress = "021122334455" } };
        var other = Offline(Other) with { Identity = new() { BluetoothAddress = "021122334466" } };
        var hidden = Online(Id(6)) with { CanRead = false, Batteries = [], Compatibility = "identityOnly" };
        await provider.Discover(service, old, other, Online(Target), hidden);
        Assert.DoesNotContain(service.Snapshot.Devices, d => d.Id == hidden.Id);
        Reject(service, "merge", [Old], hidden.Id);
        Reject(service, "merge", [Old, Other], Target);
        Reject(service, "merge", [Old], Old);
        Reject(service, "merge", [Old], Other);
        Reject(service, "merge", [Old], Id(99));
        Reject(service, "merge", [Old]);
        Reject(service, "delete", [Old]);
        Reject(service, "forget", []);
        Reject(service, "forget", [Old, "bad"]);
        Reject(service, "forget", [Old, Id(99)]);
        await provider.Discover(service, old, Online(Target) with { Identity = new() { BluetoothAddress = "021122334477" } });
        Reject(service, "merge", [Old], Target);
        await provider.Discover(service, old, Online(Id(5)) with { Kind = "keyboard" });
        Reject(service, "merge", [Old], Id(5));
    }

    [Fact]
    public async Task ForgetAcceptsTheFullInventoryButNeverTruncatesAnOversizedRequest()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetSettingsActive(true);
        var ids = Enumerable.Range(1, 256).Select(Id).ToArray();
        await provider.Discover(service, ids.Select(Offline).ToArray());
        Assert.Equal(256, service.Snapshot.Devices.Length);
        Reject(service, "forget", [.. ids, Id(257)]);
        service.ManageDevices("forget", ids, null, (_, _) => true);
        Assert.Empty(service.Snapshot.Devices);
    }

    private static void Reject(PeripheralBatteryService service, string operation, string[] ids, string? target = null)
    {
        var before = service.Snapshot;
        var saved = false;
        var error = Record.Exception(() => { service.ManageDevices(operation, ids, target, (_, _) => saved = true); });
        Assert.True(error is ArgumentException or InvalidOperationException, error?.ToString() ?? operation);
        Assert.False(saved);
        Assert.Same(before, service.Snapshot);
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Provider : IPeripheralBatteryProvider
    {
        private volatile PeripheralDeviceSnapshot[] _devices = [];
        private volatile PeripheralDeviceSnapshot[]? _seen;
        public volatile IReadOnlySet<string> LastRead = new HashSet<string>();
        public event Action? DevicesChanged;

        public async Task Discover(PeripheralBatteryService service, params PeripheralDeviceSnapshot[] devices)
        {
            _devices = devices;
            DevicesChanged?.Invoke();
            service.Start();
            await Until(() => ReferenceEquals(_seen, devices) && !service.Snapshot.Refreshing);
            Assert.Empty(service.Snapshot.Error);
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken cancellationToken)
        {
            _seen = _devices;
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(_seen);
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> deviceIds,
            PeripheralBatterySettings settings, CancellationToken cancellationToken)
        {
            LastRead = deviceIds;
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(_devices.Where(d => deviceIds.Contains(d.Id)).ToArray());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
