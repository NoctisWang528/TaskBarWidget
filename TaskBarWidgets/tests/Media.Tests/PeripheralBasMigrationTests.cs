using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralBasMigrationTests
{
    private static readonly WindowsPeripheralNode Ble = new("ble", "Synthetic", Guid.Parse("10000000-0000-0000-0000-000000000001"),
        null, "endpoint", [], "headset", true, true, true, true, null, Pnp: false, BatteryProfile: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateAddressRetiresContainerLeaseBeforeRediscovery(bool fromSibling)
    {
        var catalog = new Catalog { Nodes = [Ble] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog, openBas: catalog.Open);
        var changes = new List<PeripheralDeviceSnapshot>();
        provider.ReadingChanged += changes.Add;
        var oldId = Assert.Single(await provider.DiscoverAsync(default)).Id;
        var wanted = new HashSet<string> { oldId };
        await provider.SetDemandAsync(wanted, default);
        var old = Assert.Single(catalog.Leases);
        var (notify, invalidate) = old.Capture();
        notify("level", 71);
        var sample = Assert.Single(await provider.ReadAsync(wanted, new(), default));

        var addressed = Ble with { Address = "AA:BB:CC:DD:EE:FF" };
        catalog.Nodes = fromSibling ? [Ble, addressed with { Path = "classic", BluetoothLE = false }] : [addressed];
        catalog.Signal();
        Assert.True(old.Deactivated);
        Assert.Equal("disconnected", changes[^1].State);
        Assert.True(changes[^1].Stale);
        Assert.Equal(sample.UpdatedAt, changes[^1].UpdatedAt);
        var found = await provider.DiscoverAsync(default);
        Assert.Equal("disconnected", Assert.Single(found, d => d.Id == oldId).State);
        var current = Assert.Single(found, d => d.State == "online");
        Assert.Equal(PeripheralIdentity.FromKey("bluetooth:aabbccddeeff"), current.Id);
        Assert.Empty(current.Batteries);
        await provider.SetDemandAsync(wanted, default);
        Assert.Single(catalog.Leases);

        wanted = new HashSet<string> { current.Id };
        await provider.SetDemandAsync(wanted, default);
        Assert.Equal(2, catalog.Leases.Count);
        changes.Clear();
        catalog.Leases[1].Capture().Notify("level", 42);
        notify("level", 99);
        invalidate();
        var fresh = Assert.Single(changes);
        Assert.Equal(current.Id, fresh.Id);
        Assert.Equal(42, Assert.Single(fresh.Batteries).Percentage);
        var cached = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal(fresh.UpdatedAt, cached.UpdatedAt);
        Assert.Equal(42, Assert.Single(cached.Batteries).Percentage);
    }

    [Fact]
    public async Task DiscoveryKeepsEquivalentIdentityButDropsAmbiguousSiblingAddresses()
    {
        var sibling = Ble with { Path = "classic", BluetoothLE = false, Address = "aa:bb:cc:dd:ee:ff" };
        var catalog = new Catalog { Nodes = [Ble, sibling] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog, openBas: catalog.Open);
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        await provider.SetDemandAsync(new HashSet<string> { id }, default);
        var lease = Assert.Single(catalog.Leases);
        catalog.Nodes = [sibling with { Address = "AABBCCDDEEFF" }, Ble];
        catalog.Signal();
        Assert.False(lease.Deactivated);
        lease.Capture().Notify("level", 56);

        // No watcher signal. Discovery must detach before copying live lease samples into history.
        catalog.Nodes = [Ble, sibling, sibling with { Path = "other", Address = "112233445566" }];
        var previous = Assert.Single(await provider.DiscoverAsync(default), d => d.Id == id);
        Assert.True(lease.Deactivated);
        Assert.Equal("disconnected", previous.State);
    }

    [Fact]
    public async Task ReclassifyingAsPhoneRevokesTheLeaseWithoutAnExtraRead()
    {
        var catalog = new Catalog { Nodes = [Ble] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog, openBas: catalog.Open);
        var wanted = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(wanted, default);
        var lease = Assert.Single(catalog.Leases);
        catalog.Nodes = [Ble with { Kind = "phone" }];
        await provider.SetDemandAsync(wanted, default);
        Assert.True(lease.Deactivated);
        Assert.Single(catalog.Leases);
    }

    [Fact]
    public async Task ReusedPathCannotKeepLeaseWhenOriginalAddressMovesToAnotherPath()
    {
        var first = Ble with { Address = "aabbccddeeff" };
        var catalog = new Catalog { Nodes = [first] };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog, openBas: catalog.Open);
        var wanted = new HashSet<string> { Assert.Single(await provider.DiscoverAsync(default)).Id };
        await provider.SetDemandAsync(wanted, default);
        var old = Assert.Single(catalog.Leases);
        var (notify, invalidate) = old.Capture();
        catalog.Nodes = [first with { Address = "112233445566" }, first with { Path = "moved" }];
        await provider.SetDemandAsync(wanted, default);
        Assert.True(old.Deactivated);
        Assert.Equal(2, catalog.Leases.Count);
        var current = catalog.Leases[1];
        Assert.Equal("moved", current.Path);
        catalog.Signal();
        await provider.SetDemandAsync(wanted, default);
        Assert.Equal(2, catalog.Leases.Count);
        Assert.Equal(1, current.Subscriptions);

        var changes = new List<PeripheralDeviceSnapshot>();
        provider.ReadingChanged += changes.Add;
        var active = current.Capture();
        active.Notify("level", 30);
        notify("level", 95);
        invalidate();
        var fresh = Assert.Single(changes);
        Assert.Equal(30, Assert.Single(fresh.Batteries).Percentage);
        var read = Assert.Single(await provider.ReadAsync(wanted, new(), default));
        Assert.Equal(30, Assert.Single(read.Batteries).Percentage);
        await provider.SetDemandAsync(new HashSet<string>(), default);
        Assert.True(current.Deactivated);
        active.Notify("level", 12);
        Assert.Single(changes);
    }

    private sealed class Catalog : IWindowsPeripheralCatalog
    {
        internal IReadOnlyList<WindowsPeripheralNode> Nodes { get; set; } = [];
        internal List<Lease> Leases { get; } = [];
        public IReadOnlyList<WindowsPeripheralNode> Snapshot => Nodes;
        public event Action? Changed;
        internal void Signal() => Changed?.Invoke();
        public Task<IReadOnlyList<WindowsPeripheralNode>> GetAsync(CancellationToken token) => Task.FromResult(Nodes);
        public Task StopAsync() => Task.CompletedTask;

        internal Task<IWindowsBasBatteryLease?> Open(WindowsPeripheralNode node, WindowsPeripheralLifetime lifetime, CancellationToken token)
        {
            var lease = new Lease(node.Path);
            Leases.Add(lease);
            return Task.FromResult<IWindowsBasBatteryLease?>(lease);
        }
    }

    private sealed class Lease(string path) : IWindowsBasBatteryLease
    {
        internal string Path => path;
        internal bool Deactivated;
        internal int Subscriptions;
        public event Action<string, int>? BatteryChanged;
        public event Action? Invalidated;
        public bool Connected => true;
        public bool HasFallback => false;
        public bool NeedsSubscription => false;
        public IReadOnlyList<string> BatteryKeys => ["level"];
        internal (Action<string, int> Notify, Action Invalidate) Capture() => (BatteryChanged!, Invalidated!);
        public Task SubscribeAsync(CancellationToken token) { Subscriptions++; return Task.CompletedTask; }
        public Task<IReadOnlyList<(string Key, PeripheralBatteryReading Reading)>> ReadFallbackAsync(CancellationToken token) =>
            throw new NotSupportedException();
        public void Deactivate() { Deactivated = true; BatteryChanged = null; Invalidated = null; }
        public void Dispose() => Deactivate();
    }
}
