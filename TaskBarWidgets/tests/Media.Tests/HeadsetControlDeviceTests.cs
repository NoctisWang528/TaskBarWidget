using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class HeadsetControlDeviceTests
{
    private static WindowsPeripheralNode Receiver(string pair, Guid container) =>
        new("path-" + pair, "Headset", container, null,
            $@"USB\VID_{pair[..4]}&PID_{pair[5..]}\receiver", [], "headset", true, null, false, false, null);

    private static string Output(string pair, string fields) =>
        $"Found 1 supported device(s):\n Corsair [0x{pair[..4]}:0x{pair[5..]}]\nBattery:\n{fields}\n";

    [Theory]
    [InlineData("1b1c:0a64")]
    [InlineData("1b1c:0a3e")]
    [InlineData("1b1c:0a14")]
    [InlineData("1b1c:1b2a")]
    [InlineData("1b1c:0a56")]
    public void CorsairNeedsOneUnclaimedReceiverAndValidOutput(string pair)
    {
        var item = Receiver(pair, Guid.NewGuid());
        var device = Assert.Single(HeadsetControlDevices.Map([item])).Value;
        Assert.Equal(pair, device.Pair);
        Assert.True(HeadsetControlProvider.TransportClaimed(pair, [item.InstanceId]));
        Assert.Empty(HeadsetControlDevices.Map([item, Receiver(pair, Guid.NewGuid())]));
        Assert.Empty(HeadsetControlDevices.Map([item with { Battery = (byte)0 }]));
        var sample = HeadsetControlDevices.Reading(Output(pair, " Status: BATTERY_AVAILABLE\n Level: 0%"), pair, out var disconnected);
        Assert.False(disconnected);
        Assert.Equal(0, sample?.Percentage);
        Assert.Null(sample?.Charging);
        Assert.False(sample?.Estimated);
        var charging = HeadsetControlDevices.Reading(Output(pair, " Status: BATTERY_CHARGING\n Level: 73%"), pair, out _);
        Assert.True(charging?.Charging);
        Assert.Equal(73, charging?.Percentage);
        Assert.Null(HeadsetControlDevices.Reading(Output(pair, " Status: BATTERY_AVAILABLE\n Level: 110%"), pair, out _));
    }

    [Theory]
    [InlineData("1b1c:2a08")] // VOID v2: additional wake and microphone queries
    [InlineData("1b1c:0a97")]
    [InlineData("1b1c:ffff")]
    [InlineData("3329:4b29")] // Maxwell 2: initialization changes a setting
    [InlineData("054c:0ec2")] // INZONE Buds: scalar output loses per-ear values
    public void UnauditedDevicesCannotBeQueriedOrParsed(string pair)
    {
        Assert.Empty(HeadsetControlDevices.Map([Receiver(pair, Guid.NewGuid())]));
        Assert.Null(HeadsetControlDevices.Reading(Output(pair, "Status: BATTERY_AVAILABLE\nLevel: 50%"), pair, out _));
    }

    [Fact]
    public void MultiplePairsInAContainerOrContradictoryOutputRemainAmbiguous()
    {
        var container = Guid.NewGuid();
        Assert.Empty(HeadsetControlDevices.Map([Receiver("046d:0ac4", container), Receiver("046d:0a66", container)]));
        const string pair = "046d:0ac4";
        Assert.Null(HeadsetControlDevices.Reading(Output(pair,
            "Status: BATTERY_AVAILABLE\nLevel: 73%\nLevel: 80%"), pair, out _));
        Assert.Null(HeadsetControlDevices.Reading(Output(pair,
            "Status: BATTERY_AVAILABLE\nStatus: BATTERY_UNAVAILABLE\nLevel: 73%"), pair, out _));
    }
}
