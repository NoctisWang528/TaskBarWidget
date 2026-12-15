using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TaskbarLyrics.Core.Database;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

[Collection("Product data root")]
public sealed class TrackLyricOffsetBucketTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-offset-buckets-");
    private static readonly TrackInfo Track = new("id", "Fixture", "Artist", "Album", "QQMusic",
        TimeSpan.FromSeconds(182), "song-id");

    public TrackLyricOffsetBucketTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.ConfigureForApplicationRoot(_root.FullName);
    }

    private static TrackLyricOffset Row(int seconds, int offset, int revision, string source = "qqmusic") => new()
    {
        NormalizedTitle = "fixture",
        NormalizedArtist = "artist",
        NormalizedLyricSource = source,
        DurationBucketSeconds = seconds,
        OffsetMilliseconds = offset,
        UpdatedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(revision)
    };

    private static void Seed(params TrackLyricOffset[] rows)
    {
        using var context = new UserDataDbContext();
        context.Database.EnsureCreated();
        context.TrackLyricOffsets.AddRange(rows);
        context.SaveChanges();
    }

    [Theory]
    [InlineData(1, 2, 183)]
    [InlineData(2, 1, 181)]
    public async Task NearestOddBucketWinsByTimeAndOnlyThatBucketAndUnknownAreReplaced(
        int earlierRevision, int laterRevision, int winner)
    {
        Seed(Row(0, 50, 6), Row(181, 110, earlierRevision), Row(183, 130, laterRevision),
            Row(184, 140, 5), Row(182, 500, 7, "other"));
        using var store = new TrackLyricOffsetStore();
        var match = store.Resolve(Track, "QQMusic");
        Assert.Equal(TrackLyricOffsetMatchKind.NearbyDuration, match.MatchKind);
        Assert.Equal(winner, match.MatchedDurationBucketSeconds);
        Assert.Equal(50, store.GetOffsetMilliseconds(Track with { Duration = TimeSpan.Zero }, "QQMusic"));
        Assert.Equal(TrackLyricOffsetMatchKind.UnknownDurationFallback,
            store.Resolve(Track with { Duration = TimeSpan.FromSeconds(190) }, "QQMusic").MatchKind);

        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 300)).IsSaved);
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 400)).IsSaved);
        Assert.Equal(400, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.False(store.Resolve(Track with { Duration = TimeSpan.Zero }, "QQMusic").HasStoredOffset);
        Assert.Equal(500, store.GetOffsetMilliseconds(Track, "other"));

        using var context = new UserDataDbContext();
        var remaining = context.TrackLyricOffsets.Where(row => row.NormalizedLyricSource == "qqmusic")
            .Select(row => row.DurationBucketSeconds).OrderBy(seconds => seconds).ToArray();
        Assert.Equal(winner == 181 ? new[] { 182, 183, 184 } : new[] { 181, 182, 184 }, remaining);
    }

    [Fact]
    public async Task UnknownDoesNotMatchKnownAndZeroClearsOnlyTheNearestWithinFourSeconds()
    {
        Seed(Row(178, 80, 1), Row(187, 90, 5));
        using var store = new TrackLyricOffsetStore();
        var unknown = Track with { Duration = TimeSpan.Zero };
        Assert.False(store.Resolve(unknown, "QQMusic").HasStoredOffset);
        Assert.Equal(80, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.True((await store.SetOffsetAsync(unknown, "QQMusic", 40)).IsSaved);
        Assert.Equal(80, store.GetOffsetMilliseconds(Track, "QQMusic"));
        Assert.True((await store.SetOffsetAsync(Track, "QQMusic", 0)).IsSaved);
        Assert.False(store.Resolve(Track, "QQMusic").HasStoredOffset);

        using var context = new UserDataDbContext();
        Assert.Equal(187, Assert.Single(context.TrackLyricOffsets).DurationBucketSeconds);
    }

    [Fact]
    public async Task ColdPreparationCannotOverwriteQueuedTrackAndRecordEdits()
    {
        Seed(Row(181, 75, 1));
        var timeout = TimeSpan.FromSeconds(10);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var opens = 0;
        using var store = new TrackLyricOffsetStore(() =>
        {
            if (Interlocked.Increment(ref opens) == 1)
            {
                opening.SetResult();
                if (!resume.Wait(timeout))
                {
                    throw new TimeoutException("Cold read was not released.");
                }
            }

            return new UserDataDbContext();
        });

        var preparation = store.PrepareAsync();
        await opening.Task.WaitAsync(timeout);
        var first = store.SetOffsetAsync(Track, "QQMusic", 200);
        var key = new TrackLyricOffsetRecordKey("fixture", "artist", "qqmusic", 182);
        var second = store.SetOffsetAsync(key, -350);
        resume.Set();

        await preparation.WaitAsync(timeout);
        Assert.True((await first.WaitAsync(timeout)).IsSaved);
        Assert.True((await second.WaitAsync(timeout)).IsSaved);
        Assert.True(store.PrepareAsync().IsCompletedSuccessfully);
        Assert.Equal(-350, store.GetOffsetMilliseconds(Track, "QQMusic"));
        using var context = new UserDataDbContext();
        var saved = Assert.Single(context.TrackLyricOffsets);
        Assert.Equal(182, saved.DurationBucketSeconds);
        Assert.Equal(-350, saved.OffsetMilliseconds);
        Assert.Equal(Track.Album, saved.Album);
        Assert.Equal(Track.SongId, saved.SongId);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        AppDataPaths.ResetForTests();
        _root.Delete(true);
    }
}
