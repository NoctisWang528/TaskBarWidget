using TaskbarLyrics.Core.Services;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

public sealed class LocalMediaIndexSnapshotTests
{
    private static readonly LocalMediaFileEntry Audio = new("song.mp3", LocalMediaFileKind.Audio);
    private static readonly LocalMediaFileEntry Lyric = new("song.lrc", LocalMediaFileKind.Lyric);

    [Fact]
    public void ReadersShareOneImmutableSnapshotPerNonemptyBatch()
    {
        using var cache = new LocalMediaIndexRegistry.SnapshotCache();
        var empty = cache.GetSnapshot();
        var pending = Enumerable.Repeat(Audio, 200).ToList();
        cache.Flush(pending);
        Assert.Empty(pending);

        var readers = new LocalMediaIndexSnapshot[8];
        Parallel.For(0, readers.Length, i => readers[i] = cache.GetSnapshot());
        var first = readers[0];
        Assert.All(readers, snapshot => Assert.Same(first, snapshot));
        Assert.Equal(1, first.Version);
        Assert.Empty(empty.Files);
        Assert.IsNotType<List<LocalMediaFileEntry>>(first.Files);
        if (first.Files is IList<LocalMediaFileEntry> list)
        {
            Assert.Throws<NotSupportedException>(() => { list[0] = Lyric; });
        }

        cache.Flush(pending);
        Assert.Same(first, cache.GetSnapshot());
        pending.Add(Lyric);
        cache.Flush(pending);
        var second = cache.GetSnapshot();
        cache.Complete();
        Assert.Same(second, cache.GetSnapshot());
        Assert.Equal(2, second.Version);
        Assert.Equal(201, second.Files.Count);
        Assert.Same(Lyric, second.Files[^1]);
        Assert.Equal(200, first.Files.Count);
        Assert.All(first.Files, file => Assert.Same(Audio, file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletionAndLateBatchesCannotReviveDisposedIndex(bool completeBeforeDisposal)
    {
        using var cache = new LocalMediaIndexRegistry.SnapshotCache();
        cache.Flush([Audio]);
        if (completeBeforeDisposal)
        {
            cache.Complete();
        }

        var final = cache.GetSnapshot();
        Assert.Equal(1, final.Version);
        cache.Dispose();
        cache.Flush([Lyric]);
        cache.Complete();
        Assert.Equal(0, cache.GetSnapshot().Version);
        Assert.Empty(cache.GetSnapshot().Files);
        Assert.Same(Audio, Assert.Single(final.Files));
    }
}
