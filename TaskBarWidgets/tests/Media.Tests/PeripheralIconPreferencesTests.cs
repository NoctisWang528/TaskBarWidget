using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using TaskbarLyrics.App;
using TaskBarWidgets.Media.Peripherals;
using TaskBarWidgets.UI.Settings;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

[Collection("MediaSettingsServiceSerial")]
public sealed class PeripheralIconPreferencesTests
{
    private static string Id(int value) => value.ToString("x32");
    private static readonly string Legacy = new('f', 32);

    private static MediaSettingsService CreateEditor(PeripheralIdentityResolver resolver, Func<AppSettings, bool> save) =>
        new(null, () => throw new NotSupportedException(),
            () => throw new NotSupportedException(), (_, _, _) => throw new NotSupportedException(),
            (_, _, _) => throw new NotSupportedException(), () => { }, save,
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920,
            normalizePeripherals: resolver.NormalizeSettings);

    [Fact]
    public void AutomaticIsEmptyAndInvalidOverridesAreDiscardedOnAnIndependentCopy()
    {
        var settings = new PeripheralBatterySettings();
        Assert.Empty(settings.IconOverrides);
        settings.IconOverrides = new()
        {
            [Id(1)] = "pen", [Id(2)] = "unknown", [Id(3)] = "", [Id(4)] = "Mouse",
            [Id(5)] = null!, ["bad"] = "watch", [Legacy.ToUpperInvariant()] = "keyboard"
        };
        var copy = settings.Clone();
        copy.IconOverrides[Id(1)] = "speaker";
        copy.Normalize();
        Assert.Equal("pen", settings.IconOverrides[Id(1)]);
        Assert.Equal(new KeyValuePair<string, string>(Id(1), "speaker"), Assert.Single(copy.IconOverrides));
        settings.IconOverrides = null!;
        Assert.Empty(settings.Clone().IconOverrides);
        settings.Normalize();
        Assert.Empty(settings.IconOverrides);
    }

    [Fact]
    public void SaveAndReadResolveAliasesBeforeTheLimitAndClearingDoesNotReviveOldKeys()
    {
        var resolver = new PeripheralIdentityResolver();
        resolver.LoadAliases(new Dictionary<string, string> { [Id(2)] = Id(1), [Id(1)] = Legacy });
        var preferences = new PeripheralBatterySettings { IconOverrides = new() { [Id(2)] = "mouse", [Id(1)] = "pen" } };
        Assert.Equal("pen", resolver.NormalizeSettings(preferences).IconOverrides[Legacy]);
        for (var i = 3; i <= 257; i++) preferences.IconOverrides[Id(i)] = "watch";
        preferences.IconOverrides[Legacy] = "tablet";

        AppSettings saved = new();
        using var editor = CreateEditor(resolver, values => { saved = values; return true; });
        static JsonElement Icons(JsonElement payload) => payload.GetProperty("peripheralBattery").GetProperty("iconOverrides");
        var current = new AppSettings { PeripheralBattery = preferences };
        Assert.Equal("tablet", Icons(editor.ReadServiceSettings(current)).GetProperty(Legacy).GetString());
        var result = editor.ApplyServiceSettings(new(), JsonSerializer.SerializeToElement(new { peripheralBattery = preferences }));
        Assert.Equal("tablet", Icons(result).GetProperty(Legacy).GetString());
        Assert.Equal(256, saved.PeripheralBattery.IconOverrides.Count);
        Assert.Equal("watch", saved.PeripheralBattery.IconOverrides[Id(257)]);
        Assert.False(saved.PeripheralBattery.IconOverrides.ContainsKey(Id(1)));
        Assert.False(saved.PeripheralBattery.IconOverrides.ContainsKey(Id(2)));

        var restored = JsonSerializer.SerializeToElement(saved).Deserialize<AppSettings>()!;
        var draft = restored.PeripheralBattery.Clone();
        Assert.True(draft.IconOverrides.Remove(Legacy));
        editor.ApplyServiceSettings(restored, JsonSerializer.SerializeToElement(new { peripheralBattery = draft }));
        var readback = Icons(editor.ReadServiceSettings(saved));
        Assert.False(readback.TryGetProperty(Legacy, out _));
        Assert.Equal("watch", readback.GetProperty(Id(257)).GetString());
        Assert.Equal("tablet", restored.PeripheralBattery.IconOverrides[Legacy]);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(2, "pen")]
    public void WithoutAMergeTheAuthoritativeIconSettlesInOneSave(int version, string? normalized)
    {
        var draft = new SettingsDraft();
        var icons = new JsonObject { [Id(1)] = "watch" };
        var reply = new JsonObject { ["peripheralBattery"] = new JsonObject { ["iconOverrides"] = icons } };
        draft.Readback(reply);
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Legacy, "speaker");
        var sent = draft.Capture();
        if (normalized is not null) icons[Legacy] = normalized;
        var checkAliases = draft.NeedsPeripheralAliasCheck(sent, reply);
        Assert.Equal(normalized is null, checkAliases);
        if (checkAliases)
            draft.SetPeripheralAliases(new JsonObject { ["version"] = version, ["aliases"] = new JsonObject() });
        draft.Readback(reply, sent);
        Assert.Empty(draft.Pending);
        devices.Set("mode", "detailed");
        Assert.Equal(normalized, devices.Icon(Legacy));
        Assert.Equal("watch", devices.Icon(Id(1)));
        Assert.False(draft.NeedsPeripheralAliasCheck(draft.Capture(), reply));
    }

    [Theory]
    [InlineData("speaker", false, "speaker")]
    [InlineData(null, false, null)]
    [InlineData("speaker", true, "tablet")]
    [InlineData("speaker", true, null)]
    public void SaveReplyBeforeAliasPollReplaysOnlyTheLatestIcon(string? first, bool editAgain, string? expected)
    {
        var retained = Id(1);
        var resolver = new PeripheralIdentityResolver();
        var saved = new AppSettings();
        saved.PeripheralBattery.IconOverrides[retained] = "watch";
        if (first is null) saved.PeripheralBattery.IconOverrides[Legacy] = "mouse";
        using var editor = CreateEditor(resolver, values => { saved = values; return true; });
        JsonObject Apply(SettingsDraft.SaveSnapshot patch) => JsonNode.Parse(editor.ApplyServiceSettings(
            saved, JsonSerializer.SerializeToElement(patch.Values)).GetRawText())!.AsObject();
        var draft = new SettingsDraft();
        draft.Readback(JsonNode.Parse(editor.ReadServiceSettings(saved).GetRawText())!.AsObject());
        var devices = new PeripheralSettingsDraft(draft);
        devices.SetIcon(Legacy, first);
        resolver.LoadAliases(new Dictionary<string, string> { [Legacy] = retained });
        var sent = draft.Capture();
        var reply = Apply(sent);
        Assert.Equal("watch", Assert.Single(saved.PeripheralBattery.IconOverrides).Value);
        Assert.Equal("watch", reply["peripheralBattery"]!["iconOverrides"]![retained]!.GetValue<string>());
        if (editAgain) devices.SetIcon(Legacy, expected);
        Assert.True(draft.NeedsPeripheralAliasCheck(sent, reply));
        var snapshot = JsonSerializer.SerializeToNode(new PeripheralBatterySnapshot { Aliases = resolver.Aliases })!.AsObject();
        draft.SetPeripheralAliases(snapshot);
        draft.Readback(reply, sent);
        Assert.Equal(expected, devices.Icon(retained));
        var retry = draft.Capture();
        var icons = retry.Values["peripheralBattery"]!["iconOverrides"]!.AsObject();
        Assert.False(icons.ContainsKey(Legacy));
        Assert.Equal(expected, icons[retained]?.GetValue<string>());
        var confirmed = Apply(retry);
        Assert.False(draft.NeedsPeripheralAliasCheck(retry, confirmed));
        draft.Readback(confirmed, retry);
        draft.SetPeripheralAliases(snapshot);
        Assert.Equal(expected, saved.PeripheralBattery.IconOverrides.GetValueOrDefault(retained));
        Assert.Empty(draft.Pending);
    }

    [Fact]
    public void AliasOverflowProtectsIconDraftsWithoutLettingAnIconChooseTheSurvivingIdentity()
    {
        var resolver = new PeripheralIdentityResolver();
        var aliases = Enumerable.Range(1, PeripheralIdentityResolver.MaximumAliases - 1)
            .ToDictionary(Id, _ => Id(3000));
        aliases[Legacy] = Id(4000);
        resolver.LoadAliases(aliases);
        var settings = resolver.NormalizeSettings(new() { IconOverrides = new() { [Legacy] = "pen", [Id(6000)] = "watch" } });
        var device = new PeripheralDeviceSnapshot { Id = Id(5000), LegacyIds = [Id(6000)] };
        resolver.ResolveBatch([new(new(0, device.Id), device)], new Dictionary<string, PeripheralIdentityEvidence[]>(),
            new Dictionary<PeripheralIdentityResolver.Endpoint, string>(), settings, new HashSet<string>());
        Assert.Equal(Id(4000), resolver.ResolveId(Legacy));
        Assert.Equal(device.Id, resolver.ResolveId(Id(6000)));
        Assert.Equal("watch", resolver.NormalizeSettings(settings).IconOverrides[device.Id]);
    }

    [Fact]
    public async Task IconEditsRepublishOnlyTheChosenDeviceWithoutChangingReadingsOrPollingItsNamesake()
    {
        var provider = new Provider();
        await using var service = new PeripheralBatteryService([provider], null);
        var settings = new PeripheralBatterySettings { CardVisibility = new() { [Id(2)] = false } };
        service.Configure(settings, true, true, false);
        service.Start();
        await Until(() => provider.ReadCalls == 1 && !service.Snapshot.Refreshing);
        var original = service.Snapshot;
        var salt = new byte[32];
        var diagnostics = service.ExportDiagnostics(salt);
        Assert.Equal(Id(1), original.Aliases[Legacy]);
        Assert.Equal(2, original.Devices.Length);
        Assert.All(original.Devices, d => Assert.False(JsonSerializer.SerializeToElement(d).TryGetProperty("iconKind", out _)));

        settings.IconOverrides[Legacy] = "gamepad";
        service.Configure(settings, true, true, false);
        var manual = service.Snapshot;
        Assert.Equal(original.Revision + 1, manual.Revision);
        var first = manual.Devices[0];
        Assert.Equal(Id(1), first.Id);
        Assert.Equal("mouse", first.Kind);
        Assert.Equal("gamepad", JsonSerializer.SerializeToElement(first).GetProperty("iconKind").GetString());
        Assert.True(original.Devices[0].SameReading(first with { IconKind = null }));
        Assert.Null(manual.Devices[1].IconKind);
        Assert.Equal(diagnostics, service.ExportDiagnostics(salt));
        service.Configure(service.NormalizeSettings(settings), true, true, false);
        Assert.Same(manual, service.Snapshot);

        settings.IconOverrides.Clear();
        service.Configure(settings, true, true, false);
        Assert.Equal(manual.Revision + 1, service.Snapshot.Revision);
        Assert.True(service.Snapshot.SameContent(original));
        Assert.Equal("gamepad", first.IconKind);
        settings.IconOverrides[Id(2)] = "keyboard";
        service.Configure(settings, true, true, false);
        provider.Rediscover();
        await Until(() => provider.Discoveries >= 2 && !service.Snapshot.Refreshing);
        Assert.Equal(2, provider.Discoveries);
        Assert.Equal(1, provider.ReadCalls);
        Assert.Null(service.Snapshot.Devices[0].IconKind);
        Assert.Equal("keyboard", service.Snapshot.Devices[1].IconKind);

        service.Refresh();
        await Until(() => provider.ReadCalls >= 2 && !service.Snapshot.Refreshing);
        Assert.Equal(Id(1), Assert.Single(provider.LastReadIds));
        Assert.Empty(provider.LastSettings.IconOverrides);
        Assert.Empty(provider.LastSettings.CardVisibility);
        Assert.Empty(provider.LastSettings.Order);
        Assert.Equal("keyboard", service.Snapshot.Devices[1].IconKind);

        // A simultaneous visibility change must still wake the newly selected device.
        settings.IconOverrides.Clear();
        settings.CardVisibility[Id(2)] = true;
        service.Configure(settings, true, true, false);
        await Until(() => provider.ReadCalls >= 3 && !service.Snapshot.Refreshing);
        Assert.Equal(Id(2), Assert.Single(provider.LastReadIds));
        Assert.Null(service.Snapshot.Devices[1].IconKind);
    }

    [Fact]
    public async Task CacheRestoresTheReadingAndUsesOnlyCurrentPreferencesForTheIcon()
    {
        var directory = Directory.CreateTempSubdirectory("tbw-peripheral-icons-");
        try
        {
            var path = Path.Combine(directory.FullName, "cache.json");
            var provider = new Provider();
            await using (var service = new PeripheralBatteryService([provider], path))
            {
                service.Configure(new() { IconOverrides = new() { [Legacy] = "watch" } }, false, false, false);
                service.SetTaskbarDemand([Id(1)]);
                service.Start();
                await Until(() => provider.ReadCalls == 1 && !service.Snapshot.Refreshing);
                Assert.Equal("watch", service.Snapshot.Devices[0].IconKind);
            }
            var cache = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("iconKind", cache);
            Assert.DoesNotContain("iconOverrides", cache);
            await using var restored = new PeripheralBatteryService([], path);
            restored.Configure(new() { IconOverrides = new() { [Legacy] = "pen", [Id(2)] = "watch" } }, false, false, false);
            restored.Start();
            await Until(() => restored.Snapshot.Devices.Length > 0);
            var stale = Assert.Single(restored.Snapshot.Devices);
            Assert.True(stale.Stale);
            Assert.Equal(71, Assert.Single(stale.Batteries).Percentage);
            Assert.Equal("mouse", stale.Kind);
            Assert.Equal("pen", stale.IconKind);
            restored.Configure(new(), false, false, false);
            Assert.Null(Assert.Single(restored.Snapshot.Devices).IconKind);
        }
        finally { directory.Delete(true); }
    }

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private sealed class Provider : IPeripheralBatteryProvider
    {
        private static PeripheralDeviceSnapshot Device(string id) => new()
        {
            Id = id, LegacyIds = id == Id(1) ? [Legacy] : [], Name = "Twin", Kind = "mouse", State = "online", CanRead = true
        };
        public event Action? DevicesChanged;
        public void Rediscover() => DevicesChanged?.Invoke();
        public volatile int Discoveries, ReadCalls;
        public IReadOnlySet<string> LastReadIds = new HashSet<string>();
        public PeripheralBatterySettings LastSettings = new();

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Discoveries);
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>([Device(Id(1)), Device(Id(2))]);
        }

        public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> deviceIds,
            PeripheralBatterySettings settings, CancellationToken cancellationToken)
        {
            LastReadIds = deviceIds;
            LastSettings = settings;
            Interlocked.Increment(ref ReadCalls);
            return Task.FromResult<IReadOnlyList<PeripheralDeviceSnapshot>>(deviceIds.Select(id => Device(id) with
                { Batteries = [new() { Percentage = 71 }], UpdatedAt = DateTimeOffset.UnixEpoch }).ToArray());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
