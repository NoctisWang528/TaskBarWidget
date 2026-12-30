using System.IO;
using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using TaskbarLyrics.App;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

[Collection("MediaSettingsServiceSerial")]
public sealed class CardResourceModeTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private string SettingsPath => Path.Combine(_directory.FullName, "media-settings.json");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OnlyRealCardConsumersStartPresentationOrTheRefreshTimer(bool resident, bool groupVisible)
    {
        var settings = new AppSettings {
            QuickCardResourceMode = resident ? QuickCardResourceMode.Resident : QuickCardResourceMode.OnDemand
        };
        foreach (var id in new[] { "media", "device", "weather", "traffic", "peripheralBattery", "aiUsage", "display", "" })
        {
            settings.QuickCardEnabled.Clear();
            if (id.Length > 0) settings.QuickCardEnabled[id] = true;
            var demand = new CardDemand(settings, groupVisible);
            Assert.Equal(id == "media" && groupVisible, demand.NeedsFrames(false));
            Assert.True(demand.NeedsFrames(true));
            Assert.Equal(id == "media" && !groupVisible && resident, demand.KeepMediaWarm);
            foreach (var lane in new[] { "device", "weather", "traffic" })
                Assert.Equal(id == lane && (groupVisible || resident), demand.Refresh(lane));
            Assert.Equal(id == "media" ? groupVisible :
                (id is "device" or "weather" or "traffic") && (groupVisible || resident), demand.NeedsTimer);
        }
    }

    [Fact]
    public void SwitchingBothWaysPersistsAndSendsTheSelectedMode()
    {
        var store = new SettingsStore(SettingsPath);
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: store.Save,
            getDisplays: () => [],
            getPrimaryDpiScale: () => 1,
            getWorkAreaWidth: () => 1920);
        var current = store.Load();
        var builder = new CardSnapshotBuilder(current);
        Assert.Equal(QuickCardResourceMode.Resident, current.QuickCardResourceMode);

        foreach (var (mode, value) in new[] { ("OnDemand", 1), ("Resident", 0) })
        {
            var patch = JsonSerializer.SerializeToElement(new { quickCardResourceMode = mode });
            var applied = service.ApplyServiceSettings(current, patch);
            Assert.Equal(mode, applied.GetProperty("quickCardResourceMode").GetString());

            using var file = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            Assert.Equal(value, file.RootElement.GetProperty("QuickCardResourceMode").GetInt32());
            current = store.Load();
            var readback = service.ReadServiceSettings(current);
            Assert.Equal(mode, readback.GetProperty("quickCardResourceMode").GetString());
            builder.SetConfiguration(current);
            var payload = JsonSerializer.SerializeToElement(builder.Configuration);
            var handshake = JsonSerializer.SerializeToElement(MediaProtocol.Initialize(builder.Configuration));
            Assert.Equal(payload.GetRawText(), handshake.GetProperty("quickCards").GetRawText());
            Assert.Equal(mode, payload.GetProperty("resourceMode").GetString());
        }
    }

    [Theory]
    [InlineData("{\"QuickCardAnimationSpeedPercent\":80}")]
    [InlineData("{\"QuickCardAnimationSpeedPercent\":80,\"QuickCardResourceMode\":99}")]
    public void MissingOrUnknownModeDefaultsToResidentWithoutReplacingOtherSettings(string json)
    {
        File.WriteAllText(SettingsPath, json);
        var loaded = new SettingsStore(SettingsPath).Load();

        Assert.Equal(QuickCardResourceMode.Resident, loaded.QuickCardResourceMode);
        Assert.Equal(80, loaded.QuickCardAnimationSpeedPercent);
        Assert.Equal(json, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void PreviewChangesOnlyTheEditingCopy()
    {
        var store = new SettingsStore(SettingsPath);
        var current = new AppSettings { QuickCardResourceMode = QuickCardResourceMode.OnDemand };
        Assert.True(store.Save(current));
        AppSettings? preview = null;
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: store.Save,
            previewSettings: settings => preview = settings,
            getDisplays: () => [],
            getPrimaryDpiScale: () => 1,
            getWorkAreaWidth: () => 1920);

        var patch = JsonSerializer.SerializeToElement(new { quickCardResourceMode = "Resident" });
        var result = service.PreviewServiceSettings(current, patch);

        Assert.Equal("Resident", result.GetProperty("quickCardResourceMode").GetString());
        Assert.NotNull(preview);
        Assert.Equal(QuickCardResourceMode.Resident, preview.QuickCardResourceMode);
        Assert.Equal(QuickCardResourceMode.OnDemand, current.QuickCardResourceMode);
        Assert.Equal(QuickCardResourceMode.OnDemand, store.Load().QuickCardResourceMode);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
