using TaskBarWidgets.Media.Peripherals;
using Windows.Devices.Bluetooth;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class AirPodsAdvertisementProviderTests
{
    private sealed class Catalog : IWindowsPeripheralCatalog
    {
        public event Action? Changed;
        public IReadOnlyList<WindowsPeripheralNode> Snapshot { get; set; } = Nodes();
        public Task<IReadOnlyList<WindowsPeripheralNode>> GetAsync(CancellationToken token) => Task.FromResult(Snapshot);
        public Task StopAsync() { Changed = null; return Task.CompletedTask; }
        public void Disconnect() { Snapshot = Snapshot.Select(n => n with { Connected = false }).ToArray(); Changed?.Invoke(); }
    }
    private static WindowsPeripheralNode[] Nodes(string address = "102030405060", string vendor = "0001004C",
        string model = "2024", string name = "AirPods Pro") =>
    [
        new("paired-" + address, name + " - Find My", Guid.Empty, address, "", [], "earbuds", true, true, false, true, null, false),
        new("pnp-" + address, "Audio", Guid.Empty, address, $@"BTHENUM\A_VID&{vendor}_PID&{model}\node", [], "earbuds", true, true, false, true, null)
    ];
    private static PeripheralBatteryReading[] DefaultBatteries() =>
    [
        new() { Role = "left", Percentage = 0, Estimated = true },
        new() { Role = "right", Percentage = 90, Estimated = true },
        new() { Role = "case" }
    ];
    private static AirPodsSighting Sighting(ulong address = 1, ushort model = 0x2024, int count = 2, DateTimeOffset? at = null,
        PeripheralBatteryReading[]? batteries = null) =>
        new(address, BluetoothAddressType.Random, -65, count, new(model, batteries ?? DefaultBatteries()),
            at ?? DateTimeOffset.UtcNow);

    [Theory]
    [InlineData("0001004C", "2024", true)]
    [InlineData("0002004C", "2024", false)]
    [InlineData("0001046D", "2024", false)]
    [InlineData("0002004C", "2006", false)]
    [InlineData("0001004C", "FFFF", false)]
    [InlineData("0001004C", "200B", false)]
    [InlineData("0001004C", "2012", false)]
    public async Task UsesPairedClassicVendorAndModelRatherThanDisplayName(string vendor, string model, bool supported)
    {
        await using var provider = new AirPodsAdvertisementProvider(new Catalog { Snapshot = Nodes(vendor: vendor, model: model) });
        var devices = await provider.DiscoverAsync(default);
        Assert.Equal(supported ? 1 : 0, devices.Count);
        if (supported) Assert.Equal("AirPods Pro", devices[0].Name);
    }

    [Theory]
    [InlineData("2003", "earbuds")]
    [InlineData("2005", "earbuds")]
    [InlineData("2006", "headset")]
    [InlineData("2009", "headset")]
    [InlineData("200C", "headset")]
    [InlineData("200D", "earbuds")]
    [InlineData("2010", "earbuds")]
    [InlineData("2017", "headset")]
    [InlineData("2025", "headset")]
    public async Task PairedBeatsModelIdentifiesTheProductDespiteAnUnrelatedDisplayName(string model, string kind)
    {
        await using var provider = new AirPodsAdvertisementProvider(new Catalog { Snapshot = Nodes(model: model) });
        var device = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal("AirPods Pro", device.Name);
        Assert.Equal("beats", device.Brand);
        Assert.Equal(kind, device.Kind);
        Assert.Equal("apple-ble-proximity", device.Source);
    }

    [Fact]
    public async Task BlankNameFallsBackToTheModelWithoutChangingIdentity()
    {
        await using var provider = new AirPodsAdvertisementProvider(new Catalog { Snapshot = Nodes(model: "200C", name: "") });
        var device = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal("Beats Solo Pro", device.Name);
        Assert.Equal(PeripheralIdentity.FromKey("bluetooth:102030405060"), device.Id);
    }

    [Fact]
    public async Task BeatsDisplayNameDoesNotOverridePairedAppleModel()
    {
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = Nodes(model: "2024", name: "Beats Solo3")
        });
        var device = Assert.Single(await provider.DiscoverAsync(default));
        Assert.Equal("Beats Solo3", device.Name);
        Assert.Equal("apple", device.Brand);
        Assert.Equal("earbuds", device.Kind);
    }

    [Fact]
    public async Task ReadsBeatsMainBatteryAndRequestsOnlyItsPairedModel()
    {
        IReadOnlySet<ushort> scanned = new HashSet<ushort>();
        IReadOnlyList<AirPodsSighting> ads =
        [
            Sighting(model: 0x2006, batteries:
                [new() { Role = "main", Percentage = 80, Charging = true, Estimated = true }])
        ];
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = Nodes(model: "2006", name: "Beats Solo3")
        }, (models, _) => { scanned = models; return Task.FromResult(ads); });
        var target = Assert.Single(await provider.DiscoverAsync(default));
        var result = Assert.Single(await provider.ReadAsync(new HashSet<string> { target.Id }, new(), default));
        Assert.Equal("beats", result.Brand);
        Assert.Equal("headset", result.Kind);
        Assert.Equal("online", result.State);
        Assert.False(result.Stale);
        var battery = Assert.Single(result.Batteries);
        Assert.Equal("main", battery.Role);
        Assert.Equal(80, battery.Percentage);
        Assert.True(battery.Charging);
        Assert.True(battery.Estimated);
        Assert.Equal(new ushort[] { 0x2006 }, scanned);
    }

    [Fact]
    public async Task KeepsPairedIdentityAcrossAddressRotationAndRetainsLastReadOnAmbiguity()
    {
        IReadOnlyList<AirPodsSighting> ads = [Sighting()];
        await using var provider = new AirPodsAdvertisementProvider(new Catalog(), (_, _) => Task.FromResult(ads));
        var target = Assert.Single(await provider.DiscoverAsync(default));
        var ids = new HashSet<string> { target.Id };
        var first = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(0, first.Batteries[0].Percentage);
        Assert.Null(first.Batteries[2].Percentage);
        ads = [Sighting(address: 2)];
        var rotated = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(first.Id, rotated.Id);
        Assert.False(rotated.Stale);
        ads = [Sighting(address: 2), Sighting(address: 3)];
        var ambiguous = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal("unavailable", ambiguous.State);
        Assert.True(ambiguous.Stale);
        Assert.Equal(rotated.UpdatedAt, ambiguous.UpdatedAt);
        Assert.Equal(rotated.Batteries, ambiguous.Batteries);
    }

    [Theory]
    [InlineData(0x2024, "wrong-model", 0x200A)]
    [InlineData(0x2006, "wrong-model", 0x2003)]
    [InlineData(0x2024, "one-frame", 0x2024)]
    [InlineData(0x2006, "one-frame", 0x2006)]
    [InlineData(0x2024, "stale", 0x2024)]
    [InlineData(0x2006, "stale", 0x2006)]
    public async Task RejectsUnrelatedOrInsufficientAdvertisements(int targetModel, string reason, int advertisedModel)
    {
        var ad = Sighting(model: (ushort)advertisedModel,
            count: reason == "one-frame" ? 1 : 2, at: reason == "stale" ? DateTimeOffset.UtcNow.AddMinutes(-1) : null);
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = Nodes(model: targetModel.ToString("X4"))
        }, (_, _) => Task.FromResult<IReadOnlyList<AirPodsSighting>>([ad]));
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        var result = Assert.Single(await provider.ReadAsync(new HashSet<string> { id }, new(), default));
        Assert.Empty(result.Batteries);
        Assert.Null(result.UpdatedAt);
    }

    [Theory]
    [InlineData(0x2024)]
    [InlineData(0x2006)]
    public async Task DoesNotMatchWhenTwoPairedDevicesShareModel(int model)
    {
        var scans = 0;
        var id = model.ToString("X4");
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = [.. Nodes(model: id), .. Nodes("112233445566", model: id)]
        }, (_, _) => { scans++; return Task.FromResult<IReadOnlyList<AirPodsSighting>>([Sighting(model: (ushort)model)]); });
        var ids = (await provider.DiscoverAsync(default)).Select(d => d.Id).ToHashSet();
        Assert.Equal(2, ids.Count);
        var result = await provider.ReadAsync(ids, new(), default);
        Assert.Equal(0, scans);
        Assert.All(result, d => Assert.Null(d.UpdatedAt));
    }

    [Fact]
    public async Task SameDisplayNameDoesNotAssociateDifferentBeatsModels()
    {
        IReadOnlyList<AirPodsSighting> ads =
        [
            Sighting(model: 0x2006, batteries:
                [new() { Role = "main", Percentage = 70, Estimated = true }])
        ];
        WindowsPeripheralNode[] nodes =
        [
            .. Nodes("102030405060", model: "2006", name: "Headphones"),
            .. Nodes("112233445566", model: "2003", name: "Headphones")
        ];
        await using var provider = new AirPodsAdvertisementProvider(new Catalog { Snapshot = nodes },
            (_, _) => Task.FromResult(ads));
        var devices = await provider.DiscoverAsync(default);
        Assert.Equal(2, devices.Count);
        Assert.All(devices, d => Assert.Equal("Headphones", d.Name));
        var results = await provider.ReadAsync(devices.Select(d => d.Id).ToHashSet(), new(), default);
        Assert.Single(results, d => d.State == "online");
        Assert.Single(results, d => d.State == "unavailable");
    }

    [Fact]
    public async Task BeatsRejectsMultipleNearbyCandidatesAndRetainsLastReading()
    {
        PeripheralBatteryReading[] batteries = [new() { Role = "main", Percentage = 70, Estimated = true }];
        IReadOnlyList<AirPodsSighting> ads = [Sighting(model: 0x2017, batteries: batteries)];
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = Nodes(model: "2017", name: "Beats Studio Pro")
        }, (_, _) => Task.FromResult(ads));
        var target = Assert.Single(await provider.DiscoverAsync(default));
        var ids = new HashSet<string> { target.Id };
        var first = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal(70, Assert.Single(first.Batteries).Percentage);
        ads = [Sighting(address: 2, model: 0x2017, batteries: batteries),
            Sighting(address: 3, model: 0x2017, batteries: batteries)];
        var ambiguous = Assert.Single(await provider.ReadAsync(ids, new(), default));
        Assert.Equal("unavailable", ambiguous.State);
        Assert.True(ambiguous.Stale);
        Assert.Equal(first.UpdatedAt, ambiguous.UpdatedAt);
        Assert.Equal(first.Batteries, ambiguous.Batteries);
    }

    [Fact]
    public async Task DisconnectDuringScanCannotBeReversedByNearbyAdvertisement()
    {
        var catalog = new Catalog();
        await using var provider = new AirPodsAdvertisementProvider(catalog, (_, _) =>
        { catalog.Disconnect(); return Task.FromResult<IReadOnlyList<AirPodsSighting>>([Sighting()]); });
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        var result = Assert.Single(await provider.ReadAsync(new HashSet<string> { id }, new(), default));
        Assert.Equal("disconnected", result.State);
        Assert.Null(result.UpdatedAt);
    }

    [Fact]
    public async Task AirPodsOptionDisablesBeatsDiscoveryAndScan()
    {
        var scans = 0;
        await using var provider = new AirPodsAdvertisementProvider(new Catalog
        {
            Snapshot = Nodes(model: "2006", name: "Beats Solo3")
        }, (_, _) =>
        {
            scans++;
            return Task.FromResult<IReadOnlyList<AirPodsSighting>>([Sighting(model: 0x2006)]);
        });
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        provider.Configure(new() { AirPodsAdvertisementEnabled = false });
        Assert.Empty(await provider.DiscoverAsync(default));
        Assert.Empty(await provider.ReadAsync(new HashSet<string> { id },
            new() { AirPodsAdvertisementEnabled = false }, default));
        Assert.Equal(0, scans);
    }

    [Fact]
    public async Task DisablingOptionCancelsInFlightScan()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new AirPodsAdvertisementProvider(new Catalog(), async (_, token) =>
        { started.SetResult(); await Task.Delay(Timeout.Infinite, token); return []; });
        var id = Assert.Single(await provider.DiscoverAsync(default)).Id;
        var reading = provider.ReadAsync(new HashSet<string> { id }, new(), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        provider.Configure(new() { AirPodsAdvertisementEnabled = false });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        Assert.Empty(await provider.DiscoverAsync(default));
    }
}
