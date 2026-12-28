using System.Text.Json;
using TaskBarWidgets.Media.Peripherals;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PeripheralArchiveTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Provider : IPeripheralBatteryProvider
    {
        public event Action? DevicesChanged;
        internal PeripheralDeviceSnapshot[] Records = [];
        internal void Refresh() => DevicesChanged?.Invoke();
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(Records);
        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
            PeripheralBatterySettings settings, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(Records.Where(d => ids.Contains(d.Id)).ToArray());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static PeripheralDeviceSnapshot Device(int id, string name, DateTimeOffset at, string state) => new()
    {
        Id = id.ToString("x32"), Name = name, Kind = "keyboard", Source = "standard-hid", State = state,
        Connection = "usb", UpdatedAt = at, Stale = state != "online",
        Batteries = [new() { Percentage = 88, Charging = true }]
    };

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private static bool History(PeripheralDeviceSnapshot row) =>
        JsonSerializer.SerializeToElement(row).TryGetProperty("isHistory", out var flag) && flag.GetBoolean();

    [Fact]
    public async Task MergingCachedMainCannotReplaceLiveEarbudLevels()
    {
        var clock = new Clock();
        var old = Device(10, "Studio", clock.Now.AddDays(-4), "disconnected") with { Kind = "earbuds" };
        var target = Device(11, "Studio", clock.Now, "online") with
        {
            Kind = "earbuds", Batteries = [
                new() { Role = "left", Percentage = 80 }, new() { Role = "right", Percentage = 90 }]
        };
        var folder = System.IO.Directory.CreateTempSubdirectory("tbw-headphones-");
        try
        {
            var path = System.IO.Path.Combine(folder.FullName, "battery.json");
            await System.IO.File.WriteAllTextAsync(path,
                JsonSerializer.Serialize(new { version = 2, devices = new[] { new { device = old } } }));
            var provider = new Provider { Records = [target] };
            await using var service = new PeripheralBatteryService([provider], path, clock);
            service.SetSettingsActive(true); service.Start();
            await Until(() => service.Snapshot.Devices.Length == 2 && !service.Snapshot.Refreshing);
            service.ManageDevices("merge", [old.Id], target.Id, (_, _) => true);
            var current = Assert.Single(service.Snapshot.Devices);
            Assert.Equal(target.Batteries, current.Batteries);
            Assert.False(current.Stale);
            Assert.Equal(target.UpdatedAt, current.UpdatedAt);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task FourRecordsFromDifferentPortsFoldThenMergeAndRetainSettingsAfterRestart()
    {
        var clock = new Clock();
        var first = Device(41, "Travel Keyboard", clock.Now.AddDays(-2), "disconnected");
        var wired = Device(42, first.Name, clock.Now.AddDays(-23), "disconnected");
        var wireless = Device(43, first.Name, clock.Now.AddDays(-15), "disconnected") with { Connection = "wireless" };
        var current = Device(44, first.Name, clock.Now, "unavailable") with { CanRead = true };
        var oldRows = new[] { first, wired, wireless };
        var folder = System.IO.Directory.CreateTempSubdirectory("tbw-keyboard-");
        try
        {
            var cache = System.IO.Path.Combine(folder.FullName, "cache.json");
            var store = new TaskbarLyrics.App.SettingsStore(System.IO.Path.Combine(folder.FullName, "settings.json"));
            var entries = oldRows.Select(row => new { device = row, evidence = new[]
            {
                new PeripheralIdentityEvidence { ContainerId = row.Id, ContainerIsDevice = true,
                    UniqueSerial = row == first ? "verified" : "", SerialScope = row == first ? "keyboard" : "" }
            }});
            await System.IO.File.WriteAllTextAsync(cache, JsonSerializer.Serialize(new { version = 2, devices = entries }));
            var provider = new Provider { Records = [current] };
            await using (var service = new PeripheralBatteryService([provider], cache, clock))
            {
                service.Configure(new() { IconOverrides = { [first.Id] = "keyboard" }, Order = [wired.Id] }, false, false, false);
                service.SetSettingsActive(true);
                service.Start();
                await Until(() => service.Snapshot.Devices.Length == 4 && !service.Snapshot.Refreshing);
                Assert.Equal(current.Id, Assert.Single(service.Snapshot.Devices, d => !History(d)).Id);
                Assert.All(service.Snapshot.Devices.Where(History), d => Assert.Null(d.Batteries[0].Charging));
                Assert.Empty(service.Snapshot.Aliases);
                service.ManageDevices("merge", oldRows.Select(d => d.Id).ToArray(), current.Id,
                    (prefs, confirmed) => store.Save(new() { PeripheralBattery = prefs, PeripheralDevices = confirmed }));
                Assert.Equal(current.Id, Assert.Single(service.Snapshot.Devices).Id);
            }
            var restored = store.Load();
            Assert.Equal(current.Id, Assert.Single(restored.PeripheralBattery.Order));
            Assert.Equal("keyboard", restored.PeripheralBattery.IconOverrides[current.Id]);
            Assert.Equal(3, restored.PeripheralDevices!.Confirmed.Count);
            // The decision must also survive deletion of the disposable battery cache.
            var replugged = new Provider { Records = [wired with { State = "online", Stale = false, UpdatedAt = clock.Now }] };
            await using var after = new PeripheralBatteryService([replugged], null, clock, restored.PeripheralDevices);
            after.Configure(restored.PeripheralBattery, false, false, false);
            after.SetSettingsActive(true); after.Start();
            await Until(() => after.Snapshot.Devices.Length > 0 && !after.Snapshot.Refreshing);
            var seen = Assert.Single(after.Snapshot.Devices);
            Assert.False(History(seen));
            Assert.Equal(current.Id, seen.Id);
            Assert.Equal("keyboard", seen.IconKind);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task ActiveNamesOnlyGroupOfflineSiblingsAndNeverImplyIdentity()
    {
        var clock = new Clock();
        var now = clock.Now;
        var provider = new Provider { Records = [
            Device(1, "Wireless K", now, "online"),
            Device(2, "wireless k", now, "online"),
            Device(3, "Wireless K", now.AddHours(-3), "disconnected"),
            Device(4, "Office", now.AddDays(-8), "disconnected"),
            Device(5, "Studio", now.AddMinutes(-5), "disconnected"),
            Device(6, "Living Room", now.AddDays(-12), "sleeping"),
            Device(7, "Desk", now, "unavailable"),
            Device(8, "Tablet", now, "online") with { Stale = true },
        ] };
        await using var service = new PeripheralBatteryService([provider], null, clock);
        service.SetSettingsActive(true); service.Start();
        await Until(() => service.Snapshot.Devices.Length == 8 && !service.Snapshot.Refreshing);
        var rows = service.Snapshot.Devices.OrderBy(x => x.Id).ToArray();
        Assert.Empty(service.Snapshot.Aliases);
        Assert.Equal([false, false, true, true, false, false, false, false], rows.Select(History).ToArray());
        Assert.All(rows.Where(History), d => Assert.False(d.ShowInCard));
        Assert.All(rows.Take(2), d => Assert.True(d.Batteries[0].Charging));
        Assert.All(rows.Skip(2), d => { Assert.Null(d.Batteries[0].Charging); Assert.Equal(88, d.Batteries[0].Percentage); });
        Assert.Equal(now.AddHours(-3), rows[2].UpdatedAt);
        provider.Records[0] = provider.Records[0] with { State = "disconnected" };
        provider.Records[1] = provider.Records[1] with { State = "disconnected" };
        provider.Refresh();
        await Until(() => service.Snapshot.Devices.Count(d => d.State == "disconnected") == 5);
        Assert.True(History(service.Snapshot.Devices.Single(d => d.Id == rows[2].Id)));
        provider.Records[0] = Device(1, "Wireless K", now, "online");
        provider.Records[1] = Device(2, "wireless k", now, "online");
        provider.Records[2] = Device(3, "Wireless K", now, "online");
        provider.Refresh();
        await Until(() => service.Snapshot.Devices.Count(History) == 1);
        Assert.True(service.Snapshot.Devices.Single(d => d.Id == rows[2].Id).Batteries[0].Charging);
    }

    [Fact]
    public async Task OlderBatteryNotificationDoesNotAgeAnOnlineDevice()
    {
        var clock = new Clock();
        var at = clock.Now.AddDays(-20);
        var provider = new Provider { Records = [Device(1, "Remote", at, "online")] };
        await using var service = new PeripheralBatteryService([provider], null, clock);
        service.SetSettingsActive(true); service.Start();
        await Until(() => service.Snapshot.Devices.Length == 1 && !service.Snapshot.Refreshing);
        provider.Records = [];
        provider.Refresh();
        await Until(() => service.Snapshot.Devices[0].State == "disconnected");
        Assert.False(History(service.Snapshot.Devices[0]));
        Assert.Equal(at, service.Snapshot.Devices[0].UpdatedAt);
        clock.Now = clock.Now.AddDays(8);
        provider.Refresh();
        await Until(() => History(service.Snapshot.Devices[0]));
    }
}
