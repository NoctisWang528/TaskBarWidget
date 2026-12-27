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
        public IReadOnlyList<WindowsPeripheralNode> Snapshot => Nodes;
        public event Action? Changed;
        internal void Signal() => Changed?.Invoke();
        public Task<IReadOnlyList<WindowsPeripheralNode>> GetAsync(CancellationToken token) => Task.FromResult(Nodes);
        public Task StopAsync() => Task.CompletedTask;
        internal Task<IWindowsBasBatteryLease?> Open(WindowsPeripheralNode node, WindowsPeripheralLifetime lifetime, CancellationToken token)
        {
            var lease = new Lease();
            Leases.Add(lease);
            return Task.FromResult<IWindowsBasBatteryLease?>(lease);
        }
    }

    private sealed class Lease : IWindowsBasBatteryLease
    {
        public event Action<string, int>? BatteryChanged;
        public event Action? Invalidated { add { } remove { } }
        public bool Connected => true;
        public bool HasFallback => false;
        public bool NeedsSubscription => false;
        public IReadOnlyList<string> BatteryKeys => ["level"];
        internal void Notify(int level) => BatteryChanged?.Invoke("level", level);
        public Task SubscribeAsync(CancellationToken token) => Task.CompletedTask;
        public Task<IReadOnlyList<(string Key, PeripheralBatteryReading Reading)>> ReadFallbackAsync(CancellationToken token) =>
            throw new NotSupportedException();
        public void Deactivate() => BatteryChanged = null;
        public void Dispose() => Deactivate();
    }
}
