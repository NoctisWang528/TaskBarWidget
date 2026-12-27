using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;
using Windows.Foundation;
using Windows.Storage.Streams;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class SmtcCoverTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void PresentationDoesNotKeepAStaleImageAcrossBrowserSessions()
    {
        var track = new TrackInfo("clip", "Same", "Author", "Album", "Browser", TimeSpan.FromSeconds(20));
        var first = new PlaybackSnapshot(true, TimeSpan.Zero, track, [1, 2], SourceAppUserModelId: "BrowserA");
        var second = first with { SourceAppUserModelId = "BrowserB", CoverImageBytes = [3, 4] };
        var a = CoverIdentity.FromSnapshot(first);
        var b = CoverIdentity.FromSnapshot(second);
        Assert.NotEqual(a, b);
        var transition = new CoverVisualTransitionState(TimeSpan.FromMilliseconds(1000), () => Now);
        Assert.True(transition.Begin(a));
        transition.MarkVisual(a, first.CoverImageBytes);
        Assert.True(transition.CanReuseImage(a, null));
        Assert.True(transition.CanReuseImage(a, [1, 2]));
        Assert.False(transition.CanReuseImage(a, [1, 3]));
        Assert.True(transition.Begin(b));
        Assert.True(transition.ShouldRetainPreviousVisual());
        Assert.False(transition.CanReuseImage(b, null));
        transition.MarkVisual(b, second.CoverImageBytes);
        Assert.True(transition.CanReuseImage(b, second.CoverImageBytes));
        Assert.False(transition.ShouldRetainPreviousVisual());
        transition.MarkVisual(b, null);
        Assert.False(transition.CanReuseImage(b, [3, 4]));
        Assert.Empty(CoverIdentity.FromSnapshot(second with { Track = null }));
        GC.KeepAlive(first);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(512UL * 1024 + 1)]
    [InlineData(10UL * 1024 * 1024)]
    [InlineData(ulong.MaxValue)]
    public async Task RejectsInvalidSizeBeforeOpeningInput(ulong length)
    {
        using var stream = new ProbeStream(length);
        var result = await ReadAsync(stream);
        Assert.Null(result.Bytes);
        Assert.Equal(0u, result.LoadedBytes);
        Assert.Equal(1, stream.SizeReads);
        Assert.Equal(0, stream.InputOpens);
    }

    [Fact]
    public async Task ReadsTheExactFrameLimitUsingOnlyTheFirstReportedSize()
    {
        var expected = new byte[512 * 1024];
        expected[0] = 17;
        expected[^1] = 93;
        using var stream = new ProbeStream((ulong)expected.Length);
        await stream.Data.WriteAsync(expected.AsBuffer());
        var result = await ReadAsync(stream);
        Assert.Equal(expected, result.Bytes);
        Assert.Equal(1, stream.SizeReads);
        Assert.Equal(1, stream.InputOpens);
    }

    [Fact]
    public async Task ShortInputDoesNotPublishAPartialCover()
    {
        using var stream = new ProbeStream(32);
        await stream.Data.WriteAsync(new byte[8].AsBuffer());
        var result = await ReadAsync(stream);
        Assert.Null(result.Bytes);
        Assert.Equal(8u, result.LoadedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenFailureAndPriorCancellationReturnNoArtwork(bool cancelled)
    {
        var thumbnail = new FailingThumbnail();
        var result = await SmtcMusicSessionProvider.ReadCoverBytesAsync(
            thumbnail, Stopwatch.StartNew(), new CancellationToken(cancelled));
        Assert.Null(result.Bytes);
        Assert.Equal(!cancelled, thumbnail.Opened);
        if (cancelled) Assert.IsAssignableFrom<OperationCanceledException>(result.Exception);
        else Assert.IsType<InvalidOperationException>(result.Exception);
    }

    [Fact]
    public void MissingThumbnailCanArriveLaterAndRepeatedRefreshReusesOneRead()
    {
        var cache = new SmtcCoverCache();
        Assert.Null(cache.Begin("A", false, Now));
        Assert.False(cache.IsLoading);
        Assert.True(cache.RetryDue(Now.AddSeconds(5)));
        using var read = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now));
        Assert.True(cache.IsLoading);
        Assert.Null(cache.Begin("A", true, Now));
        byte[] bytes = [1, 2, 3];
        Assert.True(cache.Complete(read, bytes, Now));
        Assert.Null(cache.Begin("A", true, Now.AddMinutes(1)));
        Assert.Same(bytes, cache.Bytes);
        Assert.False(cache.IsLoading);
        cache.Clear();
        Assert.Null(cache.Bytes);
    }

    [Fact]
    public void TemporaryThumbnailGapPreservesPendingReadAndLoadedArtworkForTheSameTrack()
    {
        var cache = new SmtcCoverCache();
        using var read = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now));
        Assert.Null(cache.Begin("A", false, Now.AddMilliseconds(50)));
        Assert.True(cache.IsLoading);
        Assert.False(read.IsCancellationRequested);
        byte[] bytes = [4, 5];
        Assert.True(cache.Complete(read, bytes, Now.AddMilliseconds(100)));

        Assert.Null(cache.Begin("A", false, Now.AddSeconds(1)));
        Assert.Same(bytes, cache.Bytes);
        Assert.False(cache.RetryDue(Now.AddMinutes(1)));
        Assert.Null(cache.Begin("A", true, Now.AddMinutes(1)));
        Assert.Same(bytes, cache.Bytes);
        Assert.Null(cache.Begin("B", false, Now.AddMinutes(2)));
        Assert.Null(cache.Bytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedMetadataRefreshDefersOnlyAnExpiredCoverRetry(bool hadThumbnail)
    {
        var cache = new SmtcCoverCache();
        using var read = cache.Begin("A", hadThumbnail, Now);
        if (hadThumbnail) Assert.True(cache.Complete(Assert.IsType<CancellationTokenSource>(read), null, Now));

        cache.DeferDueRetry(Now.AddSeconds(4));
        Assert.True(cache.RetryDue(Now.AddSeconds(5)));
        var failure = Now.AddSeconds(7);
        cache.DeferDueRetry(failure);
        Assert.False(cache.RetryDue(failure.AddMilliseconds(1)));
        Assert.False(cache.RetryDue(failure.AddMilliseconds(4999)));
        Assert.True(cache.RetryDue(failure.AddSeconds(5)));

        // A previously absent thumbnail can arrive by event before the next polling deadline.
        var arrival = hadThumbnail ? failure.AddSeconds(5) : failure.AddMilliseconds(100);
        using var next = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, arrival));
        Assert.True(cache.Complete(next, [6], arrival));
        cache.DeferDueRetry(arrival.AddSeconds(10));
        Assert.False(cache.RetryDue(arrival.AddMinutes(1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReconnectOrTrackRoundTripRejectsOldSuccessAndOldFailure(bool disconnect)
    {
        var cache = new SmtcCoverCache();
        using var old = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now));
        if (disconnect) cache.Clear();
        else Assert.Null(cache.Begin("B", false, Now));
        Assert.True(old.IsCancellationRequested);
        Assert.False(cache.IsLoading);
        using var current = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now));
        Assert.False(cache.Complete(old, [1], Now));
        Assert.True(cache.IsLoading);
        Assert.Null(cache.Bytes);
        byte[] bytes = [2];
        Assert.True(cache.Complete(current, bytes, Now));
        Assert.False(cache.Complete(old, null, Now));
        Assert.Same(bytes, cache.Bytes);
        Assert.False(cache.RetryDue(Now.AddMinutes(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmediateFailureOrTimeoutUnblocksFallbackAndRetriesAfterFiveSeconds(bool timeout)
    {
        var cache = new SmtcCoverCache();
        using var first = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now));
        if (timeout) first.Cancel();
        Assert.True(cache.Complete(first, timeout ? new byte[] { 9 } : null, Now));
        Assert.False(cache.IsLoading);
        Assert.Null(cache.Bytes);
        Assert.Null(cache.Begin("A", true, Now.AddMilliseconds(4999)));
        Assert.True(cache.RetryDue(Now.AddSeconds(5)));
        using var retry = Assert.IsType<CancellationTokenSource>(cache.Begin("A", true, Now.AddSeconds(5)));
        Assert.False(cache.Complete(first, [9], Now.AddSeconds(6)));
        Assert.True(cache.Complete(retry, [7], Now.AddSeconds(6)));
        Assert.False(cache.RetryDue(Now.AddMinutes(1)));
    }

    [Fact]
    public void DisposalCannotRepublishAPlaybackSnapshotWithArtwork()
    {
        using var provider = new SmtcMusicSessionProvider();
        var raw = new PlaybackSnapshot(true, TimeSpan.Zero, null, CoverImageBytes: [1, 2]);
        provider.CommitPlaybackSnapshot(raw);
        provider.Dispose();
        Assert.Null(provider.RefreshPlaybackState(raw).CoverImageBytes);
    }

    private static Task<SmtcMusicSessionProvider.CoverReadResult> ReadAsync(IRandomAccessStream stream) =>
        SmtcMusicSessionProvider.ReadCoverStreamAsync(stream, "image/png", Stopwatch.StartNew(), default);

    private sealed class FailingThumbnail : IRandomAccessStreamReference
    {
        internal bool Opened { get; private set; }

        public IAsyncOperation<IRandomAccessStreamWithContentType> OpenReadAsync()
        {
            Opened = true;
            throw new InvalidOperationException();
        }
    }

    // Only GetInputStreamAt may touch the synthetic payload. A second Size query is invalid.
    private sealed class ProbeStream(ulong length) : IRandomAccessStream
    {
        internal InMemoryRandomAccessStream Data { get; } = new();
        internal int SizeReads { get; private set; }
        internal int InputOpens { get; private set; }
        public ulong Size
        {
            get => ++SizeReads == 1 ? length : throw new InvalidOperationException();
            set => throw new NotSupportedException();
        }

        public IInputStream GetInputStreamAt(ulong position)
        {
            InputOpens++;
            return Data.GetInputStreamAt(position);
        }

        public void Dispose() => Data.Dispose();
        public bool CanRead => true;
        public bool CanWrite => false;
        public ulong Position => 0;
        public void Seek(ulong position) => throw new NotSupportedException();
        public IRandomAccessStream CloneStream() => throw new NotSupportedException();
        public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options) =>
            throw new NotSupportedException();
        public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
        public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();
    }
}
