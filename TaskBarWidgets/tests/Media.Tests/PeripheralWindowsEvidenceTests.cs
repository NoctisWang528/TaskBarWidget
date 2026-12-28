using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralWindowsEvidenceTests
{
    private static readonly Guid Container = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private const string Address = "11:22:33:44:55:66";
    private const string HidClass = "{4d1e55b2-f16f-11cf-88cb-001111000030}";

    private static string Instance(int collection) =>
        $@"HID\VID_1234&PID_5678&MI_01&COL{collection:D2}\7&instance&0&0000";

    private static string Interface(int collection) =>
        @"\\?\" + Instance(collection).Replace('\\', '#') + "#" + HidClass;

    private static WindowsPeripheralNode Battery(int collection) => new(Instance(collection), "Synthetic",
        Container, Address, Instance(collection), [], "mouse", true, null, false, false, (byte)0);

    [Fact]
    public void BatteryPathsAreStableAndMatchOnlyTheExactNativeEndpoint()
    {
        var first = Battery(1);
        var second = Battery(2) with { Path = Interface(2), Pnp = false, Address = "112233445566" };
        var aep = first with { Path = "aep", InstanceId = "", Bluetooth = true, Pnp = false, Battery = null };
        var evidence = WindowsPeripheralIdentity.Evidence([aep, second, first]);
        var reversed = WindowsPeripheralIdentity.Evidence([first, second, aep]);

        Assert.Equal(first.Path, evidence.EndpointPath);
        Assert.Equal(evidence.EndpointPath, reversed.EndpointPath);
        Assert.Equal(evidence.AdditionalEndpointPaths, reversed.AdditionalEndpointPaths);
        Assert.Equal(PeripheralIdentityResolver.NormalizeEndpointPath(second.Path),
            PeripheralIdentityResolver.NormalizeEndpointPath(Assert.Single(evidence.AdditionalEndpointPaths)));

        var native = new PeripheralIdentityEvidence { EndpointPath = Interface(2), ContainerIsDevice = true };
        Assert.Equal(5, PeripheralIdentityResolver.Proof(evidence, native));
        Assert.Equal(5, PeripheralIdentityResolver.Proof(native with { EndpointPath = Instance(2) }, reversed));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, native with { EndpointPath = Interface(3) }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, native with { EndpointPath = Interface(2).Replace("MI_01", "MI_02") }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, native with { EndpointPath = Instance(2).Replace("instance", "other") }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, native with { BluetoothAddress = "223344556677" }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, native with { UnitScope = "endpoint", UnitId = "1" }));
    }

    [Fact]
    public void DuplicateSpellingsDoNotConsumeTheSevenExtraSlots()
    {
        var nodes = Enumerable.Range(1, 12).SelectMany(i => new[]
        {
            Battery(i), Battery(i) with { Path = Interface(i), InstanceId = Instance(i).ToLowerInvariant() }
        }).ToArray();
        var evidence = WindowsPeripheralIdentity.Evidence(nodes);
        var reversed = WindowsPeripheralIdentity.Evidence(nodes.Reverse().ToArray());
        Assert.Equal(Instance(1), evidence.EndpointPath);
        Assert.Equal(Enumerable.Range(2, 7).Select(Instance).ToArray(), evidence.AdditionalEndpointPaths);
        Assert.Equal(evidence.AdditionalEndpointPaths, reversed.AdditionalEndpointPaths);
    }

    [Fact]
    public void UsbBatteryCanAttestItsOwnInstanceButNotAnotherDeviceOnItsReceiver()
    {
        var battery = Battery(1) with { Path = "battery-property", Address = null };
        var sibling = Battery(2) with { Path = "second-property", Address = null };
        var receiver = Battery(3) with { Address = null, Battery = null, Pnp = false, Path = Interface(3) };
        var evidence = WindowsPeripheralIdentity.Evidence([receiver, sibling, battery]);
        Assert.Equal(battery.Path, evidence.EndpointPath);
        Assert.Equal(battery.InstanceId, Assert.Single(evidence.AdditionalEndpointPaths));
        Assert.False(evidence.ContainerIsDevice);
        Assert.Equal("", evidence.BluetoothAddress);
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Interface(2) }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Interface(3) }));
        var bare = WindowsPeripheralIdentity.Evidence([receiver]);
        Assert.False(bare.ContainerIsDevice);
        Assert.Empty(bare.AdditionalEndpointPaths);
        Assert.Empty(bare.EndpointPath);
    }

    [Fact]
    public void UsbInterfaceRequiresTheExactBatteryInstanceEvenWhenTheContainerMatches()
    {
        var battery = Battery(1) with { Path = "0-property", Address = null };
        var same = battery with { Path = Interface(2), InstanceId = Instance(1).ToLowerInvariant(), Pnp = false };
        var other = same with { Path = Interface(3), InstanceId = Instance(1).Replace("instance", "other") };
        var ancillary = same with { Path = Interface(4), Battery = null };
        var evidence = WindowsPeripheralIdentity.Evidence([ancillary, other, same, battery]);
        Assert.Equal(new[] { Instance(1), Interface(2) }, evidence.AdditionalEndpointPaths);
        Assert.False(evidence.ContainerIsDevice);
        Assert.Equal(5, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Instance(2), ContainerIsDevice = true }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Instance(3) }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Instance(4) }));
    }

    [Fact]
    public void BluetoothFallbackDoesNotAdoptTheReceiversHidInterface()
    {
        var receiver = Battery(1) with { Address = null, Battery = null, Path = Interface(1), Pnp = false };
        var aep = receiver with { Bluetooth = true, BluetoothLE = true, BatteryProfile = true, Path = "ble", InstanceId = "" };
        var evidence = WindowsPeripheralIdentity.Evidence([receiver, aep, Battery(2) with { Address = null }]);
        Assert.True(evidence.ContainerIsDevice);
        Assert.Equal(aep.Path, evidence.EndpointPath);
        Assert.Empty(evidence.AdditionalEndpointPaths);
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Instance(1) }));
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Instance(2) }));
    }

    [Fact]
    public void SharedContainerDoesNotLendAnAddressToAnUnrelatedBatteryPath()
    {
        var first = Battery(1);
        var second = Battery(2) with { Address = "223344556677" };
        var unknown = Battery(3) with { Address = null };
        var grouped = WindowsPeripheralBatteryProvider.Groups([first, unknown]);
        var evidence = WindowsPeripheralIdentity.Evidence(Assert.Single(grouped).Value);
        Assert.Equal(first.Path, evidence.EndpointPath);
        Assert.Empty(evidence.AdditionalEndpointPaths);
        Assert.Equal(0, PeripheralIdentityResolver.Proof(evidence, new() { EndpointPath = Interface(3) }));

        var conflict = WindowsPeripheralIdentity.Evidence([first, second, unknown]);
        Assert.Empty(conflict.BluetoothAddress);
        Assert.Empty(conflict.EndpointPath);
        Assert.Empty(conflict.AdditionalEndpointPaths);
        Assert.False(conflict.ContainerIsDevice);
    }

    [Fact]
    public void MissingOrMaskedAddressesCannotIdentifyAPresentUsbBattery()
    {
        var usb = Battery(1) with { Address = null };
        var missing = Battery(2) with { Present = false, Bluetooth = true, Pnp = false };
        var masked = Battery(3) with { Address = "FF:FF:FF:FF:FF:FF", Battery = null };
        WindowsPeripheralNode[] nodes = [missing, masked, usb];
        Assert.Equal("container:" + Container.ToString("D"), WindowsPeripheralIdentity.KeySelector(nodes)(usb));
        var evidence = WindowsPeripheralIdentity.Evidence(nodes);
        Assert.Equal(usb.Path, evidence.EndpointPath);
        Assert.Empty(evidence.BluetoothAddress);
        Assert.Empty(evidence.AdditionalEndpointPaths);
        Assert.False(evidence.ContainerIsDevice);
    }

    [Fact]
    public void RejectsAncillaryNodesInvalidBatteryAndIncompleteOrOversizedPaths()
    {
        var primary = Battery(1) with { Path = "0-bas", InstanceId = "", Battery = null, BatteryService = true };
        var limit = Instance(2).PadRight(1024, 'a');
        var evidence = WindowsPeripheralIdentity.Evidence([
            primary, Battery(2) with { Path = "property", InstanceId = limit },
            Battery(3) with { Battery = null, Pnp = false, Path = Interface(3) },
            Battery(4) with { Battery = 255 }, Battery(5) with { Connected = false },
            Battery(6) with { Present = false }, Battery(7) with { Address = null },
            Battery(8) with { Path = @"USB\VID_1234&PID_5678\receiver", InstanceId = limit + "a" },
            Battery(9) with { Path = @"HID\VID_1234&PID_5678", InstanceId = @"HID\device\" },
            Battery(10) with { Path = Interface(10).Replace(HidClass, Container.ToString("B")), InstanceId = "" }
        ]);
        Assert.Equal(primary.Path, evidence.EndpointPath);
        Assert.Equal(limit, Assert.Single(evidence.AdditionalEndpointPaths));
    }
}
