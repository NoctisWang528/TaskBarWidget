using TaskBarWidgets.Media.Peripherals;
using Xunit;
using Endpoint = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Endpoint;
using Observation = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Observation;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralHistoryIdentityTests
{
    private const string Wired = "1a83";
    private const string Wireless = "1a85";
    private static string Id(string key) => PeripheralIdentity.FromKey(key);
    private static string Key(string pid) =>
        $"hid:v1|serial=41424344|vid=0b05|pid={pid}|mi=1|usage=ff00:0001|channel=rog_azoth_x";

    private static Observation Device(string pid, string port, bool collision = false)
    {
        var path = $@"hid\vid_0b05&pid_{pid}&mi_01\{port}";
        var key = Key(pid) + (collision ? "|endpoint=" + path : "");
        var evidence = NativePeripheralBatteryProvider.NativeEvidence(key, new()
        {
            EndpointPath = path, ContainerId = "container-" + port, ContainerIsDevice = true,
            SerialScope = "usb:0b05:1a85", UniqueSerial = "ABCD"
        });
        return new(new(1, Id(key)), new()
        {
            Id = Id(key), Name = "Keyboard", Identity = evidence, State = "online",
            Connection = pid == Wired ? "usb" : "wireless",
            LegacyIds = pid == Wired ? [Id(Key(Wireless))] : []
        });
    }

    private static Dictionary<Endpoint, string> Resolve(PeripheralIdentityResolver resolver,
        Dictionary<string, PeripheralIdentityEvidence[]> history, Observation[] current, params string[] selected) =>
        resolver.ResolveBatch(current, history, new Dictionary<Endpoint, string>(), new(), selected.ToHashSet());

    [Fact]
    public void OfflineTransportsAndMovedPortsConvergeWithoutCreatingRoutes()
    {
        var wired = Device(Wired, "cable");
        var receiver = Device(Wireless, "receiver");
        var selected = receiver.Endpoint.Id;
        var old = Id("old-port");
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>
        {
            [wired.Endpoint.Id] = [wired.Device.Identity!],
            [selected] = [receiver.Device.Identity!],
            [old] = [Device(Wired, "previous-port").Device.Identity!]
        };
        var resolver = new PeripheralIdentityResolver();
        resolver.LoadAliases(new Dictionary<string, string> { [Id("draft")] = old });
        Assert.Empty(Resolve(resolver, history, [], selected));
        Assert.Equal(selected, resolver.ResolveId(wired.Endpoint.Id));
        Assert.Equal(selected, resolver.ResolveId(old));
        Assert.Equal(selected, resolver.ResolveId(Id("draft")));

        var restored = new PeripheralIdentityResolver();
        restored.LoadAliases(resolver.Aliases);
        var routes = Resolve(restored, new() { [selected] = history.Values.SelectMany(e => e).ToArray() },
            [wired, receiver], selected);
        Assert.Equal(2, routes.Count);
        Assert.All(routes.Values, id => Assert.Equal(selected, id));
    }

    [Fact]
    public void OfflineStrongBridgeUsesAddressAndHardwareUnitButNeverAReceiverSlot()
    {
        var unit = new PeripheralIdentityEvidence { UnitId = "1234|model=ABCD", UnitScope = "logitech:hidpp-unit-model" };
        var address = new PeripheralIdentityEvidence { BluetoothAddress = "AA:BB:CC:DD:EE:12" };
        var slot = new PeripheralIdentityEvidence { UnitId = "1", UnitScope = "endpoint", EndpointPath = "receiver" };
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>
        {
            [Id("radio")] = [unit], [Id("bridge")] = [unit, address],
            [Id("bt")] = [address with { BluetoothAddress = "aabbccddee12" }],
            [Id("slot-a")] = [slot], [Id("slot-b")] = [slot]
        };
        var resolver = new PeripheralIdentityResolver();
        Assert.Empty(Resolve(resolver, history, [], Id("bt")));
        Assert.Equal(Id("bt"), resolver.ResolveId(Id("radio")));
        Assert.Equal(Id("bt"), resolver.ResolveId(Id("bridge")));
        Assert.Equal(2, resolver.Aliases.Count);
    }

    [Fact]
    public void IdenticalOldLocationsAndContainersCannotBridgeUnrelatedHistory()
    {
        var location = new PeripheralIdentityEvidence { EndpointPath = "shared-path",
            ContainerIsDevice = true, ContainerId = "shared-container", AdditionalEndpointPaths = ["other-path"] };
        var resolver = new PeripheralIdentityResolver();
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>
        {
            [Id("first")] = [location], [Id("second")] = [location],
            [Id("third")] = [location with { EndpointPath = "other-path" }],
            [Id("unscoped")] = [location with { UniqueSerial = "ABCD" }],
            [Id("unscoped-two")] = [location with { UniqueSerial = "ABCD" }]
        };
        Resolve(resolver, history, [Device(Wired, "another-port")]);
        Assert.All(history.Keys, id => Assert.Equal(id, resolver.ResolveId(id)));
        var offline = new Observation(new(0, Id("first")), new()
        {
            Id = Id("first"), State = "disconnected", Identity = location
        });
        Resolve(resolver, history, [offline]);
        Assert.All(history.Keys, id => Assert.Equal(id, resolver.ResolveId(id)));
    }

    [Fact]
    public void ContradictoryOwnersDoNotClaimSerialOnlyHistory()
    {
        var serial = Device(Wireless, "old").Device.Identity!;
        var first = serial with { BluetoothAddress = "112233445566" };
        var second = serial with { BluetoothAddress = "223344556677" };
        Assert.True(PeripheralIdentityResolver.EntityConflicts(first, second));
        Assert.True(PeripheralIdentityResolver.EntityConflicts(serial, serial with { UniqueSerial = "OTHER" }));
        var resolver = new PeripheralIdentityResolver();
        Resolve(resolver, new() { [Id("a")] = [first], [Id("b")] = [second], [Id("unknown")] = [serial] }, []);
        Assert.Empty(resolver.Aliases);
    }

    [Theory]
    [InlineData(Wired)]
    [InlineData(Wireless)]
    public void CollisionCannotCrossPidsThroughSerialLegacyKeyOrHistory(string duplicatePid)
    {
        var otherPid = duplicatePid == Wired ? Wireless : Wired;
        var a = Device(duplicatePid, "a", true);
        var b = Device(duplicatePid, "b", true);
        var other = Device(otherPid, "other");
        var bare = Id(Key(duplicatePid));
        var history = new Dictionary<string, PeripheralIdentityEvidence[]> { [bare] = [Device(duplicatePid, "a").Device.Identity!] };
        var resolver = new PeripheralIdentityResolver();
        var routes = Resolve(resolver, history, [other, b, a], bare);
        Assert.Equal(3, routes.Values.Distinct().Count());
        Assert.Equal(bare, routes[a.Endpoint]);
        Assert.Equal(other.Endpoint.Id, routes[other.Endpoint]);
        history[bare] = [a.Device.Identity!];
        history[b.Endpoint.Id] = [b.Device.Identity!];
        history[other.Endpoint.Id] = [other.Device.Identity!];
        var restarted = new PeripheralIdentityResolver();
        restarted.LoadAliases(resolver.Aliases);
        Assert.Empty(Resolve(restarted, history, [], bare));
        var alone = Device(duplicatePid, "b");
        var after = Resolve(restarted, history, [alone, other], bare);
        Assert.Equal(b.Endpoint.Id, after[alone.Endpoint]);
        Assert.Equal(other.Endpoint.Id, after[other.Endpoint]);
        Assert.Equal(bare, restarted.ResolveId(bare));
    }

    [Fact]
    public void SimultaneousIndependentDevicesBlockLegacyClaimsButCompositeCollectionsDoNot()
    {
        var radio = Device(Wireless, "radio");
        var cable = Device(Wired, "cable");
        var different = Device(Wireless, "second");
        var second = new Observation(new(2, Id("second")), different.Device with { Id = Id("second") });
        var separate = Resolve(new(), [], [radio, cable, second]);
        Assert.Equal(3, separate.Values.Distinct().Count());
        var sibling = second with { Device = second.Device with
        {
            Identity = second.Device.Identity! with { ContainerId = radio.Device.Identity!.ContainerId }
        } };
        Assert.Single(Resolve(new(), [], [radio, cable, sibling]).Values.Distinct());
    }

    [Fact]
    public void ExplicitAliasSurvivesWeakReconnectionButCannotTransferToReplacement()
    {
        var resolver = new PeripheralIdentityResolver();
        var target = Id("manual");
        var old = Device(Wireless, "original");
        resolver.LoadAliases(new Dictionary<string, string> { [old.Endpoint.Id] = target });
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>
        {
            [target] = [old.Device.Identity!],
            [Id("previous-occupant")] = [old.Device.Identity! with { EndpointPath = "new-port", UniqueSerial = "earlier" }]
        };
        var weak = old with { Device = old.Device with { Identity = new() { EndpointPath = "new-port" } } };
        Assert.Equal(target, Resolve(resolver, history, [weak])[old.Endpoint]);
        Assert.Equal(Id("previous-occupant"), resolver.ResolveId(Id("previous-occupant")));
        var replacement = old with { Device = old.Device with
        {
            Identity = old.Device.Identity! with { UniqueSerial = "different" }
        } };
        Assert.NotEqual(target, Resolve(resolver, history, [replacement])[old.Endpoint]);
        Assert.Equal(target, resolver.ResolveId(old.Endpoint.Id));
    }

    [Fact]
    public void SharedAdditionalPathCannotChooseBetweenTwoBluetoothAddresses()
    {
        const string path = @"hid\vid_0001&pid_0002\abc";
        var windows = new PeripheralIdentityEvidence { AdditionalEndpointPaths = [path], BluetoothAddress = "112233445566" };
        var native = new PeripheralIdentityEvidence { EndpointPath = path, ContainerIsDevice = true };
        static Observation EndpointFor(string key, PeripheralIdentityEvidence evidence) =>
            new(new(0, Id(key)), new() { Id = Id(key), State = "online", Identity = evidence });
        var left = EndpointFor("a", windows);
        var right = EndpointFor("b", windows with { BluetoothAddress = "223344556677" });
        var hid = EndpointFor("hid", native);
        var resolver = new PeripheralIdentityResolver();
        Assert.Equal(3, Resolve(resolver, [], [left, right, hid]).Values.Distinct().Count());
        Assert.Empty(resolver.Aliases);
        Assert.Single(Resolve(resolver, [], [left, hid]).Values.Distinct());
    }

    [Fact]
    public void AdditionalPathsMatchOnlyWholeCompatibleEndpoints()
    {
        const string instance = @"HID\VID_0001&PID_0002&MI_01&COL03\ABC";
        var windows = new PeripheralIdentityEvidence { EndpointPath = "battery", BluetoothAddress = "112233445566",
            AdditionalEndpointPaths = ["", @"\\?\hid#vid_0001&pid_0002&mi_01&col03#abc#{4d1e55b2-f16f-11cf-88cb-001111000030}"] };
        var hid = new PeripheralIdentityEvidence { EndpointPath = instance, ContainerIsDevice = true, ContainerId = "device" };
        Assert.Equal(5, PeripheralIdentityResolver.Proof(windows, hid));
        Assert.Equal(5, PeripheralIdentityResolver.Proof(hid, windows));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(windows, new()));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(windows, hid with { EndpointPath = instance.Replace("03", "04") }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(windows, hid with { BluetoothAddress = "223344556677" }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(windows, hid with { ContainerIsDevice = false }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(windows, hid with { UnitId = "1", UnitScope = "endpoint" }));
    }
}
