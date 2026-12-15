using System.IO;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class LocalMediaCoverProviderTests
{
    private static readonly byte[] JpegStart = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] JpegEnd = [0xFF, 0xD9];
    private static readonly byte[] PngStart = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngEnd = [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothMarkersCanSpanShortReads(bool png)
    {
        using var provider = new LocalMediaCoverProvider([]);
        var start = png ? PngStart : JpegStart;
        var end = png ? PngEnd : JpegEnd;
        const int chunk = 137;
        byte[] expected = [.. start, .. Padding(chunk - start.Length), .. end];
        using var input = new ProbeStream([.. Padding(chunk - 1), .. expected], chunk);
        Assert.Equal(expected, provider.ReadEmbeddedCover(input, default));
    }

    [Fact]
    public void LaterJpegTakesPriorityButInvalidFirstJpegFallsBackToPng()
    {
        using var provider = new LocalMediaCoverProvider([]);
        byte[] png = [.. PngStart, .. Padding(160), .. PngEnd];
        byte[] jpeg = [.. JpegStart, .. Padding(124), .. JpegEnd];
        using var valid = new ProbeStream([.. png, .. Padding(80_000), .. jpeg, .. Padding(300_000)]);
        Assert.Equal(jpeg, provider.ReadEmbeddedCover(valid, default));
        Assert.True(valid.BytesRead < valid.Length);

        byte[] tooShort = [.. JpegStart, .. Padding(123), .. JpegEnd];
        using var invalid = new ProbeStream([.. tooShort, .. jpeg, .. png]);
        Assert.Equal(png, provider.ReadEmbeddedCover(invalid, default));
        using var truncated = new ProbeStream([.. PngStart, .. Padding(200), .. JpegStart]);
        Assert.Null(provider.ReadEmbeddedCover(truncated, default));
    }

    [Theory]
    [InlineData(512 * 1024, true)]
    [InlineData(512 * 1024 + 1, false)]
    public void FrameLimitAppliesAfterEmbeddedImageSelection(int size, bool accepted)
    {
        using var provider = new LocalMediaCoverProvider([]);
        var jpeg = new byte[size];
        JpegStart.CopyTo(jpeg, 0);
        JpegEnd.CopyTo(jpeg, size - JpegEnd.Length);
        byte[] png = [.. PngStart, .. Padding(200), .. PngEnd];
        using var input = new ProbeStream([.. png, .. jpeg]);
        var result = provider.ReadEmbeddedCover(input, default);
        if (accepted) Assert.Equal(jpeg, result);
        else
        {
            Assert.Null(result);
            Assert.Equal(input.Length, input.BytesRead);
        }
    }

    [Fact]
    public void RejectsTenMiBJpegAndStillFindsTailPngWithBoundedReads()
    {
        using var provider = new LocalMediaCoverProvider([]);
        const int limit = 10 * 1024 * 1024;
        byte[] png = [.. PngStart, .. Padding(200), .. PngEnd];
        var data = new byte[limit + png.Length];
        JpegStart.CopyTo(data, 0);
        JpegEnd.CopyTo(data, limit - JpegEnd.Length);
        png.CopyTo(data, limit);
        using var input = new ProbeStream(data);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var cover = provider.ReadEmbeddedCover(input, default);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(png, cover);
        Assert.True(allocated < 1024 * 1024);
        Assert.Equal(data.LongLength + png.Length, input.BytesRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationOrDisposalStopsTheScanBetweenReads(bool dispose)
    {
        using var provider = new LocalMediaCoverProvider([]);
        using var cancellation = new CancellationTokenSource();
        using var input = new ProbeStream([.. Padding(512), .. JpegStart, .. Padding(200), .. JpegEnd], 64);
        input.AfterRead = dispose ? provider.Dispose : cancellation.Cancel;
        Assert.Null(provider.ReadEmbeddedCover(input, cancellation.Token));
        Assert.Equal(64L, input.BytesRead);
    }

    [Fact]
    public void MissesAndHitsFollowSourceChangesAndSidecarPriority()
    {
        using var files = new GeneratedFiles();
        const string stem = "01 - [Writer] Paper";
        var audio = files.Write(stem + ".flac", Padding(256));
        using var provider = files.OpenProvider(1);
        var track = Track("Paper");
        Assert.Null(provider.TryGetCover(track));

        byte[] jpeg = [.. JpegStart, .. Padding(200), .. JpegEnd];
        File.WriteAllBytes(audio, jpeg);
        Assert.Equal(jpeg, provider.TryGetCover(track));
        var folder = Padding(213);
        files.Write("folder.jpg", folder);
        Assert.Equal(folder, provider.TryGetCover(track));
        var specific = Padding(310);
        var sidecar = files.Write(stem + ".webp", specific);
        Assert.Equal(specific, provider.TryGetCover(track));

        var modified = File.GetLastWriteTimeUtc(sidecar);
        specific[0] ^= 1;
        File.WriteAllBytes(sidecar, specific);
        File.SetLastWriteTimeUtc(sidecar, modified.AddMinutes(-1));
        Assert.Equal(specific, provider.TryGetCover(track));
        File.Delete(sidecar);
        Assert.Equal(folder, provider.TryGetCover(track));
        Assert.Null(provider.TryGetCover(track, new CancellationToken(true)));
        provider.Dispose();
        Assert.Null(provider.TryGetCover(track));
    }

    [Fact]
    public void OversizedSidecarStillShadowsEmbeddedCoverWithoutLoadingIt()
    {
        using var files = new GeneratedFiles();
        files.Write("Paper.ogg", [.. JpegStart, .. Padding(200), .. JpegEnd]);
        using var provider = files.OpenProvider(1);
        var track = Track("Paper");
        Assert.NotNull(provider.TryGetCover(track));

        var path = files.Write("cover.jpeg", Padding(1));
        using (var output = File.Open(path, FileMode.Append))
        {
            var block = Padding(64 * 1024);
            for (var i = 0; i < 160; i++)
            {
                output.Write(block);
            }
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var cover = provider.TryGetCover(track);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(cover);
        Assert.True(allocated < 1024 * 1024);
    }

    [Theory]
    [InlineData(8, 256)]
    [InlineData(2, 512 * 1024)]
    public void CountAndByteBudgetsEvictLeastRecentlyUsedSource(int capacity, int size)
    {
        using var files = new GeneratedFiles();
        var titles = new[] { "Paper", "Cloud", "Ink", "Wood", "Brick", "Sand", "Glass", "Stone", "Metal" };
        var bytes = Padding(size);
        foreach (var title in titles.Take(capacity + 1))
        {
            files.Write(title + ".mp3", Padding(32));
            files.Write(title + ".png", bytes);
        }

        using var provider = files.OpenProvider(capacity + 1);
        byte[] Read(int i) => Assert.IsType<byte[]>(provider.TryGetCover(Track(titles[i])));
        var first = Read(0);
        var second = Read(1);
        for (var i = 2; i < capacity; i++)
        {
            Read(i);
        }

        Assert.Same(first, Read(0));
        Read(capacity);
        Assert.Same(first, Read(0));
        Assert.NotSame(second, Read(1));
    }

    // Synthetic markers and deterministic filler only. Never decode images or audio.
    private static byte[] Padding(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] &= 0x7F;
        }

        return bytes;
    }

    private static TrackInfo Track(string title) => new(title, title, "Writer", "", "fixture", TimeSpan.Zero);

    private sealed class ProbeStream(byte[] data, int chunk = int.MaxValue) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }
        public Action? AfterRead { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Assert.InRange(count, 1, 64 * 1024);
            var read = base.Read(buffer, offset, Math.Min(count, chunk));
            BytesRead += read;
            AfterRead?.Invoke();
            return read;
        }
    }

    private sealed class GeneratedFiles : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-cover-");

        public string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(_root.FullName, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public LocalMediaCoverProvider OpenProvider(int count)
        {
            using var lease = LocalMediaIndexRegistry.Acquire([_root.FullName]);
            Assert.True(SpinWait.SpinUntil(() => lease.GetSnapshot().Files.Count == count, TimeSpan.FromSeconds(5)));
            return new LocalMediaCoverProvider([_root.FullName]);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
