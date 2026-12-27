using System.Text;
using System.Text.Json;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

[Collection("Product data root")]
public sealed class LyricCacheSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-lyric-snapshot-");
    private static readonly TrackInfo Track = new("id", "Synthetic", "Artist", "Album", "test", TimeSpan.FromMinutes(4));
    private static readonly LyricProviderId Provider = KnownLyricProviders.QQMusic;
    private static readonly JsonSerializerOptions ResolvedOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public LyricCacheSnapshotTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.ConfigureForApplicationRoot(_root.FullName);
    }

    public void Dispose()
    {
        AppDataPaths.ResetForTests();
        _root.Delete(recursive: true);
    }

    [Fact]
    public void IdleEvictionKeepsFailedWritesAndReopensDurableEntries()
    {
        var path = Path.Combine(_root.FullName, "memory-only.json");
        Directory.CreateDirectory(path);
        var store = new JsonLyricCacheStore<string>(path);
        store.Store("first", "not saved yet");
        store.ResetMemory(persistedOnly: true);
        Assert.True(store.TryGet("first", out var value, out var source));
        Assert.Equal(LyricAcquisitionKind.MemoryCache, source);
        Assert.Equal("not saved yet", value);

        Directory.Delete(path);
        store.Store("second", "persisted");
        store.ResetMemory(persistedOnly: true);
        Assert.True(store.TryGet("first", out value, out source));
        Assert.Equal(LyricAcquisitionKind.DiskCache, source);
        Assert.Equal("not saved yet", value);
    }

    [Fact]
    public void IdleEvictionDoesNotChangeTheFileOrCurrentSelection()
    {
        var path = Path.Combine(_root.FullName, JsonResolvedLyricCache.DefaultFileName);
        using var cache = new JsonResolvedLyricCache(path);
        var song = Song();
        var result = new ResolvedLyrics(song, Provider, "choice", LyricAcquisitionKind.UserBinding,
            new Dictionary<string, string>());
        Assert.True(cache.Store(Track, result, LyricSourceSelection.ManualCacheContext));
        var expected = File.ReadAllBytes(path);
        Assert.True(cache.TryReleaseMemory());
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.True(cache.TryGet(Track, LyricSourceSelection.ManualCacheContext, out var restored));
        Assert.Equal(LyricAcquisitionKind.DiskCache, restored!.Acquisition);
        Assert.Equal("choice", restored.CandidateId);
        Assert.Equal(JsonSerializer.Serialize(song), JsonSerializer.Serialize(restored.Content));
        Assert.True(cache.TryGet(Track, LyricSourceSelection.ManualCacheContext, out var again));
        Assert.Equal(LyricAcquisitionKind.MemoryCache, again!.Acquisition);
    }

    [Fact]
    public void PipelineRetainsFailedWriteAndReusesColdEntriesAfterVersionMiss()
    {
        var rawPath = Path.Combine(_root.FullName, "raw.json");
        var parsedPath = Path.Combine(_root.FullName, "parsed.json");
        LyricPipelineCache Open() => new(new JsonLyricCacheStore<RawLyricCacheEnvelope>(rawPath),
            new JsonLyricCacheStore<ParsedLyricCacheEnvelope>(parsedPath));
        var raw = new RawLyricPayload(Provider, "old", LyricPayloadFormat.Qrc, new string('\u6b4c', 9000),
            "translation", false, false, new Dictionary<string, string>());
        var other = new RawLyricPayload(Provider, "other", raw.Format, "small", null, false, false, raw.Diagnostics);
        var first = Open();
        Directory.CreateDirectory(rawPath);
        first.StoreRaw(raw, DateTimeOffset.UnixEpoch);
        Assert.True(first.TryGetRaw(Provider, "old", out _, out var source));
        Assert.Equal(LyricAcquisitionKind.MemoryCache, source);
        Directory.Delete(rawPath);
        first.StoreRaw(other, DateTimeOffset.UtcNow);
        first.StoreParsed(raw, Song(), "parser", "1", "2");

        // The old text reader accepted non-UTF8 BOMs. A subsequent write must
        // still produce the original UTF-8 JSON dictionary, including cold keys.
        var expected = File.ReadAllText(rawPath);
        File.WriteAllText(rawPath, expected, Encoding.Unicode);
        var second = Open();
        Assert.False(second.TryGetParsed(raw, "parser", "2", "2", out _, out _));
        second.StoreParsed(other, Song(), "parser", "1", "2");
        Assert.True(second.TryGetRaw(Provider, "old", out var restored, out source));
        Assert.Equal(LyricAcquisitionKind.DiskCache, source);
        Assert.Equal(raw.OriginalLyrics, restored!.OriginalLyrics);
        Assert.True(second.TryGetParsed(restored, "parser", "1", "2", out _, out source));
        Assert.Equal(LyricAcquisitionKind.MemoryCache, source);
        second.Invalidate(Provider, "other");

        var third = Open();
        Assert.True(third.TryGetParsed(raw, "parser", "1", "2", out var lyrics, out source));
        Assert.Equal(LyricAcquisitionKind.DiskCache, source);
        Assert.Equal(JsonSerializer.Serialize(Song()), JsonSerializer.Serialize(lyrics));
        Assert.True(third.TryGetRaw(Provider, "old", out _, out _));
        Assert.False(third.TryGetRaw(Provider, "other", out _, out _));
        Assert.False(third.TryGetParsed(other, "parser", "1", "2", out _, out _));
    }

    [Fact]
    public void FailedResolvedWriteRestoresBothValueAndFirstDiskHitThenPersistsOtherKeys()
    {
        var path = Path.Combine(_root.FullName, JsonResolvedLyricCache.DefaultFileName);
        var other = Track with { Title = "Other" };
        const string context = LyricSourceSelection.ManualCacheContext;
        ResolvedLyrics Result(string id) => new(Song(), Provider, id, LyricAcquisitionKind.Remote,
            new Dictionary<string, string> { ["source"] = id });
        using (var seed = new JsonResolvedLyricCache(path))
        {
            Assert.True(seed.Store(Track, Result("old"), context));
            Assert.True(seed.Store(Track, Result("auto")));
        }

        using var cache = new JsonResolvedLyricCache(path);
        Assert.False(cache.TryGet(other, out _));
        File.Move(path, path + ".old");
        Directory.CreateDirectory(path);
        Assert.False(cache.Store(Track, Result("rejected"), context));
        Assert.False(cache.Store(other, Result("rejected")));
        Assert.False(cache.TryGet(other, out _));
        Assert.True(cache.TryGet(Track, context, out var saved));
        Assert.Equal("old", saved!.CandidateId);
        Assert.Equal(LyricAcquisitionKind.DiskCache, saved.Acquisition);
        Assert.True(cache.TryGet(Track, context, out saved));
        Assert.Equal(LyricAcquisitionKind.MemoryCache, saved!.Acquisition);

        Directory.Delete(path);
        Assert.True(cache.Store(other, Result("new")));
        var bytes = File.ReadAllBytes(path);
        var envelope = JsonSerializer.Deserialize<ResolvedLyricCacheEnvelope>(bytes, ResolvedOptions)!;
        Assert.Equal(JsonResolvedLyricCache.CurrentVersion, envelope.Version);
        Assert.Equal(3, envelope.Entries!.Count);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(envelope, ResolvedOptions), bytes);

        using var reopened = new JsonResolvedLyricCache(path);
        Assert.True(reopened.TryGet(Track, context, out var manual));
        Assert.Equal("old", manual!.Diagnostics["source"]);
        Assert.True(reopened.TryGet(Track, out var automatic));
        Assert.Equal("auto", automatic!.CandidateId);
        Assert.True(reopened.TryGet(other, out var added));
        Assert.Equal("new", added!.CandidateId);
    }

    [Fact]
    public void LegacyMigrationRepairsBadKeysButNeverOverwritesAnUnreadableSelectionFile()
    {
        var path = Path.Combine(_root.FullName, JsonResolvedLyricCache.DefaultFileName);
        var legacy = Path.Combine(_root.FullName, JsonResolvedLyricCache.LegacyFileName);
        var entry = new ResolvedLyricCacheEntry(Track.Id, Track.Title, Track.Artist, Track.Album,
            Track.SourceApp, Track.Duration, null, Provider.Value, "first", LyricAcquisitionKind.Remote,
            new Dictionary<string, string>(), Song());
        var bindings = new[] { entry, entry with { CandidateId = "last" } };
        File.WriteAllBytes(legacy, JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Bindings = bindings }, ResolvedOptions));
        using (var migrated = new JsonResolvedLyricCache(path))
        {
            Assert.True(migrated.TryGet(Track, out var selected));
            Assert.Equal("last", selected!.CandidateId);
            Assert.False(File.Exists(legacy));
        }

        var envelope = JsonSerializer.Deserialize<ResolvedLyricCacheEnvelope>(File.ReadAllBytes(path), ResolvedOptions)!;
        var entries = new Dictionary<string, ResolvedLyricCacheEntry>(envelope.Entries!) { ["bad-key"] = entry };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new ResolvedLyricCacheEnvelope(1, entries), ResolvedOptions));
        using (var repaired = new JsonResolvedLyricCache(path))
        {
            Assert.True(repaired.TryGet(Track, out var selected));
            Assert.Equal("last", selected!.CandidateId);
        }
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(envelope, ResolvedOptions), File.ReadAllBytes(path));

        File.WriteAllText(path, "{");
        using var unreadable = new JsonResolvedLyricCache(path);
        Assert.False(unreadable.TryGet(Track, out _));
        Assert.True(unreadable.TryReleaseMemory());
        Assert.False(unreadable.Store(Track, new ResolvedLyrics(Song(), Provider, "new",
            LyricAcquisitionKind.Remote, new Dictionary<string, string>())));
        Assert.Equal("{", File.ReadAllText(path));
    }

    private static ParsedLyrics Song()
    {
        var lines = Enumerable.Range(0, 70).Select(i =>
        {
            var start = TimeSpan.FromSeconds(i * 3);
            var segments = Enumerable.Range(0, 12).Select(j => new ParsedLyricSegment(
                start + TimeSpan.FromMilliseconds(j * 250), start + TimeSpan.FromMilliseconds((j + 1) * 250),
                ((char)(0x4e00 + i * 12 + j)).ToString())).ToArray();
            return new ParsedLyricLine(start, start + TimeSpan.FromSeconds(3),
                string.Concat(segments.Select(segment => segment.Text)), $"translation {i}", segments, i == 0);
        }).ToArray();
        return new ParsedLyrics(lines, LyricTimingKind.CharacterTimed, LyricTimingProvenance.ProviderSupplied,
            LyricPayloadFormat.Qrc);
    }
}
