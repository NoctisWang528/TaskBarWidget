using System.IO;
using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class HidProviderIsolationTests
{
    private static PeripheralDeviceSnapshot Device(string name) => new()
    {
        Id = PeripheralIdentity.FromKey("synthetic:" + name), Name = name,
        State = "online", CanRead = true, Source = name
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyFailedChannelKeepsOldSampleAndBacksOff(bool failVigil)
    {
        var clock = new ManualClock();
        var vigil = Device("vigil");
        var native = Device("native");
        var failed = failVigil ? vigil : native;
        var healthy = failVigil ? native : vigil;
        var calls = new List<string>();
        Provider Reader(PeripheralDeviceSnapshot device) => new([device], (ids, _) =>
        {
            calls.Add(device.Name + ":" + string.Join(",", ids));
            if (device == failed && clock.Minute is 1 or 2) throw new IOException("synthetic");
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([device with
            {
                UpdatedAt = clock.GetUtcNow(), Batteries = [new() { Percentage = clock.Minute }]
            }]);
        });
        var first = Reader(vigil);
        var second = Reader(native);
        var aggregate = new Provider([vigil, native], async (ids, token) =>
        {
            var batch = await HidPeripheralBatteryProvider.ReadAssignedAsync(
                (first, ids.Where(id => id == vigil.Id).ToHashSet()),
                (second, ids.Where(id => id == native.Id).ToHashSet()), () => calls.Add("exclude"), new(), token);
            return batch.Devices;
        });
        await using var service = new PeripheralBatteryService([aggregate], null, clock);
        PeripheralDeviceSnapshot Current(PeripheralDeviceSnapshot device) =>
            service.Snapshot.Devices.Single(d => d.Id == device.Id);
        async Task Poll(int minute)
        {
            calls.Clear();
            clock.Minute = minute;
            service.Configure(new(), true, true, false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (aggregate.Reads < minute + 1 || service.Snapshot.Refreshing)
                await Task.Delay(10, timeout.Token);
            Assert.False(Current(healthy).Stale);
            Assert.Equal(minute, Assert.Single(Current(healthy).Batteries).Percentage);
        }

        service.Start();
        await Poll(0);
        var last = Current(failed).UpdatedAt;
        await Poll(1);
        Assert.Equal(new[] { "vigil:" + vigil.Id, "exclude", "native:" + native.Id }, calls);
        await Poll(2);
        await Poll(3);
        Assert.Equal(3, (failVigil ? first : second).Reads);
        Assert.Equal(4, (failVigil ? second : first).Reads);
        var stale = Current(failed);
        Assert.True(stale.Stale);
        Assert.Equal("unavailable", stale.State);
        Assert.Equal(0, Assert.Single(stale.Batteries).Percentage);
        Assert.Equal(last, stale.UpdatedAt);

        await Poll(4);
        Assert.False(Current(failed).Stale);
        Assert.Equal(4, Assert.Single(Current(failed).Batteries).Percentage);
        Assert.Equal(1, aggregate.Discoveries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationStopsTheBatchEvenAfterASuccessfulRead(bool cancelVigil)
    {
        using var stop = new CancellationTokenSource();
        var device = Device("vigil");
        Provider Reader(bool cancel) => new([], (_, token) =>
        {
            if (cancel) stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([device]);
        });
        var first = Reader(cancelVigil);
        var second = Reader(!cancelVigil);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HidPeripheralBatteryProvider.ReadAssignedAsync(
            (first, new HashSet<string> { device.Id }), (second, new HashSet<string> { Device("native").Id }),
            () => { }, new(), stop.Token));
        Assert.Equal(cancelVigil ? 0 : 1, second.Reads);
    }

    private sealed class ManualClock : TimeProvider
    {
        public volatile int Minute;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMinutes(Minute);
    }

    private sealed class Provider(PeripheralDeviceSnapshot[] devices,
        Func<IReadOnlySet<string>, CancellationToken, Task<IReadOnlyList<PeripheralDeviceSnapshot>>> read)
        : IPeripheralBatteryProvider
    {
        public volatile int Discoveries, Reads;
        public event Action? DevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Discoveries);
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(devices);
        }
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
            PeripheralBatterySettings settings, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            return read(ids, token);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
