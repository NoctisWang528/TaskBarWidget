using System.Text.Json;
using TaskbarLyrics.App;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

[Collection("MediaSettingsServiceSerial")]
public sealed class SettingsSnapshotTests
{
    [Fact]
    public async Task CommandQueriesDisplaysOnlyForItsReplyAndRejectsUnknownActionsBeforeWork()
    {
        var queries = 0;
        var clears = 0;
        using var service = MediaSettingsServiceTestFactory.Create(
            clearCache: () => clears++,
            getDisplays: () => { queries++; return []; },
            getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        var current = new AppSettings();
        var expected = service.ReadServiceSettings(current);
        var queriesPerSnapshot = queries;
        Assert.True(queriesPerSnapshot > 0);
        queries = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => service.ExecuteServiceCommandAsync(current, "ClearCache", null));
        Assert.Equal(0, clears);
        Assert.Equal(0, queries);
        var reply = await service.ExecuteServiceCommandAsync(current, "clearCache", null);
        Assert.Equal(1, clears);
        Assert.Equal(expected.GetRawText(), reply.GetProperty("settings").GetRawText());
        Assert.Equal(queriesPerSnapshot, queries);
    }

    [Fact]
    public void ServiceChangesIgnoreRenderingAndRecognitionButRespectFolderOrder()
    {
        var before = new AppSettings { LocalMusicFolders = ["One", "Two"] };
        var next = before.Clone();
        next.EnableBrowser = false;
        next.SourceRecognitionOrder.Reverse();
        next.FontSize++;
        next.EnableWordScanning = !before.EnableWordScanning;
        next.ShowLyricTranslation = !before.ShowLyricTranslation;
        next.LocalMusicFolders = ["ONE", "two"];
        var same = AppSettingsChangeSet.Create(before, next);
        Assert.False(same.LocalMediaLibraryChanged);
        Assert.False(same.LyricSyncServiceChanged);

        next.LocalMusicFolders.Reverse();
        var reordered = AppSettingsChangeSet.Create(before, next);
        Assert.True(reordered.LocalMediaLibraryChanged);
        Assert.True(reordered.LyricSyncServiceChanged);
        next.LocalMusicFolders.Reverse();
        next.EnableLocalLyrics = !before.EnableLocalLyrics;
        var toggled = AppSettingsChangeSet.Create(before, next);
        Assert.True(toggled.LocalMediaLibraryChanged);
        Assert.True(toggled.LyricSyncServiceChanged);
    }

    [Fact]
    public void OnlyEffectivePlayerPreferencesRebuildTheLyricService()
    {
        var before = new AppSettings();
        var next = before.Clone();
        var player = next.PlayerSources["QQMusic"];
        player.LyricProviders = [];
        Assert.False(AppSettingsChangeSet.Create(before, next).LyricSyncServiceChanged);
        player.LyricProviders = PlayerSourceSettings.CreateDefaultLyricProviders();
        player.LyricProviders.Reverse();
        Assert.True(AppSettingsChangeSet.Create(before, next).LyricSyncServiceChanged);
        player.LyricProviders.Reverse();
        player.LyricOffsetMilliseconds = 100;
        var offset = AppSettingsChangeSet.Create(before, next);
        Assert.False(offset.LocalMediaLibraryChanged);
        Assert.True(offset.LyricSyncServiceChanged);
        player.LyricOffsetMilliseconds = 0;
        player.LyricProviders[0] = player.LyricProviders[0] with { Enabled = false };
        Assert.True(AppSettingsChangeSet.Create(before, next).LyricSyncServiceChanged);
        next = before.Clone();
        Assert.True(next.AddCustomPlayerSource("my.player", "Other"));
        Assert.True(AppSettingsChangeSet.Create(before, next).LyricSyncServiceChanged);
    }

    [Fact]
    public void CloningOwnsAllMutableSettingsAndPlayerPreferences()
    {
        var source = new AppSettings();
        var snapshot = source.Clone();
        foreach (var property in typeof(AppSettings).GetProperties())
        {
            if (!property.CanWrite || property.GetMethod?.IsStatic != false ||
                property.PropertyType.IsValueType || property.PropertyType == typeof(string)) continue;
            var original = property.GetValue(source);
            Assert.False(original is not null && ReferenceEquals(original, property.GetValue(snapshot)),
                $"The snapshot shares {property.Name} with the live configuration.");
        }
        Assert.All(typeof(SpectrumTuningSettings).GetProperties(), property =>
            Assert.True(property.PropertyType.IsValueType, $"Review the tuning clone for {property.Name}."));
        Assert.NotSame(source.PlayerSources["QQMusic"], snapshot.PlayerSources["QQMusic"]);
        Assert.NotSame(source.PlayerSources["QQMusic"].LyricProviders, snapshot.PlayerSources["QQMusic"].LyricProviders);
        Assert.NotSame(source.PeripheralBattery.Order, snapshot.PeripheralBattery.Order);
        Assert.NotSame(source.PeripheralBattery.CardVisibility, snapshot.PeripheralBattery.CardVisibility);
    }

    [Fact]
    public void CloneMigratesLegacyPlayersOnlyInTheNewSnapshot()
    {
        var current = new AppSettings
        {
            SourceRecognitionOrder = ["AppleMusic.exe", "QQMusic"],
            CustomPlayerSources = [new("AppleMusic.exe", "Music", false)],
            PlayerSources = new() { ["AppleMusic.exe"] = new() { LyricOffsetMilliseconds = 230 } }
        };
        var before = JsonSerializer.Serialize(current);
        var copy = current.Clone();

        Assert.False(copy.EnableAppleMusic);
        Assert.Empty(copy.CustomPlayerSources);
        Assert.Equal("AppleMusic", copy.SourceRecognitionOrder[0]);
        Assert.Equal(230, copy.PlayerSources["AppleMusic"].LyricOffsetMilliseconds);
        Assert.Equal(before, JsonSerializer.Serialize(current));
    }

    [Fact]
    public void ReadPreviewAndApplyCannotModifyTheLivePlayerConfiguration()
    {
        var current = new AppSettings { SourceRecognitionOrder = ["QQMusic"] };
        var order = current.SourceRecognitionOrder;
        var players = current.PlayerSources;
        var before = JsonSerializer.Serialize(current);
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, int> { ["playerLyricOffset:QQMusic"] = 175 });
        AppSettings? saved = null;
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: settings => { saved = settings; return true; },
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);

        service.ReadServiceSettings(current);
        service.PreviewServiceSettings(current, patch);
        service.ApplyServiceSettings(current, patch);

        Assert.Equal(175, saved!.PlayerSources["QQMusic"].LyricOffsetMilliseconds);
        Assert.Same(order, current.SourceRecognitionOrder);
        Assert.Same(players, current.PlayerSources);
        Assert.Equal(before, JsonSerializer.Serialize(current));
    }

    [Fact]
    public void ApplyingAfterAPreviewStartsFromFreshSettingsAndPreservesIndependentPreferences()
    {
        AppSettings? saved = null;
        AppSettings? preview = null;
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: settings => { saved = settings; return true; },
            previewSettings: settings => preview = settings,
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        var original = new AppSettings { BackgroundOpacity = 0.1 };
        service.PreviewServiceSettings(original, JsonSerializer.SerializeToElement(new { backgroundOpacity = 0.75 }));
        Assert.Equal(0.75, preview!.BackgroundOpacity);
        var latest = original.Clone();
        latest.ProductAutomaticUpdatesEnabled = false;
        latest.AiUsageEnabledServices["gemini"] = true;
        latest.PeripheralBattery.Mode = "detailed";
        latest.LocalMusicFolders = ["  \"C:\\Media\" ", "c:\\media", "   "];
        service.ApplyServiceSettings(latest, JsonSerializer.SerializeToElement(new { showCover = false }));

        Assert.False(saved!.ShowCover);
        Assert.Equal(0.1, saved.BackgroundOpacity);
        Assert.False(saved.ProductAutomaticUpdatesEnabled);
        Assert.True(saved.AiUsageEnabledServices["gemini"]);
        Assert.Equal("detailed", saved.PeripheralBattery.Mode);
        Assert.Equal(["C:\\Media"], saved.LocalMusicFolders);
        Assert.Equal(3, latest.LocalMusicFolders.Count);
        saved.AiUsageEnabledServices.Clear();
        Assert.True(latest.AiUsageEnabledServices["gemini"]);
    }
}
