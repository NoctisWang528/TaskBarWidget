using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralExtensionCancellationTests
{
    [Theory]
    [InlineData("vendor", true)]
    [InlineData("vendor", false)]
    [InlineData("headset", true)]
    [InlineData("headset", false)]
    [InlineData("airpods", true)]
    [InlineData("airpods", false)]
    public async Task DisablingExtensionRejectsLateBatchAndStopsOldCycle(string extension, bool discovering)
    {
        var block = new Block();
        var slow = new Provider("slow");
        var next = new Provider("next");
        async Task<IReadOnlyList<PeripheralDeviceSnapshot>> Late(CancellationToken token)
        {
            await block.WaitAsync(token);
            return [slow.Sample(99)];
        }
        if (discovering) slow.Discover = Late;
        else slow.Read = (_, token) => Late(token);

        await using var service = new PeripheralBatteryService([slow, next], null);
        var settings = new PeripheralBatterySettings
        {
            VendorExtensionsEnabled = extension == "vendor", HeadsetControlEnabled = extension == "headset",
            AirPodsAdvertisementEnabled = extension == "airpods"
        };
        var leaked = false;
        service.Changed += () => leaked |= service.Snapshot.Devices.Any(d => d.Batteries.Any(b => b.Percentage == 99));
        service.Configure(settings, true, true, false);
        service.Start();
        var old = await block.Entered.Task.WaitAsync(Timeout);
        try
        {
            settings.Mode = "detailed";
            settings.HideDisconnected = true;
            settings.Order = [next.Id, slow.Id];
            service.Configure(settings, true, true, false);
            Assert.False(old.IsCancellationRequested);

            settings.VendorExtensionsEnabled = settings.HeadsetControlEnabled = settings.AirPodsAdvertisementEnabled = false;
            service.Configure(settings, true, true, false);
            Assert.True(old.IsCancellationRequested);
            slow.Discover = null;
            slow.Read = null;
        }
        finally { block.Release.TrySetResult(); }

        await Until(() => next.Reads > 0 && !service.Snapshot.Refreshing);
        Assert.False(leaked);
        Assert.Equal(discovering ? 1 : 2, next.Discoveries);
        Assert.NotEqual(old, next.ReadToken);
        Assert.Equal(1, next.Reads);
        Assert.Equal("detailed", service.Snapshot.Mode);
        Assert.Equal(next.Id, service.Snapshot.Devices[0].Id);
        Assert.Empty(service.Snapshot.Error);
    }

    [Fact]
    public async Task VendorWithdrawalSkipsOldFallbackAndResumesOnlyUnfinishedRefresh()
    {
        var first = new Provider("first");
        var vigil = new Provider("vigil");
        var native = new Provider("native");
        var last = new Provider("last");
        var block = new Block();
        var hid = new Provider("hid")
        {
            Discover = _ => Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([vigil.Device, native.Device]),
            Read = async (settings, token) =>
            {
                var batch = await HidPeripheralBatteryProvider.ReadAssignedAsync(
                    (vigil, new HashSet<string> { vigil.Id }), (native, new HashSet<string> { native.Id }),
                    () => { }, settings, token);
                return batch.Devices;
            }
        };
        await using var service = new PeripheralBatteryService([first, hid, last], null);
        service.Configure(new() { VendorExtensionsEnabled = true }, true, true, false);
        service.Start();
        await Until(() => last.Reads == 1 && !service.Snapshot.Refreshing);
        vigil.Read = async (_, token) => { await block.WaitAsync(token); return [vigil.Sample(99)]; };
        service.Refresh();
        var old = await block.Entered.Task.WaitAsync(Timeout);
        try
        {
            var settings = new PeripheralBatterySettings { VendorExtensionsEnabled = true, HeadsetControlEnabled = true };
            service.Configure(settings, true, true, false);
            Assert.False(old.IsCancellationRequested);
            settings.VendorExtensionsEnabled = false;
            service.Configure(settings, true, true, false);
            Assert.True(old.IsCancellationRequested);
            vigil.Read = null;
        }
        finally { block.Release.TrySetResult(); }

        await Until(() => last.Reads >= 2 && !service.Snapshot.Refreshing);
        Assert.Equal(2, first.Reads);
        Assert.Equal(2, native.Reads);
        Assert.False(native.VendorEnabled);
        Assert.Equal(2, last.Reads);
        Assert.Empty(service.Snapshot.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyLastConsumerWithdrawalStopsPendingDeviceAndReleasesSubscription(bool subscribing)
    {
        var block = new Block();
        var slow = new Provider("slow");
        var kept = new Provider("kept");
        if (subscribing) slow.Subscribe = block.WaitAsync;
        else slow.Read = async (_, token) => { await block.WaitAsync(token); return [slow.Sample(99)]; };
        await using var service = new PeripheralBatteryService([slow, kept], null);
        service.Configure(new(), true, true, false);
        service.SetTaskbarDemand([slow.Id]);
        service.Start();
        var old = await block.Entered.Task.WaitAsync(Timeout);
        try
        {
            service.Configure(new() { CardVisibility = new() { [slow.Id] = false } }, true, true, false);
            Assert.False(old.IsCancellationRequested);
            service.SetTaskbarDemand([]);
            Assert.True(old.IsCancellationRequested);
        }
        finally { block.Release.TrySetResult(); }

        await Until(() => !slow.Subscribed && kept.Reads > 0 && !service.Snapshot.Refreshing);
        Assert.Equal(subscribing ? 0 : 1, slow.Reads);
        Assert.Empty(Assert.Single(service.Snapshot.Devices, d => d.Id == slow.Id).Batteries);
        Assert.True(kept.Subscribed);
        Assert.Equal(1, kept.Discoveries);
        Assert.Equal(1, kept.Reads);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Block
    {
        public readonly TaskCompletionSource<CancellationToken> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult(token);
            return Release.Task.WaitAsync(Timeout); // Deliberately complete even after cancellation.
        }
    }

    private sealed class Provider(string name) : IPeripheralBatteryProvider, IPeripheralBatteryNotifications
    {
        public readonly PeripheralDeviceSnapshot Device = new()
        { Id = PeripheralIdentity.FromKey(name), Name = name, State = "online", CanRead = true };
        public string Id => Device.Id;
        public PeripheralDeviceSnapshot Sample(int value) => Device with
        { UpdatedAt = DateTimeOffset.UnixEpoch.AddMinutes(value), Batteries = [new() { Percentage = value }] };
        public event Action? DevicesChanged { add { } remove { } }
        public event Action<PeripheralDeviceSnapshot>? ReadingChanged { add { } remove { } }
        public Func<CancellationToken, Task<IReadOnlyList<PeripheralDeviceSnapshot>>>? Discover;
        public Func<PeripheralBatterySettings, CancellationToken, Task<IReadOnlyList<PeripheralDeviceSnapshot>>>? Read;
        public Func<CancellationToken, Task>? Subscribe;
        public volatile int Discoveries, Reads;
        public volatile bool Subscribed, VendorEnabled;
        public CancellationToken ReadToken;

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token)
        {
            Discoveries++;
            return Discover?.Invoke(token) ?? Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([Device]);
        }

        public Task SetDemandAsync(IReadOnlySet<string> ids, CancellationToken token)
        {
            Subscribed = ids.Count > 0;
            return Subscribed && Subscribe is not null ? Subscribe(token) : Task.CompletedTask;
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
            PeripheralBatterySettings settings, CancellationToken token)
        {
            ReadToken = token;
            VendorEnabled = settings.VendorExtensionsEnabled;
            Reads++;
            return Read?.Invoke(settings, token) ?? Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([Sample(50)]);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
