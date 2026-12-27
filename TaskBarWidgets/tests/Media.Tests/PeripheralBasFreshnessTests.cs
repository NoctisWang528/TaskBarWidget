using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralBasFreshnessTests
{
    private static readonly WindowsPeripheralNode Ble = new("ble", "Synthetic", Guid.Parse("20000000-0000-0000-0000-000000000001"),
        null, "endpoint", [], "headset", true, true, true, true, null, Pnp: false, BatteryProfile: true);

    [Fact]
    public async Task SilentReplacementLeaseAllowsPnpUntilItsOwnFirstNotification()
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 70 };
        var catalog = new Catalog { Nodes = [Ble, pnp] };
        int? level = 70;
        var reads = 0;
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => { reads++; return Task.FromResult(level); }, openBas: catalog.Open);
        var wanted = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(wanted, default);
        Assert.Single(catalog.Leases).Notify(70);
        var original = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal(70, Assert.Single(original.Batteries).Percentage);
        Assert.Equal(0, reads);

        await provider.SetDemandAsync(new HashSet<string>(), default);
        level = 40;
        await provider.SetDemandAsync(wanted, default);
        Assert.Equal(2, catalog.Leases.Count);
        var history = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal(70, Assert.Single(history.Batteries).Percentage);
        Assert.Equal(original.UpdatedAt, history.UpdatedAt);

        var fallback = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal("windows-pnp", fallback.Source);
        Assert.Equal(40, Assert.Single(fallback.Batteries).Percentage);
        Assert.False(fallback.Stale);
        Assert.Equal(1, reads);

        level = null;
        var stale = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.True(stale.Stale);
        Assert.Equal(40, Assert.Single(stale.Batteries).Percentage);
        Assert.Equal(fallback.UpdatedAt, stale.UpdatedAt);

        catalog.Leases[1].Notify(35);
        var resumed = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal("bluetooth-bas", resumed.Source);
        Assert.Equal(35, Assert.Single(resumed.Batteries).Percentage);
        Assert.False(resumed.Stale);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ResumedMultiBatteryServiceReplacesTemporaryPnpMainOnTaskbar()
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 40 };
        var catalog = new Catalog { Nodes = [Ble, pnp], Keys = ["second", "first"] };
        var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => Task.FromResult<int?>(40), openBas: catalog.Open);
        await using var service = new PeripheralBatteryService([provider], null);
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        service.SetTaskbarDemand([id]);
        service.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (service.Snapshot.Refreshing || service.Snapshot.Devices.SingleOrDefault()?.Source != "windows-pnp")
            await Task.Delay(10, timeout.Token);
        Assert.Equal(40, Assert.Single(Assert.Single(service.Snapshot.Devices).Batteries).Percentage);

        var lease = Assert.Single(catalog.Leases);
        lease.Notify(35, "first");
        var partial = Assert.Single(service.Snapshot.Devices);
        Assert.Equal("bluetooth-bas", partial.Source);
        Assert.Equal([("battery1", 35), ("battery2", -1)], partial.Batteries.Select(b => (b.Role, b.Percentage ?? -1)).ToArray());
        lease.Notify(30, "second");
        var active = Assert.Single(service.Snapshot.Devices);
        Assert.False(active.Stale);
        Assert.Equal([("battery1", 35), ("battery2", 30)], active.Batteries.Select(b => (b.Role, b.Percentage ?? -1)).ToArray());
    }

    [Fact]
    public async Task NotificationArrivingDuringPropertyRequestPreemptsItsReturnValue()
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 40 };
        var catalog = new Catalog { Nodes = [Ble, pnp], Keys = ["left", "right"] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => {
                Assert.Single(catalog.Leases).Notify(0, "right");
                return Task.FromResult<int?>(40);
            }, openBas: catalog.Open);
        var wanted = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(wanted, default);
        var result = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal("bluetooth-bas", result.Source);
        Assert.Equal([("battery1", -1), ("battery2", 0)], result.Batteries.Select(b => (b.Role, b.Percentage ?? -1)).ToArray());
    }

    [Fact]
    public void ChangingWindowsBatterySetsRetiresOnlyTheOlderViewOfTheSameEndpoint()
    {
        var endpoint = new PeripheralIdentityResolver.Endpoint(0, "windows");
        var other = new PeripheralIdentityResolver.Endpoint(1, "another");
        var samples = new PeripheralReadings();
        var now = DateTimeOffset.UtcNow;
        var fallback = new PeripheralDeviceSnapshot { State = "online", Source = "windows-pnp", UpdatedAt = now,
            Batteries = [new() { Percentage = 40 }] };
        var multiple = fallback with { Source = "bluetooth-bas", UpdatedAt = now.AddSeconds(1),
            Batteries = [new() { Role = "battery1", Percentage = 35 }, new() { Role = "battery2", Percentage = 30 }] };
        var vendor = fallback with { Source = "vendor", Batteries = [new() { Role = "case", Percentage = 99 }] };
        samples.Merge(PeripheralReadings.Sample.From(fallback, fallback.Batteries[0], null));
        samples.Observe(other, vendor);
        samples.Observe(endpoint, multiple);
        samples.Observe(endpoint, fallback); // delayed property reply
        Assert.Equal(["battery1", "battery2", "case"], samples.Export().Select(r => r.Reading.Role).Order().ToArray());
        samples.Observe(endpoint, multiple with { UpdatedAt = now.AddMilliseconds(1500),
            Batteries = [new() { Role = "battery1" }, new() { Role = "battery2", Percentage = 0 }] });
        Assert.Null(samples.Export().Single(s => s.Reading.Role == "battery1").Reading.Percentage);
        Assert.Equal(0, samples.Export().Single(s => s.Reading.Role == "battery2").Reading.Percentage);
        samples.Observe(endpoint, fallback with { UpdatedAt = now.AddSeconds(2) });
        samples.Observe(endpoint, multiple); // older notification
        Assert.Equal(["case", "main"], samples.Export().Select(r => r.Reading.Role).Order().ToArray());
        samples.Observe(other, multiple with { UpdatedAt = now.AddSeconds(3) });
        Assert.Equal(4, samples.Export().Length); // A different endpoint's independent battery survives.
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LastPollCannotOutrankThisRoundsPropertyFallback(bool throws)
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 40 };
        var catalog = new Catalog { Nodes = [Ble, pnp] };
        var calls = 0;
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => Task.FromResult<int?>(40), openBas: (_, _, _) => Task.FromResult<IWindowsBasBatteryLease?>(
                new Lease(["level"]) { Poll = () => ++calls == 1 ? 70 : throws ? throw new System.IO.IOException("Synthetic failure") : null }));
        var ids = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(ids, default);
        var first = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(70, Assert.Single(first.Batteries).Percentage);
        var fallback = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal("windows-pnp", fallback.Source);
        Assert.Equal(40, Assert.Single(fallback.Batteries).Percentage);
        Assert.False(fallback.Stale);
        Assert.Equal(40, Assert.Single(Assert.Single(await provider.DiscoverAsync(default)).Batteries).Percentage);
    }

    [Fact]
    public async Task FailedPollClearsOnlyItsOwnSlotAndCannotUndoAnInFlightNotification()
    {
        var catalog = new Catalog { Nodes = [Ble] };
        var lease = new Lease(["a", "b"]);
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            openBas: (_, _, _) => Task.FromResult<IWindowsBasBatteryLease?>(lease));
        var ids = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(ids, default);
        lease.Notify(70, "b");
        lease.Poll = () => 40;
        var first = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(new int?[] { 40, 70 }, first.Batteries.Select(b => b.Percentage));
        lease.Poll = () => null;
        var second = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(new int?[] { null, 70 }, second.Batteries.Select(b => b.Percentage));
        lease.Poll = () => { lease.Notify(20, "a"); return 40; };
        var third = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(new int?[] { 20, 70 }, third.Batteries.Select(b => b.Percentage));
    }

    [Fact]
    public async Task DriverCancellationIsLocalButDemandCancellationStopsAllChannels()
    {
        var lifetime = new WindowsPeripheralLifetime();
        using var demand = new CancellationTokenSource();
        var received = new List<int>();
        try
        {
            await WindowsBasBatteryLease.VisitChannelsAsync(lifetime, new[] { 0, 1, 2, 3 }, channel =>
            {
                if (channel == 0) return Task.FromCanceled(new CancellationToken(true));
                if (channel == 2) throw new System.IO.IOException();
                received.Add(channel);
                return Task.CompletedTask;
            }, demand.Token);
            Assert.Equal(new[] { 1, 3 }, received);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WindowsBasBatteryLease.VisitChannelsAsync(lifetime, new[] { 4, 5 }, channel =>
                {
                    received.Add(channel);
                    demand.Cancel();
                    return Task.CompletedTask;
                }, demand.Token));
            Assert.Equal(new[] { 1, 3, 4 }, received);
        }
        finally { await lifetime.DisposeAsync(() => Task.CompletedTask); }
    }

    [Fact]
    public async Task ServiceClearsFailedPollWhenSiblingNotificationIsOlder()
    {
        var catalog = new Catalog { Nodes = [Ble] };
        var lease = new Lease(["a", "b"]);
        var polls = 0;
        lease.Poll = () =>
        {
            if (Interlocked.Increment(ref polls) != 1) return null;
            lease.Notify(70, "b");
            var notifiedAt = DateTimeOffset.UtcNow;
            Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > notifiedAt, 1000));
            return 40;
        };
        var provider = new WindowsPeripheralBatteryProvider(catalog,
            openBas: (_, _, _) => Task.FromResult<IWindowsBasBatteryLease?>(lease));
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetTaskbarDemand([Assert.Single(await provider.DiscoverAsync(default)).Id]);
        service.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (Volatile.Read(ref polls) < 1 || service.Snapshot.Refreshing) await Task.Delay(10, timeout.Token);
        var first = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(new int?[] { 40, 70 }, first.Batteries.Select(b => b.Percentage));
        service.Refresh();
        while (Volatile.Read(ref polls) < 2 || service.Snapshot.Refreshing) await Task.Delay(10, timeout.Token);
        var second = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(new int?[] { null, 70 }, second.Batteries.Select(b => b.Percentage));
        Assert.False(second.Stale);
        Assert.Equal(first.UpdatedAt, second.UpdatedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisconnectDiscardsPendingReadAndDoesNotResurrectProperty(bool duringProperty)
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 40 };
        var catalog = new Catalog { Nodes = [Ble, pnp] };
        var lease = new Lease(["a", "b"]);
        var propertyReads = 0;
        void Disconnect()
        {
            catalog.Nodes = [Ble with { Connected = false }, pnp];
            catalog.Signal();
        }
        lease.Poll = () =>
        {
            if (!duringProperty) Disconnect();
            return null;
        };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => { propertyReads++; if (duringProperty) Disconnect(); return Task.FromResult<int?>(40); },
            openBas: (_, _, _) => Task.FromResult<IWindowsBasBatteryLease?>(lease));
        var ids = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(ids, default);
        var events = new List<PeripheralDeviceSnapshot>();
        provider.ReadingChanged += events.Add;
        var returned = await provider.ReadAsync(ids, new(), default);
        Assert.Equal("disconnected", Assert.Single(events).State);
        Assert.DoesNotContain(returned, d => d.State == "online");
        Assert.Equal(duringProperty ? 1 : 0, propertyReads);
        var current = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal("disconnected", current.State);
        Assert.Empty(current.Batteries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulBatteryIsNotDiscardedByAnErrorOnTheNextCharacteristic(bool driverCancelled)
    {
        var pnp = Ble with { Path = "pnp", InstanceId = "property", Pnp = true, BluetoothLE = false, Battery = 40 };
        var catalog = new Catalog { Nodes = [Ble, pnp] };
        var lease = new Lease(["first", "second"])
        {
            Poll = () => 81,
            FailSecond = driverCancelled ? new OperationCanceledException() : new System.IO.IOException()
        };
        var pnpReads = 0;
        await using var provider = new WindowsPeripheralBatteryProvider(catalog,
            (_, _) => { pnpReads++; return Task.FromResult<int?>(40); },
            openBas: (_, _, _) => Task.FromResult<IWindowsBasBatteryLease?>(lease));
        var ids = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(ids, default);
        var reading = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal("bluetooth-bas", reading.Source);
        Assert.Equal(new int?[] { 81, null }, reading.Batteries.Select(b => b.Percentage));
        Assert.Equal(0, pnpReads);
        lease.Poll = () => null;
        var fallback = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal("windows-pnp", fallback.Source);
        Assert.Equal(40, Assert.Single(fallback.Batteries).Percentage);
        Assert.Equal(1, pnpReads);
    }

    [Fact]
    public void RestoringNumberedBatteriesKeepsTheirWireOrder()
    {
        var endpoint = new PeripheralIdentityResolver.Endpoint(0, "windows");
        var samples = new PeripheralReadings();
        var at = DateTimeOffset.UtcNow;
        var multiple = new PeripheralDeviceSnapshot { State = "online", Source = "bluetooth-bas", UpdatedAt = at,
            Batteries = [new() { Role = "battery1", Percentage = 35 }, new() { Role = "battery2", Percentage = 30 }] };
        samples.Observe(endpoint, multiple);
        samples.Observe(endpoint, multiple with { Source = "windows-pnp", UpdatedAt = at.AddSeconds(1),
            Batteries = [new() { Percentage = 40 }] });
        var current = multiple with { UpdatedAt = at.AddSeconds(2) };
        samples.Observe(endpoint, current);
        var live = samples.Present([endpoint], new Dictionary<PeripheralIdentityResolver.Endpoint, PeripheralDeviceSnapshot>
            { [endpoint] = current });
        Assert.Equal(multiple.Batteries, live.Batteries);
        Assert.Equal(multiple.Batteries, samples.Export().Select(s => s.Reading).ToArray());
    }

    [Fact]
    public async Task CatalogChangeWithActiveLeaseVisitsAddresslessNodesLinearly()
    {
        var catalog = new Catalog { Nodes = [Ble] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog, openBas: catalog.Open);
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        await provider.SetDemandAsync(new HashSet<string> { id }, default);
        var nodes = new CountingNodes(Enumerable.Range(0, 512)
            .Select(i => Ble with { Path = "sibling-" + i, BluetoothLE = false }).Append(Ble).ToArray());
        catalog.Nodes = nodes;
        catalog.Signal();
        Assert.InRange(nodes.Visits, nodes.Count, 4 * nodes.Count);

        var changes = new List<PeripheralDeviceSnapshot>();
        provider.ReadingChanged += changes.Add;
        Assert.Single(catalog.Leases).Notify(51);
        Assert.Equal(id, Assert.Single(changes).Id);
    }

    private sealed class CountingNodes(WindowsPeripheralNode[] nodes) : IReadOnlyList<WindowsPeripheralNode>
    {
        internal int Visits { get; private set; }
        public int Count => nodes.Length;
        public WindowsPeripheralNode this[int index] { get { Visits++; return nodes[index]; } }
        public IEnumerator<WindowsPeripheralNode> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Catalog : IWindowsPeripheralCatalog
    {
        internal IReadOnlyList<WindowsPeripheralNode> Nodes { get; set; } = [];
        internal List<Lease> Leases { get; } = [];
        internal string[] Keys { get; init; } = ["level"];
        public IReadOnlyList<WindowsPeripheralNode> Snapshot => Nodes;
        public event Action? Changed;
        internal void Signal() => Changed?.Invoke();
        public Task<IReadOnlyList<WindowsPeripheralNode>> GetAsync(CancellationToken token) => Task.FromResult(Nodes);
        public Task StopAsync() => Task.CompletedTask;
        internal Task<IWindowsBasBatteryLease?> Open(WindowsPeripheralNode node, WindowsPeripheralLifetime lifetime, CancellationToken token)
        {
            var lease = new Lease(Keys);
            Leases.Add(lease);
            return Task.FromResult<IWindowsBasBatteryLease?>(lease);
        }
    }

    private sealed class Lease(string[] keys) : IWindowsBasBatteryLease
    {
        public event Action<string, int>? BatteryChanged;
        public event Action? Invalidated { add { } remove { } }
        public bool Connected => true;
        internal Func<int?>? Poll { get; set; }
        internal Exception? FailSecond { get; init; }
        public bool HasFallback => Poll is not null;
        public bool NeedsSubscription => false;
        public IReadOnlyList<string> BatteryKeys => keys;
        internal void Notify(int level, string key = "level") => BatteryChanged?.Invoke(key, level);
        public Task SubscribeAsync(CancellationToken token) => Task.CompletedTask;
        public Task PollAsync(Action<string, int> accept, CancellationToken token)
        {
            var level = Poll!();
            if (level.HasValue) accept(keys[0], level.Value);
            if (FailSecond is not null) throw FailSecond;
            return Task.CompletedTask;
        }
        public void Deactivate() => BatteryChanged = null;
        public void Dispose() => Deactivate();
    }
}
