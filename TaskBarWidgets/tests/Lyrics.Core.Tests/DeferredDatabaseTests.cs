using Microsoft.EntityFrameworkCore;
using TaskbarLyrics.Core.Abstractions;
using Microsoft.Data.Sqlite;
using TaskbarLyrics.Core.Database;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

[Collection("Product data root")]
public sealed class DeferredDatabaseTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-deferred;db-");
    private int _opens;
    private static readonly TrackInfo Track = new("track", "Fixture", "Artist", "Album", "QQMusic", TimeSpan.FromSeconds(182));

    public DeferredDatabaseTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.ConfigureForApplicationRoot(_root.FullName);
    }

    private UserDataDbContext Open()
    {
        Interlocked.Increment(ref _opens);
        return new UserDataDbContext();
    }

    [Fact]
    public void NoDatabaseForIdleOrMissingLyricSource()
    {
        using var store = new TrackLyricOffsetStore(Open);
        Assert.Equal(0, store.GetOffsetMilliseconds(null, "QQMusic"));
        Assert.Equal(0, store.GetOffsetMilliseconds(Track, null));
        Assert.Equal(0, _opens);
        Assert.False(File.Exists(Path.Combine(AppDataPaths.LyricsDirectory, "user_data.db")));
    }

    [Fact]
    public async Task FirstReadBuildsOneIndexAndNeverLosesAnOverlappingEdit()
    {
        using (var initial = new TrackLyricOffsetStore(Open))
            Assert.True((await initial.SetOffsetAsync(Track, "QQMusic", 75)).IsSaved);
        Interlocked.Exchange(ref _opens, 0);
        using var store = new TrackLyricOffsetStore(Open);
        Assert.Equal(0, _opens);
        var offsets = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(() => store.GetOffsetMilliseconds(Track, "QQMusic"))));
        Assert.All(offsets, offset => Assert.Equal(75, offset));
        Assert.Equal(1, _opens);
        Assert.Equal(75, store.GetOffsetMilliseconds(Track with { Duration = TimeSpan.FromSeconds(184) }, "QQMusic"));
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 180)).IsSaved);
        Assert.Equal(180, store.GetOffsetMilliseconds(Track, "QQMusic"));
    }

    [Fact]
    public async Task FirstPageAndFirstRecordUpdateWorkWithoutPlayback()
    {
        using (var blank = new TrackLyricOffsetStore(Open))
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                blank.QueryEntriesAsync(1, 10, null, null, TrackLyricOffsetSort.Updated, cancel.Token));
            Assert.Equal(0, _opens);
            Assert.Empty((await blank.QueryEntriesAsync(1, 10, null, null, TrackLyricOffsetSort.Updated)).Entries);
            Assert.True((await blank.SetOffsetAsync(Track, "QQMusic", 90)).IsSaved);
        }
        TrackLyricOffsetRecordKey key;
        using (var page = new TrackLyricOffsetStore(Open))
            key = Assert.Single((await page.QueryEntriesAsync(1, 10, null, null, TrackLyricOffsetSort.Updated)).Entries).Key;
        using (var update = new TrackLyricOffsetStore(Open))
        {
            Assert.True((await update.SetOffsetAsync(key, 200)).IsSaved);
            Assert.Equal(200, update.GetOffsetMilliseconds(Track, "QQMusic"));
        }
        using (var delete = new TrackLyricOffsetStore(Open))
        {
            Assert.True((await delete.DeleteAsync(key)).IsSaved);
            Assert.Equal(0, delete.GetOffsetMilliseconds(Track, "QQMusic"));
        }
        using var clear = new TrackLyricOffsetStore(Open);
        Assert.True((await clear.ClearAsync()).IsSaved);
        Assert.Empty((await clear.QueryEntriesAsync(1, 10, null, null, TrackLyricOffsetSort.Updated)).Entries);
    }

    [Fact]
    public void MissingMappingIsAReadOnlyMissAndNewMappingsArePickedUp()
    {
        var path = Path.Combine(AppDataPaths.LyricsDirectory, "song_maps.db");
        var resolver = new SongSearchMapResolver();
        Assert.False(File.Exists(path));
        Assert.Equal(Track.Title, resolver.Resolve(Track).Title);
        Assert.False(File.Exists(path));
        SongSearchMapDbContext.InitializeDatabase();
        using (var context = new SongSearchMapDbContext())
        {
            context.SongSearchMaps.Add(new SongSearchMap {
                OriginalTitle = Track.Title, OriginalArtist = Track.Artist, OriginalAlbum = Track.Album,
                MappedTitle = "Mapped", MappedArtist = "Alternate"
            });
            context.SaveChanges();
        }
        var result = resolver.Resolve(Track);
        Assert.Equal("Mapped", result.Title);
        Assert.Equal("Alternate", result.Artist);
    }

    [Fact]
    public async Task CancelledSearchStaysColdAndConcurrentFirstQueriesShareTheSchema()
    {
        var path = Path.Combine(AppDataPaths.LyricsDirectory, "song_maps.db");
        var resolver = new SongSearchMapResolver();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.ResolveAsync(Track, new CancellationToken(true)).AsTask());
        Assert.False(File.Exists(path));
        Directory.CreateDirectory(AppDataPaths.LyricsDirectory);
        File.WriteAllBytes(path, []);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            (i % 2 == 0 ? resolver : new SongSearchMapResolver()).ResolveAsync(Track, default).AsTask()));
        Assert.All(results, result => Assert.Equal(Track.Title, result.Title));
        Assert.True(File.Exists(path));
        using var context = new SongSearchMapDbContext();
        Assert.Empty(context.SongSearchMaps);
    }

    [Fact]
    public async Task ExistingEmptyTablesStayColdAndFirstWriteMakesDataDiscoverable()
    {
        using (var context = new UserDataDbContext()) context.Database.EnsureCreated();
        SongSearchMapDbContext.InitializeDatabase();
        Assert.False(LyricDatabase.HasOffsets());
        Assert.False(LyricDatabase.HasMappings());
        using var store = new TrackLyricOffsetStore();
        await store.PrepareAsync();
        Assert.Equal(0, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 105)).IsSaved);
        Assert.True(LyricDatabase.HasOffsets());
        using var reloaded = new TrackLyricOffsetStore();
        Assert.Equal(105, reloaded.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.False(LyricDatabase.HasMappings());
    }

    [Fact]
    public async Task FreshPlaybackSkipsTheMissingOffsetDatabaseUntilTheFirstWrite()
    {
        var path = Path.Combine(AppDataPaths.LyricsDirectory, "user_data.db");
        using var store = new TrackLyricOffsetStore();
        await store.PrepareAsync();
        Assert.Equal(0, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.False(File.Exists(path));
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 155)).IsSaved);
        Assert.True(File.Exists(path));
        Assert.Equal(155, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.Equal(0, store.GetOffsetMilliseconds(Track with { Artist = "Changed" }, "QQMusic"));
        Assert.Equal(155, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.Equal(0, store.GetOffsetMilliseconds(Track, "Other"));
        Assert.Equal(155, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 185)).IsSaved);
        Assert.Equal(185, store.GetOffsetMilliseconds(Track, "QQMusic"));
    }

    [Fact]
    public async Task NoPlaybackOrEarlyCancellationDoesNotConstructTheProviderPipeline()
    {
        var lazy = new Lazy<ILyricResolutionCoordinator>(() => new ImmediateLyrics());
        using (var service = new LyricSyncService(lazy, metadataStabilizationDelay: TimeSpan.FromSeconds(30)))
        {
            await service.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, null));
            await service.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, Track));
            await service.GetDisplayFrameAsync(new PlaybackSnapshot(false, TimeSpan.Zero, null));
        }
        Assert.False(lazy.IsValueCreated);
        var closed = new LyricSyncService(lazy, metadataStabilizationDelay: TimeSpan.Zero);
        closed.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            closed.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, Track)));
        Assert.False(lazy.IsValueCreated);
        using (var service = new LyricSyncService(lazy, metadataStabilizationDelay: TimeSpan.Zero))
        {
            await service.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, Track));
            Assert.True(lazy.IsValueCreated);
        }
        Assert.True(((ImmediateLyrics)lazy.Value).Disposed);
        var installed = new ImmediateLyrics();
        new LyricSyncService(installed).Dispose();
        Assert.True(installed.Disposed);
    }

    [Fact]
    public async Task OffsetPreparationCannotPublishLyricsAfterTheTrackHasGoneAway()
    {
        var release = new TaskCompletionSource();
        CancellationToken preparing = default;
        using var service = new LyricSyncService(new ImmediateLyrics(), metadataStabilizationDelay: TimeSpan.Zero,
            prepareTrackOffsets: token =>
            {
                preparing = token;
                return release.Task;
            });
        await service.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, Track));
        Assert.True(preparing.CanBeCanceled);
        Assert.Null(service.CurrentLyricSourceApp);
        await service.GetDisplayFrameAsync(new PlaybackSnapshot(false, TimeSpan.Zero, null));
        Assert.True(preparing.IsCancellationRequested);
        release.SetResult();
        Assert.Null(service.CurrentLyricSourceApp);
        await service.GetDisplayFrameAsync(new PlaybackSnapshot(true, TimeSpan.Zero, Track));
        Assert.Equal(KnownLyricProviders.Netease.Value, service.CurrentLyricSourceApp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedColdLoadCanRecoverOnNextTrackOrSuccessfulPageRead(bool page)
    {
        using (var initial = new TrackLyricOffsetStore(Open))
            Assert.True((await initial.SetOffsetAsync(Track, "QQMusic", 350)).IsSaved);
        using (var previous = new UserDataDbContext())
        {
            previous.Database.ExecuteSqlRaw("DROP INDEX IX_TrackLyricOffsets_UpdatedAtUtc");
            previous.Database.ExecuteSqlRaw("DROP INDEX IX_TrackLyricOffsets_LyricSource_UpdatedAtUtc");
        }
        var attempts = 0;
        using var store = new TrackLyricOffsetStore(() =>
            ++attempts == 1 ? throw new IOException("temporary failure") : Open());
        await store.PrepareAsync();
        for (var i = 0; i < 10; ++i)
            Assert.Equal(0, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.Equal(1, attempts);
        if (page)
            Assert.Single((await store.QueryEntriesAsync(1, 10, null, null, TrackLyricOffsetSort.Updated)).Entries);
        else
            await store.PrepareAsync();
        Assert.Equal(350, store.GetOffsetMilliseconds(Track, "QQMusic"));
        using var inspect = new UserDataDbContext();
        var indices = await inspect.Database.SqlQueryRaw<string>(
            "SELECT name FROM sqlite_master WHERE type='index' AND name LIKE 'IX_TrackLyricOffsets_%UpdatedAtUtc'").ToListAsync();
        Assert.Equal(2, indices.Count);
    }

    [Fact]
    public async Task DisposedDiagnosticNeverStartsAcquisitionAfterLateMapping()
    {
        var mapping = new DelayedMapping();
        var calls = 0;
        using var runner = new LyricDiagnosticRunner([], [], [new LyricifyPayloadParser()],
            mappingResolver: mapping, trustPolicy: new([], []),
            sourceSelectionResolver: _ => { calls++; return new LyricSourceSelection([], null); });
        var pending = runner.RunAsync(Track);
        runner.Dispose();
        mapping.Reply.SetResult(LyricMapping.Unchanged(Track));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, calls);
    }

    private sealed class DelayedMapping : ILyricMappingResolver
    {
        public TaskCompletionSource<LyricMapping> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LyricMapping Resolve(TrackInfo track) => throw new NotSupportedException();
        public ValueTask<LyricMapping> ResolveAsync(TrackInfo track, CancellationToken token) => new(Reply.Task);
    }

    private sealed class ImmediateLyrics : ILyricResolutionCoordinator
    {
        public Task<ResolvedLyrics?> ResolveAsync(TrackInfo track, CancellationToken cancellationToken) =>
            Task.FromResult<ResolvedLyrics?>(new ResolvedLyrics(
                new ParsedLyrics([new ParsedLyricLine(TimeSpan.Zero, null, "fixture")],
                    LyricTimingKind.LineTimed, LyricTimingProvenance.Synthetic, LyricPayloadFormat.Lrc),
                KnownLyricProviders.Netease, "candidate", LyricAcquisitionKind.Remote, new Dictionary<string, string>()));

        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        AppDataPaths.ResetForTests();
        _root.Delete(true);
    }
}
