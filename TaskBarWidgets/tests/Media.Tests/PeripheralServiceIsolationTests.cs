using System.IO;
using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralServiceIsolationTests
{
    [Fact]
    public async Task FailedSubscriptionAndSuspendPreservePollingBeforeAndAfterAndAllowRefresh()
    {
        var first = new FakeProvider("first");
        var polling = new FakeProvider("polling") { Demand = _ => throw new IOException("synthetic detail") };
        var idle = new FakeProvider("idle") { FailSuspend = true };
        var last = new FakeProvider("last");
        await using var service = new PeripheralBatteryService([first, polling, idle, last], null);
        service.SetTaskbarDemand([first.Id, polling.Id, last.Id]);
        service.Start();

        await Until(() => last.ReadCalls == 1 && !service.Snapshot.Refreshing);
        var snapshot = service.Snapshot;
        Assert.Contains(nameof(IOException), snapshot.Error);
        Assert.Contains(nameof(InvalidOperationException), snapshot.Error);
        Assert.DoesNotContain("synthetic detail", snapshot.Error);
        Assert.Equal(0, idle.ReadCalls);
        foreach (var provider in new[] { first, polling, last })
        {
            var device = Assert.Single(snapshot.Devices, d => d.Id == provider.Id);
            Assert.Equal(51, Assert.Single(device.Batteries).Percentage);
            Assert.False(device.Stale);
        }

        polling.Demand = null;
        idle.FailSuspend = false;
        service.Refresh();
        await Until(() => last.ReadCalls == 2 && !service.Snapshot.Refreshing);
        Assert.Empty(service.Snapshot.Error);
        Assert.Equal(2, polling.ReadCalls);
    }

    [Fact]
    public async Task NotificationDeadlineDoesNotCancelOtherProviders()
    {
        var timedOut = new FakeProvider("deadline") { Demand = _ => throw new TaskCanceledException("provider timeout") };
        var last = new FakeProvider("last");
        await using var service = new PeripheralBatteryService([timedOut, last], null);
        service.SetSettingsActive(true);
        service.Start();
        await Until(() => last.ReadCalls == 1 && !service.Snapshot.Refreshing);
        Assert.Contains(nameof(TaskCanceledException), service.Snapshot.Error);
        Assert.Equal(1, timedOut.ReadCalls);
    }

    [Fact]
    public async Task FailedCleanupStillClearsAndSuspendsOtherSourcesAndCanResume()
    {
        var failing = new FakeProvider("failing") { FailClear = true, FailSuspend = true };
        var other = new FakeProvider("other");
        await using var service = new PeripheralBatteryService([failing, other], null);
        service.SetSettingsActive(true);
        service.Start();
        await Until(() => other.ReadCalls == 1 && !service.Snapshot.Refreshing);
        service.SetSettingsActive(false);
        await Until(() => other.Cleared && other.Suspended && service.Snapshot.Error.Contains(nameof(TimeoutException)));
        Assert.Contains(nameof(InvalidOperationException), service.Snapshot.Error);

        service.SetSettingsActive(true);
        await Until(() => other.ReadCalls == 2 && !service.Snapshot.Refreshing);
        Assert.Equal(2, failing.ReadCalls);
        Assert.Empty(service.Snapshot.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSubscriptionCancelsOnWithdrawalOrShutdownAndReleasesProviders(bool withdraw)
    {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new FakeProvider("pending")
        {
            Demand = token => { entered.TrySetResult(token); return Task.Delay(Timeout.Infinite, token); }
        };
        var other = new FakeProvider("other");
        await using var service = new PeripheralBatteryService([pending, other], null);
        service.SetSettingsActive(true);
        service.Start();
        var pendingToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (withdraw)
        {
            service.SetSettingsActive(false);
            await Until(() => other.Cleared && !service.Snapshot.Refreshing);
            Assert.Empty(service.Snapshot.Error);
            Assert.Equal(0, pending.ReadCalls);
            Assert.Equal(0, other.ReadCalls);
            pending.Demand = null;
            service.SetSettingsActive(true);
            await Until(() => other.ReadCalls == 1 && !service.Snapshot.Refreshing);
        }
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pendingToken.IsCancellationRequested);
        Assert.True(pending.Released && other.Released);
        Assert.Equal(withdraw ? 1 : 0, pending.ReadCalls);
    }

    [Fact]
    public async Task FatalSubscriptionFailurePropagatesAfterProviderRelease()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = new FakeProvider("failing")
        {
            Demand = _ => { entered.TrySetResult(); throw new OutOfMemoryException("synthetic"); }
        };
        var other = new FakeProvider("other");
        await using var service = new PeripheralBatteryService([failing, other], null);
        service.SetSettingsActive(true);
        service.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<OutOfMemoryException>(() => service.DisposeAsync().AsTask());
        Assert.True(failing.Released && other.Released);
        Assert.Equal(0, other.ReadCalls);
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class FakeProvider(string name) : IPeripheralBatteryProvider, IPeripheralBatteryNotifications, IPeripheralBatteryIdle
    {
        private readonly PeripheralDeviceSnapshot _device = new()
        { Id = PeripheralIdentity.FromKey(name), Name = name, State = "online", CanRead = true };
        public string Id => _device.Id;
        public event Action? DevicesChanged;
        public event Action<PeripheralDeviceSnapshot>? ReadingChanged;
        public volatile Func<CancellationToken, Task>? Demand;
        public volatile int ReadCalls;
        public volatile bool FailClear, FailSuspend, Cleared, Suspended;
        public bool Released { get; private set; }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([_device]);

        public Task SetDemandAsync(IReadOnlySet<string> deviceIds, CancellationToken cancellationToken)
        {
            if (deviceIds.Contains(Id)) return Demand?.Invoke(cancellationToken) ?? Task.CompletedTask;
            if (FailClear) return Task.FromException(new TimeoutException());
            Cleared = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> deviceIds,
            PeripheralBatterySettings settings, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref ReadCalls);
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([_device with
            { UpdatedAt = DateTimeOffset.UnixEpoch.AddMinutes(ReadCalls), Batteries = [new() { Percentage = 50 + ReadCalls }] }]);
        }

        public Task SuspendAsync()
        {
            if (FailSuspend) return Task.FromException(new InvalidOperationException("synthetic detail"));
            Suspended = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Released = DevicesChanged is null && ReadingChanged is null;
            return ValueTask.CompletedTask;
        }
    }
}
