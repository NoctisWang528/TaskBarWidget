using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralCategoryTests
{
    [Theory]
    [InlineData("Frog Keyboard", "", "", "")]
    [InlineData("ROGUE", "", "", "")]
    [InlineData("SuperAirPods", "", "", "")]
    [InlineData("Blazer RazerX", "", "", "")]
    [InlineData("ROG_Ace", "", "", "asusrog")]
    [InlineData("Logi Options", "", "", "logitech")]
    [InlineData("K380", "", "hidpp10", "logitech")]
    [InlineData("ROG", @"HID\VID_046D&PID_0112", "", "logitech")]
    [InlineData("AirPods Pro", "", "", "apple")]
    [InlineData("Studio", "", "apple-ble-proximity", "")]
    [InlineData("Powerbeats3", "", "apple-ble-proximity", "beats")]
    [InlineData("BeatsX", "", "apple-ble-proximity", "beats")]
    [InlineData("Razer", "|vid=046d|pid=abcd|", "", "logitech")]
    [InlineData("Mi", @"HID\VID_046DA&PID_0112", "", "")]
    [InlineData("罗技鼠标", "", "", "logitech")]
    public void BrandUsesHardwareBeforeBoundedNameTokens(string name, string identity, string source, string expected) =>
        Assert.Equal(expected, PeripheralIdentity.Brand(name, identity, source));

    private const string MediaClass = "4d36e96c-e325-11ce-bfc1-08002be10318";

    [Theory]
    [InlineData("Audio.Speakers.Wireless", "speaker")]
    [InlineData("Input.Digitizer.Touchpad", "touchpad")]
    [InlineData("Input.Digitizer.Pen", "pen")]
    [InlineData("Input.Remote", "remote")]
    [InlineData("Input.RemoteControl", "remote")]
    [InlineData("Wearable.Watch", "watch")]
    [InlineData("Tablet.Slate", "tablet")]
    [InlineData("Audio.Microphone", "microphone")]
    [InlineData("Audio.Headphone", "headset")]
    [InlineData("Communication.Headset.Bluetooth", "headset")]
    [InlineData("Input.Mouse", "mouse")]
    [InlineData("Input.Keyboard", "keyboard")]
    [InlineData("Input.Gaming.Gamepad", "gamepad")]
    public void ExplicitCategoriesClassifyDevices(string category, string expected) =>
        Assert.Equal(expected, Kind("Opaque device", category));

    [Theory]
    [InlineData("Living Room Speaker", "speaker")]
    [InlineData("Precision Touchpad", "touchpad")]
    [InlineData("Surface Pen", "pen")]
    [InlineData("Wireless Remote Control", "remote")]
    [InlineData("Galaxy Watch 6", "watch")]
    [InlineData("Android Tablet", "tablet")]
    [InlineData("Wireless Microphone", "microphone")]
    [InlineData("Mic2 RX", "microphone")]
    [InlineData("Galaxy Buds2 Pro", "earbuds")]
    [InlineData("AirPods Max USB-C", "headset")]
    [InlineData("AirPods Pro 2", "earbuds")]
    [InlineData("无线键盘", "keyboard")]
    [InlineData("无线鼠标", "mouse")]
    [InlineData("Sony WH-1000XM5 Headphones", "headset")]
    [InlineData("蓝牙音箱", "speaker")]
    [InlineData("触控板", "touchpad")]
    [InlineData("手写笔", "pen")]
    [InlineData("遥控器", "remote")]
    [InlineData("智能手表", "watch")]
    [InlineData("平板电脑", "tablet")]
    [InlineData("无线麦克风", "microphone")]
    public void ExplicitNamesClassifyDevices(string name, string expected) =>
        Assert.Equal(expected, Kind(name));

    [Theory]
    [InlineData("Realtek(R) Audio", "Audio")]
    [InlineData("USB Audio Device", "Audio")]
    [InlineData("Open", "Audio.Open")]
    [InlineData("Spend Manager", "Open")]
    [InlineData("Dynamic", "Audio")]
    [InlineData("Mechanical", "Audio")]
    [InlineData("Watchdog", "Wearable")]
    [InlineData("Stopwatch", "Other")]
    [InlineData("Tabletop", "Other")]
    [InlineData("Remote Desktop Adapter", "Network.Remote")]
    public void FragmentSpellingAndGenericAudioStayUnknown(string name, string category) =>
        Assert.Equal("unknown", Kind(name, category, MediaClass));

    [Theory]
    [InlineData("Headphones", "Audio.Headphone", "headset")]
    [InlineData("Earphones", "Audio", "headset")]
    [InlineData("Microphone", "Audio.Microphone", "microphone")]
    [InlineData("Speakerphone", "Audio", "speaker")]
    [InlineData("Headset Microphone", "Audio", "headset")]
    [InlineData("Phone", "Communication.Phone", "phone")]
    [InlineData("Phone Remote", "Communication.Phone Input.Remote", "phone")]
    [InlineData("Phone Remote", "Input.Remote Communication.Phone", "phone")]
    [InlineData("Pen Tablet", "Input.Digitizer", "tablet")]
    [InlineData("Tablet Pen", "Input.Digitizer", "pen")]
    public void ConflictingAudioPhoneAndDigitizerWordsResolveConservatively(
        string name, string category, string expected) =>
        Assert.Equal(expected, Kind(name, category));

    [Theory]
    [InlineData("Opaque", "Audio", 4u, 0u, "unknown")]
    [InlineData("Opaque", "Audio", 4u, 1u, "headset")]
    [InlineData("Opaque", "Audio", 4u, 2u, "headset")]
    [InlineData("Opaque", "Audio", 4u, 4u, "microphone")]
    [InlineData("Opaque", "Audio", 4u, 5u, "speaker")]
    [InlineData("Opaque", "Audio", 4u, 6u, "headset")]
    [InlineData("Opaque", "", 5u, 3u, "remote")]
    [InlineData("Opaque", "", 5u, 5u, "tablet")]
    [InlineData("Opaque", "", 5u, 7u, "pen")]
    [InlineData("Opaque", "", 5u, 0x27u, "pen")]
    [InlineData("Opaque", "", 5u, 0x13u, "remote")]
    [InlineData("Opaque", "", 7u, 1u, "watch")]
    [InlineData("Opaque", "", 2u, 0u, "phone")]
    public void BluetoothClassOnlyClaimsExplicitSubtypes(string name, string category,
        uint major, uint minor, string expected) =>
        Assert.Equal(expected, Kind(name, category, "", major, minor));

    [Fact]
    public void NameRefinesOnlyAmbiguousOrGenericInputKinds()
    {
        Assert.Equal("touchpad", Kind("Precision Touchpad", "Input.Mouse"));
        Assert.Equal("pen", Kind("Surface Pen", "", "4d36e96f-e325-11ce-bfc1-08002be10318"));
        Assert.Equal("speaker", Kind("Living Room Speaker", "Audio", "", 4, 6));
        Assert.Equal("headset", Kind("Headphones", "Audio.Headphone"));
        Assert.Equal("phone", Kind("Headphones", "Communication.Phone", "", 2, 0));
    }

    [Theory]
    [InlineData("mouse", "touchpad", "touchpad")]
    [InlineData("mouse", "pen", "pen")]
    [InlineData("keyboard", "remote", "remote")]
    [InlineData("keyboard", "mouse", "mouse")]
    [InlineData("microphone", "headset", "headset")]
    [InlineData("microphone", "speaker", "speaker")]
    public async Task GroupPriorityIsDeterministicAndKeepsStableId(string first, string second, string expected)
    {
        var container = Guid.Parse("67119d37-4a63-4c1f-9ef8-43698385c9b3");
        var nodes = new[] { Node(first, container, (byte)50), Node(second, container, (byte)50) };
        var direct = Assert.Single(await Discover(nodes));
        var reversed = Assert.Single(await Discover(nodes.Reverse().ToArray()));
        Assert.Equal(expected, direct.Kind);
        Assert.Equal(direct.Id, reversed.Id);
        Assert.Equal(PeripheralIdentity.FromKey("container:" + container.ToString("D")), direct.Id);
    }

    [Fact]
    public async Task AddressedEndpointKindTakesPriorityOverInputSibling()
    {
        var container = Guid.NewGuid();
        var endpoint = Node("earbuds", container, null, true, true, false) with { Address = "A1B2C3D4E5F6" };
        var input = Node("mouse", container, (byte)60);
        var found = Assert.Single(await Discover(endpoint, input));
        Assert.Equal("earbuds", found.Kind);
        Assert.Equal(PeripheralIdentity.FromKey("bluetooth:a1b2c3d4e5f6"), found.Id);
    }

    [Theory]
    [InlineData("speaker")]
    [InlineData("touchpad")]
    [InlineData("remote")]
    [InlineData("watch")]
    [InlineData("tablet")]
    [InlineData("microphone")]
    public async Task NewInputKindsDoNotBecomeCandidatesWithoutBatteryEvidence(string kind)
    {
        var node = Node(kind, Guid.NewGuid(), null, true, true, false);
        Assert.Empty(await Discover(node));
    }

    [Theory]
    [InlineData("Precision Touchpad", "Input.Mouse", "touchpad", true)]
    [InlineData("Living Room Speaker", "Audio.Headphone", "speaker", true)]
    [InlineData("Microphone", "Audio.Microphone", "microphone", true)]
    [InlineData("Surface Pen", "Other", "pen", false)]
    [InlineData("Gamepad", "Other", "gamepad", false)]
    public async Task DisplayHintsCannotChangeBatteryEligibility(string name, string category, string kind, bool expected)
    {
        var result = WindowsPeripheralKind.Classify(name, category, null);
        Assert.Equal(kind, result.Kind);
        Assert.Equal(expected, result.BatteryProfile);
        var node = Node(kind, Guid.NewGuid(), null, true, true, false) with { BatteryProfile = result.BatteryProfile };
        Assert.Equal(expected, (await Discover(node)).Any());
        Assert.False(WindowsPeripheralCatalog.Same(node, node with { BatteryProfile = !result.BatteryProfile }));
    }

    [Fact]
    public void TouchpadRetainsTheMouseSetupClassBatteryProfile()
    {
        var result = WindowsPeripheralKind.Classify("Trackpad", "Input.Touchpad", "{4D36E96F-E325-11CE-BFC1-08002BE10318}");
        Assert.Equal(("touchpad", true), result);
    }

    [Fact]
    public async Task AddressedPhoneWithoutContainerDoesNotLeakThroughItsService()
    {
        var phone = Node("phone", Guid.Empty, (byte)70, true, true, false) with { Address = "1234567890AB" };
        var service = phone with { Path = "phone-bas", Kind = "unknown", BatteryService = true };
        Assert.Empty(await Discover(phone, service));
        Assert.Empty(WindowsPeripheralBatteryProvider.Groups([service, phone]));
    }

    [Fact]
    public async Task TrustedBatteryEvidenceStillAllowsNewKinds()
    {
        var found = Assert.Single(await Discover(Node("touchpad", Guid.NewGuid(), (byte)45)));
        Assert.Equal("touchpad", found.Kind);
        Assert.True(found.CanRead);
    }

    [Fact]
    public async Task PhoneFilteringAndGenericInputFilteringRemain()
    {
        var phoneContainer = Guid.NewGuid();
        var goodContainer = Guid.NewGuid();
        var phone = Node("phone", phoneContainer, (byte)80, true, true, false);
        var phoneSibling = phone with
        {
            Path = "phone-bas", Kind = "unknown", Battery = null, BatteryService = true
        };
        var good = Node("touchpad", goodContainer, (byte)60);
        var virtualSpeaker = Node("speaker", Guid.NewGuid()) with { InstanceId = @"SWD\VIRTUAL\speaker" };
        var genericInput = Node("keyboard", Guid.NewGuid());
        Assert.False(WindowsPeripheralCatalog.Relevant(virtualSpeaker));
        var found = Assert.Single(await Discover(phone, phoneSibling, good, virtualSpeaker, genericInput));
        Assert.Equal("touchpad", found.Kind);
        Assert.Equal(PeripheralIdentity.FromKey("container:" + goodContainer.ToString("D")), found.Id);
    }

    private static string Kind(string? name, string? category = "", string? deviceClass = "",
        uint major = 0, uint minor = 0) =>
        WindowsPeripheralKind.Classify(name, category, deviceClass, major, minor).Kind;

    private static WindowsPeripheralNode Node(string kind, Guid container, object? battery = null,
        bool bluetooth = false, bool le = false, bool pnp = true) =>
        new($"{kind}-{Guid.NewGuid():N}", $"Synthetic {kind}", container, null,
            $@"HID\VID_0001&PID_{Guid.NewGuid():N}\INSTANCE", [], kind, true, true, le, bluetooth, battery, pnp);

    private static async Task<IReadOnlyList<PeripheralDeviceSnapshot>> Discover(
        params WindowsPeripheralNode[] nodes)
    {
        var catalog = new Catalog { Snapshot = nodes };
        await using var provider = new WindowsPeripheralBatteryProvider(catalog);
        return await provider.DiscoverAsync(default);
    }

    private sealed class Catalog : IWindowsPeripheralCatalog
    {
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<WindowsPeripheralNode> Snapshot { get; set; } = [];
        public Task<IReadOnlyList<WindowsPeripheralNode>> GetAsync(CancellationToken token) =>
            Task.FromResult(Snapshot);
        public Task StopAsync() => Task.CompletedTask;
    }
}
