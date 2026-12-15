using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

[Collection("Product data root")]
public sealed class LyricCacheClearingTests : IDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly TrackInfo Track = new("id", "Synthetic", "Artist", "Album", "test", TimeSpan.FromMinutes(3));
    private static readonly LyricProviderId Provider = KnownLyricProviders.Netease;
    private static readonly SourceTrackCandidate Candidate = new(Provider, "candidate", Track.Title,
        [Track.Artist], Track.Album, Track.Duration, "exact", new Dictionary<string, string>());
    private static readonly ParsedLyrics Content = new([new ParsedLyricLine(TimeSpan.Zero, null, "synthetic")],
        LyricTimingKind.LineTimed, LyricTimingProvenance.Synthetic, LyricPayloadFormat.Lrc);
    private static readonly ResolvedLyrics Result = new(Content, Provider, Candidate.CandidateId,
        LyricAcquisitionKind.Remote, new Dictionary<string, string>());

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-lyric-clear-");
    private readonly LyricPipelineCache _pipeline;
    private readonly JsonResolvedLyricCache _resolved;

    public LyricCacheClearingTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.ConfigureForApplicationRoot(_root.FullName);
        _pipeline = LyricPipelineCache.CreateDefault();
        _resolved = JsonResolvedLyricCache.CreateDefault();
    }

    public void Dispose()
    {
        _resolved.Dispose();
        AppDataPaths.ResetForTests();
        _root.Delete(recursive: true);
    }

    [Fact]
    public void StorageClearThenNewWriteCannotResurrectOldKeysOrRemovePersonalData()
    {
        if (!OperatingSystem.IsWindows()) return;
        var old = Raw("old");
        var fresh = Raw("fresh");
        StorePair(old);
        Assert.True(_resolved.Store(Track, Result));
        Assert.True(_resolved.Store(Track, Result, LyricSourceSelection.ManualCacheContext));
        var offsets = Path.Combine(AppDataPaths.LyricsDirectory, "user_data.db");
        File.WriteAllText(offsets, "offset sentinel");

        LyricPipelineCache.ClearDefaultWithStorage(new DataBackupService().ClearCache);
        AssertPair(_pipeline, old, false);
        StorePair(fresh);
        var reopened = ReopenPipeline();
        AssertPair(reopened, old, false);
        AssertPair(reopened, fresh, true);
        using var disk = JsonResolvedLyricCache.CreateDefault();
        Assert.True(disk.TryGet(Track, out _));
        Assert.True(disk.TryGet(Track, LyricSourceSelection.ManualCacheContext, out _));
        Assert.Equal("offset sentinel", File.ReadAllText(offsets));
    }

    [Fact]
    public void PartialStorageFailureDropsOnlyKeysMissingOnDisk()
    {
        var old = Raw("old");
        StorePair(old);
        Assert.Throws<IOException>(() => LyricPipelineCache.ClearDefaultWithStorage(() =>
        {
            File.Delete(Path.Combine(AppDataPaths.LyricCacheDirectory, "lyric-pipeline-raw-v1.json"));
            throw new IOException("synthetic interruption");
        }));

        Assert.False(_pipeline.TryGetRaw(Provider, old.CandidateId, out _, out _));
        Assert.True(_pipeline.TryGetParsed(old, "parser", "1", "1", out _, out _));
        StorePair(Raw("fresh"));
        Assert.False(ReopenPipeline().TryGetRaw(Provider, old.CandidateId, out _, out _));
    }

    [Fact]
    public void ExplicitLyricsClearKeepsItsExistingScopeSeparateFromStorageCleanup()
    {
        StorePair(Raw("keep"));
        Assert.True(_resolved.Store(Track, Result));
        Assert.True(_resolved.Store(Track, Result, "player"));
        Assert.True(_resolved.Store(Track, Result, LyricSourceSelection.ManualCacheContext));
        _resolved.Clear();
        AssertPair(_pipeline, Raw("keep"), true);
        Assert.True(_resolved.Store(Track with { Title = "New" }, Result));
        using var disk = JsonResolvedLyricCache.CreateDefault();
        foreach (var cache in new[] { _resolved, disk })
        {
            Assert.False(cache.TryGet(Track, out _));
            Assert.False(cache.TryGet(Track, "player", out _));
            Assert.False(cache.TryGet(Track, LyricSourceSelection.ManualCacheContext, out _));
        }
    }

    [Fact]
    public async Task StorageClearDuringParsingFencesAllCoordinatorsSharingTheDefaultCache()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = new SyntheticSource { PauseParsing = true };
        var second = new SyntheticSource { PauseParsing = true };
        using var a = Coordinator(first);
        using var b = Coordinator(second);
        var one = a.ResolveAsync(Track);
        var two = b.ResolveAsync(Track);
        await Task.WhenAll(first.Paused.Task, second.Paused.Task).WaitAsync(WaitLimit);
        LyricPipelineCache.ClearDefaultWithStorage(new DataBackupService().ClearCache);
        _resolved.Clear();
        var newer = new ResolvedLyrics(Content, Provider, "newer", Result.Acquisition, Result.Diagnostics);
        Assert.True(_resolved.Store(Track, newer, "player"));
        first.Release.SetResult();
        second.Release.SetResult();
        var results = await Task.WhenAll(one, two).WaitAsync(WaitLimit);
        Assert.All(results, result => Assert.NotNull(result));
        AssertCandidateCached(false);
        using var disk = JsonResolvedLyricCache.CreateDefault();
        foreach (var cache in new[] { _resolved, disk })
        {
            Assert.True(cache.TryGet(Track, "player", out var saved));
            Assert.Equal(newer.CandidateId, saved!.CandidateId);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task ClearDuringSearchFencesOnlyTheClearedLayers(bool pipeline, bool results, bool preferred)
    {
        var source = new SyntheticSource { PauseSearch = true, Preferred = preferred };
        using var coordinator = Coordinator(source);
        var request = coordinator.ResolveAsync(Track);
        await source.Paused.Task.WaitAsync(WaitLimit);
        if (pipeline) LyricPipelineCache.ClearDefault();
        if (results) _resolved.Clear();
        source.Release.SetResult();
        Assert.NotNull(await request.WaitAsync(WaitLimit));

        AssertCandidateCached(!pipeline);
        using (var disk = JsonResolvedLyricCache.CreateDefault())
        {
            Assert.Equal(!results, _resolved.TryGet(Track, "player", out _));
            Assert.Equal(!results, disk.TryGet(Track, "player", out _));
        }

        _resolved.Clear();
        Assert.NotNull(await coordinator.ResolveAsync(Track).WaitAsync(WaitLimit));
        AssertCandidateCached(true);
        Assert.True(_resolved.TryGet(Track, "player", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateFinishingAfterClearCannotWriteOrInvalidateNewerContent(bool reject)
    {
        var source = new SyntheticSource { PauseParsing = true, Reject = reject };
        using var coordinator = Coordinator(source);
        var request = coordinator.ResolveCandidateAsync(Track, Candidate);
        await source.Paused.Task.WaitAsync(WaitLimit);
        LyricPipelineCache.ClearDefault();
        if (reject) StorePair(Raw(Candidate.CandidateId));
        source.Release.SetResult();
        var result = await request.WaitAsync(WaitLimit);
        if (reject)
        {
            Assert.Null(result);
            AssertPair(_pipeline, Raw(Candidate.CandidateId), true);
            AssertPair(ReopenPipeline(), Raw(Candidate.CandidateId), true);
        }
        else
        {
            Assert.NotNull(result);
            AssertCandidateCached(false);
        }
    }

    [Fact]
    public async Task ParserIgnoringCallerCancellationCannotPopulateEitherCache()
    {
        var source = new SyntheticSource { PauseParsing = true };
        using var coordinator = Coordinator(source);
        using var cancellation = new CancellationTokenSource();
        var request = coordinator.ResolveAsync(Track, cancellation.Token);
        await source.Paused.Task.WaitAsync(WaitLimit);
        cancellation.Cancel();
        source.Release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(WaitLimit));
        AssertCandidateCached(false);
        Assert.False(_resolved.TryGet(Track, "player", out _));
        using var disk = JsonResolvedLyricCache.CreateDefault();
        Assert.False(disk.TryGet(Track, "player", out _));
    }

    private LyricResolutionCoordinator Coordinator(SyntheticSource source) => new(
        [source], [], [source], _pipeline, mappingResolver: source,
        trustPolicy: new LyricProviderTrustPolicy([Provider], [Provider]),
        sourceTimeout: TimeSpan.FromSeconds(30), resolvedLyricCache: _resolved,
        sourceSelectionResolver: _ => new LyricSourceSelection([Provider], "player"));

    private void AssertCandidateCached(bool expected)
    {
        var parser = typeof(SyntheticSource);
        foreach (var cache in new[] { _pipeline, ReopenPipeline() })
        {
            Assert.Equal(expected, cache.TryGetRaw(Provider, Candidate.CandidateId, out _, out _));
            Assert.Equal(expected, cache.TryGetParsed(Raw(Candidate.CandidateId), parser.FullName!,
                parser.Assembly.GetName().Version!.ToString(), "2", out _, out _));
        }
    }

    private sealed class SyntheticSource : ILyricSource, ILyricPayloadParser, ILyricMappingResolver
    {
        public bool PauseSearch { get; init; }
        public bool PauseParsing { get; init; }
        public bool Preferred { get; init; }
        public bool Reject { get; init; }
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LyricProviderId ProviderId => Provider;

        public LyricMapping Resolve(TrackInfo track) =>
            new(track.Title, track.Artist, Preferred ? Provider.Value : null, false);

        public async Task<IReadOnlyList<SourceTrackCandidate>> SearchAsync(
            LyricSearchPlan plan, CancellationToken cancellationToken)
        {
            if (PauseSearch) await PauseAsync();
            return [Candidate];
        }

        public Task<RawLyricPayload?> FetchAsync(SourceTrackCandidate candidate, CancellationToken cancellationToken) =>
            Task.FromResult<RawLyricPayload?>(Raw(candidate.CandidateId));

        public bool CanParse(LyricPayloadFormat format) => true;

        public async Task<ParsedLyrics> ParseAsync(DecodedLyricPayload payload, CancellationToken cancellationToken)
        {
            if (PauseParsing) await PauseAsync();
            if (Reject) throw new FormatException("synthetic rejection");
            return Content;
        }

        private Task PauseAsync()
        {
            Paused.TrySetResult();
            // Deliberately ignore cancellation to exercise the coordinator after the await.
            return Release.Task.WaitAsync(WaitLimit + WaitLimit);
        }
    }

    private static RawLyricPayload Raw(string id) => new(Provider, id, LyricPayloadFormat.Lrc,
        "synthetic", null, false, false, new Dictionary<string, string>());

    private void StorePair(RawLyricPayload raw)
    {
        _pipeline.StoreRaw(raw, DateTimeOffset.UtcNow);
        _pipeline.StoreParsed(raw, Content, "parser", "1", "1");
    }

    private static LyricPipelineCache ReopenPipeline() => new(
        new JsonLyricCacheStore<RawLyricCacheEnvelope>(Path.Combine(AppDataPaths.LyricCacheDirectory, "lyric-pipeline-raw-v1.json")),
        new JsonLyricCacheStore<ParsedLyricCacheEnvelope>(Path.Combine(AppDataPaths.LyricCacheDirectory, "lyric-pipeline-parsed-v1.json")));

    private static void AssertPair(LyricPipelineCache cache, RawLyricPayload raw, bool expected)
    {
        Assert.Equal(expected, cache.TryGetRaw(Provider, raw.CandidateId, out _, out _));
        Assert.Equal(expected, cache.TryGetParsed(raw, "parser", "1", "1", out _, out _));
    }
}
