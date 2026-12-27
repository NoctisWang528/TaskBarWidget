using System.IO;
using TaskbarLyrics.App;
using TaskBarWidgets.Media.Integration;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

[Collection("MediaSettingsServiceSerial")]
public sealed class AppCompositionRootTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-lyrics-");

    public AppCompositionRootTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.ConfigureForApplicationRoot(_root.FullName);
    }

    [Fact]
    public void IdleCoordinatorNeverCreatesLyricDatabases()
    {
        using (var media = new MediaCoordinator())
        {
            media.ApplySettings(new AppSettings());
            Assert.Null(media.CurrentTrackContext);
            Assert.NotNull(media.Snapshot());
        }
        Assert.False(File.Exists(Path.Combine(AppDataPaths.LyricsDirectory, "song_maps.db")));
        Assert.False(File.Exists(Path.Combine(AppDataPaths.LyricsDirectory, "user_data.db")));
    }

    [Fact]
    public void OnlyTenMinutesWithoutLyricPlaybackRetiresTheSharedStores()
    {
        using var composition = new AppCompositionRoot();
        var cache = LyricPipelineCache.CreateDefault();
        var provider = KnownLyricProviders.QQMusic;
        var payload = new RawLyricPayload(provider, "idle", LyricPayloadFormat.Lrc,
            "fixture", null, false, false, new Dictionary<string, string>());
        cache.StoreRaw(payload, DateTimeOffset.UtcNow);

        LyricAcquisitionKind Read()
        {
            Assert.True(cache.TryGetRaw(provider, "idle", out _, out var source));
            return source;
        }

        composition.ObserveLyricActivity(true, 10);
        composition.ObserveLyricActivity(false, 600009);
        Assert.Equal(LyricAcquisitionKind.MemoryCache, Read());
        composition.ObserveLyricActivity(true, 600009);
        composition.ObserveLyricActivity(false, 600010);
        Assert.Equal(LyricAcquisitionKind.MemoryCache, Read());
        composition.ObserveLyricActivity(false, 1200009);
        Assert.Equal(LyricAcquisitionKind.DiskCache, Read());
        // Reading the cold entry while paused starts another resident snapshot.
        composition.ObserveLyricActivity(false, 1800008);
        Assert.Equal(LyricAcquisitionKind.MemoryCache, Read());
        composition.ObserveLyricActivity(false, 1800009);
        Assert.Equal(LyricAcquisitionKind.DiskCache, Read());
    }

    [Fact]
    public async Task RememberWhilePausedDoesNotPinTheReloadedBindings()
    {
        using var composition = new AppCompositionRoot();
        var track = new TrackInfo("id", "Song", "Artist", "", "QQMusic", TimeSpan.FromMinutes(3));
        var other = track with { Title = "Other" };
        var lyrics = new ResolvedLyrics(
            new ParsedLyrics([], LyricTimingKind.Unsynced, LyricTimingProvenance.ProviderSupplied,
                LyricPayloadFormat.Lrc, isPureMusic: true),
            KnownLyricProviders.QQMusic, "choice", LyricAcquisitionKind.UserBinding,
            new Dictionary<string, string>());
        const string context = LyricSourceSelection.ManualCacheContext;

        composition.ObserveLyricActivity(true, 1);
        Assert.True((await composition.RememberResolvedLyricsAsync(track, lyrics, default)).IsSaved);
        composition.ObserveLyricActivity(false, 600001);
        Assert.True((await composition.RememberResolvedLyricsAsync(other, lyrics, default)).IsSaved);
        composition.ObserveLyricActivity(false, 1200001);

        // A separate writer adds a disk-only entry after eviction. A stale
        // snapshot would overwrite it when remembering the next selection.
        var diskOnly = track with { Title = "Disk only" };
        using (var writer = JsonResolvedLyricCache.CreateDefault())
            Assert.True(writer.Store(diskOnly, lyrics, context));
        Assert.True((await composition.RememberResolvedLyricsAsync(track, lyrics, default)).IsSaved);
        using var reopened = JsonResolvedLyricCache.CreateDefault();
        Assert.True(reopened.TryGet(diskOnly, context, out _));
        Assert.True(reopened.TryGet(other, context, out _));
        Assert.True(reopened.TryGet(track, context, out _));
    }

    [Fact]
    public async Task DiagnosticsUseCurrentPlayerPreferencesInConfiguredOrder()
    {
        using var composition = new AppCompositionRoot();
        var settings = new AppSettings();
        using var runner = composition.CreateLyricDiagnosticRunner(settings);
        Assert.Equal(KnownLyricProviders.OnlineTrustOrder, runner.ProviderTrustOrder);
        var preferences = settings.GetPlayerLyricProviders("QQMusic").Reverse()
            .Select(item => item with { Enabled = item.ProviderId != KnownLyricProviders.Kugou.Value })
            .ToArray();
        Assert.True(settings.SetPlayerLyricProviders("QQMusic", preferences));

        // Unknown titles skip online searches but diagnostics still report the selected providers.
        var track = new TrackInfo("song", "Unknown Title", "Artist", "", "QQMusic", TimeSpan.FromMinutes(3));
        var report = await runner.RunAsync(track);

        Assert.Equal(new[] { "LRCLIB", "Netease", "QQMusic" },
            report.Providers.Select(provider => provider.ProviderId));
    }

    [Fact]
    public async Task ManualBindingSurvivesPlaybackRecreationUntilCacheIsCleared()
    {
        using var composition = new AppCompositionRoot();
        using var offsets = new TrackLyricOffsetStore();
        var settings = new AppSettings();
        var track = new TrackInfo("song", "Title", "Artist", "", "QQMusic", TimeSpan.FromMinutes(3));
        var lyrics = new ResolvedLyrics(
            new ParsedLyrics([], LyricTimingKind.Unsynced, LyricTimingProvenance.ProviderSupplied,
                LyricPayloadFormat.Lrc, isPureMusic: true),
            KnownLyricProviders.QQMusic, "candidate", LyricAcquisitionKind.UserBinding,
            new Dictionary<string, string>());

        using (var playback = composition.CreateLyricSyncService(settings, offsets))
        {
            var result = await composition.RememberResolvedLyricsAsync(track, lyrics, CancellationToken.None);
            Assert.True(result.IsSaved, result.FailureReason);
        }

        using var replacement = composition.CreateLyricSyncService(settings, offsets);
        using (var cache = JsonResolvedLyricCache.CreateDefault())
        {
            Assert.True(cache.TryGet(track, LyricSourceSelection.ManualCacheContext, out var saved));
            Assert.Equal(lyrics.CandidateId, saved?.CandidateId);
        }

        composition.ClearLyricCache();
        using var cleared = JsonResolvedLyricCache.CreateDefault();
        Assert.False(cleared.TryGet(track, LyricSourceSelection.ManualCacheContext, out _));
    }

    public void Dispose()
    {
        AppDataPaths.ResetForTests();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }
}
