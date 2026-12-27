using System.IO;
using System.Text.Json;
using TaskBarWidgets.Media.Peripherals;
using Xunit;
using Endpoint = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Endpoint;
using Observation = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Observation;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralSerialCollisionTests
{
    private const string Key = "hid:v1|serial=41424344|vid=0001|pid=0002|mi=1|usage=ff00:0001|channel=synthetic";
    private static readonly string Bare = PeripheralIdentity.FromKey(Key);

    private static PeripheralDeviceSnapshot Device(string port, bool duplicate, int percent, bool usb = true)
    {
        var path = @"hid\synthetic\" + port;
        var key = duplicate ? Key + "|endpoint=" + path : Key;
        return new()
        {
            Id = PeripheralIdentity.FromKey(key), Name = "Synthetic", Source = "hid", Compatibility = "implemented",
            CanRead = true, State = "online", Batteries = [new() { Percentage = percent }],
            UpdatedAt = DateTimeOffset.UnixEpoch.AddSeconds(percent),
            Identity = NativePeripheralBatteryProvider.NativeEvidence(key, new()
            {
                EndpointPath = path, ContainerId = usb ? "container-" + port : "", ContainerIsDevice = usb,
                UniqueSerial = usb ? "shared-usb" : "", SerialScope = usb ? "usb:0001:0002" : ""
            })
        };
    }

    private static Observation Observe(PeripheralDeviceSnapshot device) => new(new(0, device.Id), device);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SelectedDeviceKeepsItsReadingAndDemandAcrossCollisionAndRestart(bool reverse, bool usb)
    {
        var directory = Directory.CreateTempSubdirectory("tbw-serial-");
        var cache = Path.Combine(directory.FullName, "cache.json");
        var settings = new PeripheralBatterySettings { Order = [Bare], CardVisibility = new() { [Bare] = false } };
        var a = Device("a", true, 41, usb);
        var b = Device("b", true, 70, usb);
        var alone = Device("b", false, 71, usb);
        try
        {
            var provider = new Provider { Devices = [Device("a", false, 40, usb)] };
            await using (var service = new PeripheralBatteryService([provider], cache))
            {
                service.Configure(settings, false, false, false);
                service.SetTaskbarDemand([Bare]);
                service.Start();
                await Until(() => provider.ReadIds.Contains(Bare) && !service.Snapshot.Refreshing);

                provider.Devices = reverse ? [b, a] : [a, b];
                service.Refresh();
                await Until(() => provider.Discoveries >= 2 && !service.Snapshot.Refreshing);
                Assert.Equal(a.Id, Assert.Single(provider.ReadIds));
                Assert.Equal(Bare, service.ResolveId(a.Id));
                Assert.Equal(b.Id, service.ResolveId(b.Id));
                Assert.Equal(2, service.Snapshot.Devices.Length);
                Assert.Equal(41, service.Snapshot.Devices.Single(d => d.Id == Bare).Batteries.Single().Percentage);

                provider.Devices = [alone];
                provider.ReadIds = [];
                service.Refresh();
                await Until(() => provider.Discoveries >= 3 && !service.Snapshot.Refreshing);
                Assert.Empty(provider.ReadIds);
                CheckSeparate(service, 71);
                Assert.DoesNotContain("shared-usb", JsonSerializer.Serialize(service.Snapshot));
                Assert.DoesNotContain("synthetic\\", service.ExportDiagnostics());
            }

            var restored = new Provider { Devices = [Device("b", false, 72, usb)] };
            await using var restarted = new PeripheralBatteryService([restored], cache);
            restarted.Configure(settings, false, false, false);
            restarted.SetTaskbarDemand([Bare]);
            restarted.Start();
            await Until(() => restored.Discoveries > 0 && !restarted.Snapshot.Refreshing);
            Assert.Empty(restored.ReadIds);
            CheckSeparate(restarted, 72);

            // Only B's public ID may poll the now-bare provider route.
            restored.Result = Device("b", false, 73, usb);
            restarted.SetTaskbarDemand([b.Id]);
            await Until(() => restored.ReadIds.Length != 0 && !restarted.Snapshot.Refreshing);
            Assert.Equal(Bare, Assert.Single(restored.ReadIds));
            CheckSeparate(restarted, 73);
        }
        finally { directory.Delete(true); }

        void CheckSeparate(PeripheralBatteryService service, int percentage)
        {
            var devices = service.Snapshot.Devices;
            Assert.Equal(2, devices.Length);
            Assert.Equal(Bare, devices[0].Id);
            Assert.Equal("disconnected", devices[0].State);
            Assert.True(devices[0].Stale);
            Assert.False(devices[0].ShowInCard);
            Assert.Equal(41, Assert.Single(devices[0].Batteries).Percentage);
            Assert.Equal(b.Id, devices[1].Id);
            Assert.Equal("online", devices[1].State);
            Assert.True(devices[1].ShowInCard);
            Assert.Equal(percentage, Assert.Single(devices[1].Batteries).Percentage);
            Assert.Equal(Bare, Assert.Single(service.NormalizeSettings(settings).Order));
        }
    }

    [Fact]
    public async Task ForeignReadRequiresDiscoveryButUniqueUsbCanMovePorts()
    {
        var original = Device("a", false, 41);
        var moved = Device("b", false, 75);
        var provider = new Provider { Devices = [original], Result = moved };
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetTaskbarDemand([Bare]);
        service.Start();
        await Until(() => provider.Discoveries >= 2 && !service.Snapshot.Refreshing);
        Assert.Equal(41, Assert.Single(service.Snapshot.Devices).Batteries.Single().Percentage);
        provider.Devices = [moved];
        service.Refresh();
        await Until(() => provider.Discoveries >= 3 && !service.Snapshot.Refreshing);
        var device = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(Bare, device.Id);
        Assert.Equal(75, Assert.Single(device.Batteries).Percentage);
    }

    [Fact]
    public async Task OldEvidenceAndSharedAliasesCannotTransferTheOriginalSelection()
    {
        var a = Device("a", true, 41);
        var b = Device("b", true, 70);
        var old = a.Identity!;
        var shared = PeripheralIdentity.FromKey("historical-alias");
        var directory = Directory.CreateTempSubdirectory("tbw-old-serial-");
        var cache = Path.Combine(directory.FullName, "cache.json");
        try
        {
            object[] evidence =
            [
                new { old.EndpointPath, old.ContainerId, old.ContainerIsDevice, old.SerialScope, old.UniqueSerial },
                new { old.EndpointPath, old.SerialScope, uniqueSerial = "foreign", nativeSerialId = "invalid" },
                new { old.EndpointPath, old.SerialScope, uniqueSerial = "foreign", serialCollision = true }
            ];
            await File.WriteAllTextAsync(cache, JsonSerializer.Serialize(new
            {
                version = 2, aliases = new Dictionary<string, string> { [shared] = Bare, [b.Id] = shared },
                devices = new[] { new { device = Device("a", false, 40), evidence } }
            }));
            var provider = new Provider { Devices = [b with { LegacyIds = [shared] }, a with { LegacyIds = [shared] }] };
            await using var service = new PeripheralBatteryService([provider], cache);
            service.SetTaskbarDemand([shared]);
            service.Start();
            await Until(() => provider.Discoveries > 0 && !service.Snapshot.Refreshing);
            Assert.Equal(a.Id, Assert.Single(provider.ReadIds));
            Assert.Equal(2, service.Snapshot.Devices.Length);
            Assert.Equal(Bare, service.ResolveId(shared));
            Assert.Equal(Bare, service.ResolveId(b.Id));
            Assert.Equal(41, service.Snapshot.Devices.Single(d => d.Id == Bare).Batteries.Single().Percentage);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ConfirmedWiredAndWirelessChannelsStillShareTheSelectedAlias()
    {
        var alias = PeripheralIdentity.FromKey("confirmed-legacy");
        var wireless = Device("receiver", false, 41) with { LegacyIds = [alias] };
        var wiredKey = Key.Replace("pid=0002", "pid=0003", StringComparison.Ordinal);
        var wired = Device("wired", false, 41);
        wired = wired with { Id = PeripheralIdentity.FromKey(wiredKey), LegacyIds = [alias],
            Identity = NativePeripheralBatteryProvider.NativeEvidence(wiredKey, wired.Identity) };
        var routes = new PeripheralIdentityResolver().ResolveBatch([Observe(wired), Observe(wireless)],
            new Dictionary<string, PeripheralIdentityEvidence[]>(), new Dictionary<Endpoint, string>(),
            new(), new HashSet<string> { alias });
        Assert.Equal(2, routes.Count);
        Assert.All(routes.Values, id => Assert.Equal(alias, id));
    }

    [Fact]
    public void CompositeCollectionsAndIndependentReceiverUnitsKeepTheirOwnProofRules()
    {
        var first = Device("a", true, 41).Identity!;
        var second = Device("b", true, 70).Identity! with { ContainerId = first.ContainerId };
        Assert.True(PeripheralIdentityResolver.Proof(first, second) > 0);
        var child = NativePeripheralBatteryProvider.NativeEvidence(Key + "|endpoint=receiver|unit=one",
            new() { EndpointPath = "receiver", UnitScope = "endpoint", UnitId = "one" })!;
        Assert.Empty(child.NativeSerialId);
        Assert.False(child.SerialCollision);
        Assert.True(PeripheralIdentityResolver.Conflicts(child, child with { UnitId = "two" }));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Provider : IPeripheralBatteryProvider
    {
        internal volatile PeripheralDeviceSnapshot[] Devices = [];
        internal PeripheralDeviceSnapshot? Result;
        internal volatile string[] ReadIds = [];
        internal volatile int Discoveries;
        public event Action? DevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token)
        {
            Discoveries++;
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(Devices);
        }
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
            PeripheralBatterySettings settings, CancellationToken token)
        {
            ReadIds = ids.ToArray();
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(
                Result is { } result ? [result] : Devices.Where(d => ids.Contains(d.Id)).ToArray());
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
