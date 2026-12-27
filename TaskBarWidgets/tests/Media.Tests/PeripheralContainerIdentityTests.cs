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
