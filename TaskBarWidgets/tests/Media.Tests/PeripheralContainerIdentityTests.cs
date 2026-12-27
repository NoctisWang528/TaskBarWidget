using TaskBarWidgets.Media.Peripherals;
using Xunit;
using Endpoint = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Endpoint;
using Observation = TaskBarWidgets.Media.Peripherals.PeripheralIdentityResolver.Observation;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralContainerIdentityTests
{
    private const string Container = "abcdef01-2345-4678-9abc-def012345678";
    private const string Braced = "{" + Container + "}";
    private const string Zero = "00000000-0000-0000-0000-000000000000";

    private static PeripheralIdentityEvidence Device(string container) =>
        new() { ContainerId = container, ContainerIsDevice = true };

    // Native and VigilWatt share a provider but retain separate query endpoints.
    private static Observation Hid(string key, string container)
    {
        var id = PeripheralIdentity.FromKey(key);
        return new(new(1, id), new() { Id = id, Name = "Synthetic HID",
            Identity = Device(container) with { EndpointPath = key } });
    }

    private static Observation Bluetooth(int provider, string key, string container, string address)
    {
        var id = PeripheralIdentity.FromKey(key);
        return new(new(provider, id), new() { Id = id, Name = "Synthetic Bluetooth",
            Identity = Device(container) with { BluetoothAddress = address } });
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 0, true)]
    [InlineData(0, 2, false)]
    [InlineData(2, 0, true)]
    public void SharedContainerCannotAssignNativeHidToEitherAddress(int firstProvider, int secondProvider, bool reverse)
    {
        var first = Bluetooth(firstProvider, "bt-a", Container, "11:22:33:44:55:66");
        var second = Bluetooth(secondProvider, "bt-b", " ABCDEF01-2345-4678-9ABC-DEF012345678 ", "223344556677");
        var native = Hid("native-interface", Braced);
        var resolver = new PeripheralIdentityResolver();

        var routes = resolver.ResolveBatch(reverse ? [second, native, first] : [first, native, second],
            new Dictionary<string, PeripheralIdentityEvidence[]>(), new Dictionary<Endpoint, string>(),
            new(), new HashSet<string> { native.Endpoint.Id });

        Assert.Equal(3, routes.Count);
        Assert.Equal(first.Endpoint.Id, routes[first.Endpoint]);
        Assert.Equal(second.Endpoint.Id, routes[second.Endpoint]);
        Assert.Equal(native.Endpoint.Id, routes[native.Endpoint]);
        Assert.Empty(resolver.Aliases);
    }

    [Fact]
    public void OneAddressAcrossProvidersStillAllowsFallbackWhenAnotherContainerIsShared()
    {
        var first = Bluetooth(0, "bt-a", Container, "AA:BB:CC:DD:EE:12");
        var second = Bluetooth(2, "bt-b", Braced, "aabbccddee12");
        var native = Hid("native-interface", Braced);
        const string shared = "abcdef01-2345-4678-9abc-def012345679";
        var otherA = Bluetooth(0, "other-a", shared, "112233445566");
        var otherB = Bluetooth(0, "other-b", shared, "223344556677");
        var resolver = new PeripheralIdentityResolver();

        var routes = resolver.ResolveBatch([first, native, second, otherA, otherB],
            new Dictionary<string, PeripheralIdentityEvidence[]>(), new Dictionary<Endpoint, string>(),
            new(), new HashSet<string> { native.Endpoint.Id });

        Assert.Equal(native.Endpoint.Id, routes[first.Endpoint]);
        Assert.Equal(native.Endpoint.Id, routes[second.Endpoint]);
        Assert.Equal(native.Endpoint.Id, routes[native.Endpoint]);
        Assert.Equal(otherA.Endpoint.Id, routes[otherA.Endpoint]);
        Assert.Equal(otherB.Endpoint.Id, routes[otherB.Endpoint]);
        Assert.Contains(resolver.Decisions, d => d.Merged && d.Reason == "deviceContainer");
    }

    [Theory]
    [InlineData("")]
    [InlineData(Container)]
    public void CachedConflictBlocksOnlyContainerFallbackAndKeepsAddressMatch(string currentContainer)
    {
        var selected = PeripheralIdentity.FromKey("cached-bt");
        var legacy = PeripheralIdentity.FromKey("legacy-bt");
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>
        {
            [selected] = [Device(Braced) with { BluetoothAddress = "112233445566" }]
        };
        var returning = Bluetooth(0, "bt-a", currentContainer, "11:22:33:44:55:66");
        var other = Bluetooth(2, "bt-b", Container, "223344556677");
        var native = Hid("native-interface", Braced);
        var resolver = new PeripheralIdentityResolver();
        resolver.LoadAliases(new Dictionary<string, string> { [legacy] = returning.Endpoint.Id });

        var routes = resolver.ResolveBatch([native, other, returning], history, new Dictionary<Endpoint, string>(),
            new() { Order = [returning.Endpoint.Id] }, new HashSet<string> { selected });

        Assert.Equal(selected, routes[returning.Endpoint]);
        Assert.Equal(selected, resolver.ResolveId(legacy));
        Assert.Equal(other.Endpoint.Id, routes[other.Endpoint]);
        Assert.Equal(native.Endpoint.Id, routes[native.Endpoint]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeAndVigilWattKeepSelectedIdentityAcrossDiscoveryAndHistory(bool historical)
    {
        var native = Hid("native-interface", Braced);
        var vigil = Hid("vigil-interface", Container);
        var legacy = PeripheralIdentity.FromKey("old-vigil");
        var resolver = new PeripheralIdentityResolver();
        resolver.LoadAliases(new Dictionary<string, string> { [legacy] = vigil.Endpoint.Id });
        var history = new Dictionary<string, PeripheralIdentityEvidence[]>();
        if (historical) history[native.Endpoint.Id] = [native.Device.Identity!];

        var routes = resolver.ResolveBatch(historical ? [vigil] : [native, vigil], history,
            new Dictionary<Endpoint, string>(), new(), new HashSet<string> { native.Endpoint.Id });

        Assert.Equal(historical ? 1 : 2, routes.Count);
        if (!historical) Assert.Equal(native.Endpoint.Id, routes[native.Endpoint]);
        Assert.Equal(native.Endpoint.Id, routes[vigil.Endpoint]);
        Assert.Equal(native.Endpoint.Id, resolver.ResolveId(vigil.Endpoint.Id));
        Assert.Equal(native.Endpoint.Id, resolver.ResolveId(legacy));
        Assert.Contains(resolver.Decisions, d => d.Merged && d.Reason == "deviceContainer");
    }

    [Theory]
    [InlineData(Braced, " ABCDEF01-2345-4678-9ABC-DEF012345678 ", 1)]
    [InlineData(Braced, "abcdef01-2345-4678-9abc-def012345679", 0)]
    [InlineData(" opaque-id ", "OPAQUE-ID", 1)]
    [InlineData("{opaque-id}", "opaque-id", 0)]
    [InlineData("{" + Container, Container, 0)]
    [InlineData(null, null, 0)]
    [InlineData("", " ", 0)]
    [InlineData(Zero, Zero, 0)]
    [InlineData("{" + Zero + "}", Zero, 0)]
    public void OnlyNonEmptyGuidsCompareByValue(string? left, string? right, int expected)
    {
        Assert.Equal(expected, PeripheralIdentityResolver.Proof(Device(left!), Device(right!)));
        Assert.Equal(expected, PeripheralIdentityResolver.Proof(Device(right!), Device(left!)));
    }

    [Fact]
    public void EquivalentGuidCannotOverrideReceiverScopeSlotsOrConflicts()
    {
        var a = Device(Braced);
        var b = Device(Container);
        Assert.Equal(0, PeripheralIdentityResolver.Proof(a with { ContainerIsDevice = false }, b));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(a, b with { ContainerIsDevice = false }));
        var slot = a with { UnitScope = "endpoint", UnitId = "1", EndpointPath = "receiver" };
        Assert.Equal(0, PeripheralIdentityResolver.Proof(slot, b));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(slot, slot with { ContainerId = Container, UnitId = "2" }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(a with { SerialScope = "usb", UniqueSerial = "first" },
            b with { SerialScope = "usb", UniqueSerial = "second" }));
    }
}
