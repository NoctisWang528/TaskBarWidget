using System.Text;
using TaskbarLyrics.Core.Services;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

public sealed class LocalEmbeddedLyricTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(18)]
    [InlineData(19)]
    public void LengthKeyAndValueCanSpanShortReads(int chunk)
    {
        using var input = new ProbeStream(Tag("UnSyNcEdLyRiCs", "字段=值"u8), chunk);
        Assert.Equal("字段=值", LocalLyricProvider.ReadEmbeddedLyricText(input, default));
    }

    [Fact]
    public void FirstValidKeyWinsWithinPriorityIncludingEmptyValues()
    {
        byte[] tags =
        [
            .. Tag("UNSYNCEDLYRICS", "fallback"u8),
            .. Tag("SYNCEDLYRICS", "invalid"u8, -1),
            .. Tag("syncedlyrics", "first"u8),
            .. Tag("SYNCEDLYRICS", "second"u8),
            .. Tag("LYRICS", "truncated"u8, 100)
        ];
        using var input = new ProbeStream(tags);
        Assert.Equal("first", LocalLyricProvider.ReadEmbeddedLyricText(input, default));

        using var empty = new ProbeStream([.. tags, .. Tag("LYRICS", ""u8), .. Tag("LYRICS", "last"u8)]);
        Assert.Equal(string.Empty, LocalLyricProvider.ReadEmbeddedLyricText(empty, default));
    }

    [Fact]
    public void MissingInitialLengthDisablesOnlyThatKey()
    {
        using var input = new ProbeStream(
            [.. "LYRICS="u8, .. Tag("LYRICS", "ignored"u8), .. Tag("SYNCEDLYRICS", "fallback"u8)], 3);
        Assert.Equal("fallback", LocalLyricProvider.ReadEmbeddedLyricText(input, default));
    }

    [Fact]
    public void RejectsOversizedCommentAndAcceptsExactLimitIncludingKey()
    {
        const int limit = 5 * 1024 * 1024;
        var data = new byte[limit + 4 + 11];
        Tag("LYRICS", ""u8, limit + 1).CopyTo(data, 0);
        Tag("LYRICS", ""u8, limit).CopyTo(data, 11);
        data[^1] = (byte)'Z';
        using var input = new ProbeStream(data);
        var value = LocalLyricProvider.ReadEmbeddedLyricText(input, default);
        Assert.NotNull(value);
        Assert.Equal(limit - "LYRICS=".Length, value.Length);
        Assert.Equal('Z', value[^1]);
        Assert.True(input.MaxReadSize <= 64 * 1024);
    }

    [Fact]
    public void TailOverridesEarlierFallbackWithoutCopyingInvalidCandidateSuffixes()
    {
        var data = new byte[4 * 1024 * 1024];
        Tag("SYNCEDLYRICS", "fallback"u8).CopyTo(data, 0);
        var invalid = Tag("LYRICS", ""u8, 6);
        for (var i = 1; i <= 128; i++)
        {
            invalid.CopyTo(data, i * 4096);
        }

        var tail = Tag("lYrIcS", [0xD1, 0xF9, 0xB1, 0xBE]); // CP936
        tail.CopyTo(data, data.Length - tail.Length);
        using var input = new ProbeStream(data);
        using var warmup = new ProbeStream(tail);
        LocalLyricProvider.ReadEmbeddedLyricText(warmup, default);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = LocalLyricProvider.ReadEmbeddedLyricText(input, default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal("样本", value);
        Assert.True(allocated < 1024 * 1024);
        Assert.True(input.MaxReadSize <= 64 * 1024);
        Assert.InRange(input.BytesRead, input.Length, input.Length + 4);
    }

    [Fact]
    public void HighestPriorityHitStopsBeforePaddingAndMissScansOnlyOnce()
    {
        var padding = new byte[256 * 1024];
        using var hit = new ProbeStream([.. Tag("LYRICS", "header"u8), .. padding]);
        Assert.Equal("header", LocalLyricProvider.ReadEmbeddedLyricText(hit, default));
        Assert.True(hit.BytesRead < hit.Length);

        using var miss = new ProbeStream(padding);
        Assert.Null(LocalLyricProvider.ReadEmbeddedLyricText(miss, default));
        Assert.Equal(miss.Length, miss.BytesRead);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void CancellationStopsBetweenReadsDuringScanOrValueRead(int cancelAfter)
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new ProbeStream(Tag("LYRICS", new byte[512]), 64);
        input.AfterRead = () =>
        {
            if (input.BytesRead == cancelAfter * 64)
            {
                cancellation.Cancel();
            }
        };

        Assert.Throws<OperationCanceledException>(() =>
            LocalLyricProvider.ReadEmbeddedLyricText(input, cancellation.Token));
        Assert.Equal(cancelAfter * 64L, input.BytesRead);
    }

    private static byte[] Tag(string key, ReadOnlySpan<byte> value, int? declaredLength = null)
    {
        var marker = Encoding.ASCII.GetBytes(key + "=");
        return [.. BitConverter.GetBytes(declaredLength ?? (marker.Length + value.Length)), .. marker, .. value];
    }

    private sealed class ProbeStream(byte[] data, int chunk = int.MaxValue) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }
        public int MaxReadSize { get; private set; }
        public Action? AfterRead { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            MaxReadSize = Math.Max(MaxReadSize, count);
            var read = base.Read(buffer, offset, Math.Min(chunk, count));
            BytesRead += read;
            AfterRead?.Invoke();
            return read;
        }
    }
}
