using System.IO;
using System.Text.Json;
using TaskbarLyrics.App;
using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralForgetRecoveryTests
{
    private static readonly string A = 1.ToString("x32"), B = 2.ToString("x32");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static PeripheralDeviceSnapshot Device(string id, string state, int percentage = 43) => new()
    {
        Id = id, Name = "Mouse", Kind = "mouse", Connection = "bluetooth", Source = "fake",
        State = state, CanRead = state != "disconnected", Stale = state != "online",
        Compatibility = "implemented", UpdatedAt = DateTimeOffset.UtcNow,
        Batteries = [new() { Percentage = percentage }]
    };

    [Fact]
    public async Task ForgetClearsConfirmedMergeAndPreferencesEvenWhenRestartLoadsPreForgetCache()
    {
        JsonElement saved = default;
        bool Save(PeripheralBatterySettings next, PeripheralDeviceDecisions decisions)
        {
            saved = JsonSerializer.SerializeToElement(new AppSettings { PeripheralBattery = next, PeripheralDevices = decisions });
            return true;
        }

        var provider = new Provider();
        PeripheralDeviceSnapshot beforeForget;
        await using (var service = new PeripheralBatteryService([provider], null))
        {
            service.Configure(new() { Order = [A], IconOverrides = new() { [A] = "pen" },
                CardVisibility = new() { [A] = true } }, false, false, false);
            service.SetSettingsActive(true);
            await provider.Discover(service, Device(A, "disconnected"), Device(B, "online"));
            service.ManageDevices("merge", [A], B, Save);
            var merged = saved.Deserialize<AppSettings>()!;
            Assert.Equal(B, merged.PeripheralDevices!.Confirmed[A]);
            Assert.Equal(B, Assert.Single(merged.PeripheralBattery.Order));
            await provider.Discover(service, Device(B, "disconnected"));
            beforeForget = Assert.Single(service.Snapshot.Devices);
            Assert.Equal(B, beforeForget.Id);
            service.ManageDevices("forget", [B], null, Save);
            Assert.Empty(service.Snapshot.Devices);
            Assert.Equal(A, service.ResolveId(A));
        }

        var restored = saved.Deserialize<AppSettings>()!;
        Assert.Empty(restored.PeripheralDevices!.Confirmed);
        Assert.Empty(restored.PeripheralBattery.Order);
        Assert.Empty(restored.PeripheralBattery.IconOverrides);
        Assert.Empty(restored.PeripheralBattery.CardVisibility);

        // The settings write can survive a crash before the old alias leaves the cache.
        using var cache = new Cache(new() { [A] = B }, beforeForget);
        var restarted = new Provider();
        await using var recovery = new PeripheralBatteryService([restarted], cache.Path, decisions: restored.PeripheralDevices);
        recovery.Configure(restored.PeripheralBattery, false, false, false);
        recovery.SetSettingsActive(true);
        await restarted.Discover(recovery, Device(A, "disconnected"), Device(B, "disconnected"));
        Assert.Empty(recovery.Snapshot.Devices);
        Assert.Equal(A, recovery.ResolveId(A));
        await restarted.Discover(recovery, Device(A, "online", 17), Device(B, "online", 89));
        var returned = recovery.Snapshot.Devices.ToDictionary(d => d.Id);
        Assert.Equal(2, returned.Count);
        Assert.All(returned.Values, d => Assert.Equal("online", d.State));
        Assert.Equal(17, Assert.Single(returned[A].Batteries).Percentage);
        Assert.Equal(89, Assert.Single(returned[B].Batteries).Percentage);
    }

    [Fact]
    public async Task ForgottenWirelessReceiverStaysHiddenUntilPollReportsReconnect()
    {
        var receiver = Device(A, "disconnected") with { Connection = "wireless", CanRead = true };
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetSettingsActive(true);
        await provider.Discover(service, receiver);
        service.ManageDevices("forget", [A], null, (_, _) => true);
        await provider.Discover(service, receiver);
        Assert.Empty(service.Snapshot.Devices);

        // Discovery still sees the powered receiver. Only a read can see the mouse wake up.
        provider.PollResult = Device(A, "online", 84) with { Connection = "wireless" };
        service.Refresh();
        await Until(() => !service.Snapshot.Refreshing && service.Snapshot.Devices.Any(d => d.State == "online"));
        var returned = Assert.Single(service.Snapshot.Devices);
        Assert.Equal(A, returned.Id);
        Assert.Equal(84, Assert.Single(returned.Batteries).Percentage);
    }

    [Fact]
    public async Task ForgetDiscardsInFlightDiscoveryAndPublishesOnlyTheNewInventory()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        service.SetSettingsActive(true);
        await provider.Discover(service, Device(A, "online"));
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resurrected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AfterCapture = () => { captured.TrySetResult(); return release.Task; };
        try
        {
            service.Refresh();
            await captured.Task.WaitAsync(Timeout);
            provider.Notify(Device(A, "disconnected"));
            Assert.Equal("disconnected", Assert.Single(service.Snapshot.Devices).State);
            // No DevicesChanged signal. Forget itself must schedule a fresh discovery.
            provider.Rows = [Device(B, "online")];
            service.ManageDevices("forget", [A], null, (_, _) => true);
            Assert.Empty(service.Snapshot.Devices);
            service.Changed += () =>
            {
                if (service.Snapshot.Devices.Any(d => d.Id == A)) resurrected.TrySetResult();
            };
        }
        finally { release.TrySetResult(); }

        await Until(() => resurrected.Task.IsCompleted ||
            !service.Snapshot.Refreshing && service.Snapshot.Devices.Any(d => d.Id == B));
        Assert.False(resurrected.Task.IsCompleted);
        Assert.Equal(B, Assert.Single(service.Snapshot.Devices).Id);
    }

    [Fact]
    public async Task UnavailableMergeTargetRequiresAnActualDiscoveredEndpoint()
    {
        using var cache = new Cache(new(), Device(A, "disconnected"), Device(B, "online"));
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], cache.Path);
        service.Start();
        await Until(() => service.Snapshot.Devices.Length == 2);
        var cached = Assert.Single(service.Snapshot.Devices, d => d.Id == B);
        Assert.Equal("unavailable", cached.State);
        Assert.False(cached.CanRead);
        var saved = false;
        Assert.Throws<InvalidOperationException>(() => service.ManageDevices("merge", [A], B, (_, _) => saved = true));
        Assert.False(saved);
        Assert.Equal(A, service.ResolveId(A));

        service.SetSettingsActive(true);
        await provider.Discover(service, Device(B, "unavailable"));
        var discovered = Assert.Single(service.Snapshot.Devices, d => d.Id == B);
        Assert.Equal("unavailable", discovered.State);
        Assert.True(discovered.CanRead);
        service.ManageDevices("merge", [A], B, (_, _) => saved = true);
        Assert.True(saved);
        Assert.Equal(B, Assert.Single(service.Snapshot.Devices).Id);
        Assert.Equal(B, service.ResolveId(A));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Cache : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tbw-forget-");
        internal string Path => System.IO.Path.Combine(_directory.FullName, "cache.json");

        internal Cache(Dictionary<string, string> aliases, params PeripheralDeviceSnapshot[] rows)
        {
            var devices = rows.Select(device => new { device, lastSeen = device.LastSeen ?? device.UpdatedAt });
            File.WriteAllText(Path, JsonSerializer.Serialize(new { version = 2, aliases, devices }));
        }

        public void Dispose() => _directory.Delete(true);
    }

    private sealed class Provider : IPeripheralBatteryProvider, IPeripheralBatteryNotifications
    {
        internal volatile PeripheralDeviceSnapshot[] Rows = [];
        internal volatile PeripheralDeviceSnapshot? PollResult;
        internal volatile Func<Task>? AfterCapture;
        private volatile PeripheralDeviceSnapshot[]? _seen;
        public event Action? DevicesChanged;
        public event Action<PeripheralDeviceSnapshot>? ReadingChanged;
        internal void Notify(PeripheralDeviceSnapshot row) => ReadingChanged?.Invoke(row);

        internal async Task Discover(PeripheralBatteryService service, params PeripheralDeviceSnapshot[] rows)
        {
            Rows = rows;
            DevicesChanged?.Invoke();
            service.Start();
            await Until(() => ReferenceEquals(_seen, rows) && !service.Snapshot.Refreshing);
            Assert.Empty(service.Snapshot.Error);
        }

        public async Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token)
        {
            var rows = Rows;
            _seen = rows;
            // Deliberately return the captured batch even if cancellation races its completion.
            if (AfterCapture is { } pause) await pause();
            return rows;
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
            PeripheralBatterySettings settings, CancellationToken token)
        {
            PeripheralDeviceSnapshot[] rows = PollResult is { } result ? [result] : Rows;
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(rows.Where(d => ids.Contains(d.Id)).ToArray());
        }

        public Task SetDemandAsync(IReadOnlySet<string> ids, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
