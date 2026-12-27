using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;

namespace TaskbarLyrics.App;

internal sealed class AppCompositionRoot : IDisposable
{
    private const long LyricIdleMilliseconds = 10 * 60 * 1000;
    private const long BusyRetryMilliseconds = 2_000;
    private readonly JsonResolvedLyricCache _resolvedLyricCache = JsonResolvedLyricCache.CreateDefault();
    private long? _nextLyricRelease;

    // Called by the existing state refresh. Never start a cleanup timer or
    // block the dispatcher behind an in-progress lyric lookup or save.
    internal void ObserveLyricActivity(bool usingLyrics, long now)
    {
        if (usingLyrics)
        {
            _nextLyricRelease = now + LyricIdleMilliseconds;
            return;
        }

        if (_nextLyricRelease is not { } due || now < due) return;

        // A paused track can reload either store through a manual binding or
        // a rebuilt playback service without another playback/track change.
        // Recheck once per idle interval. Back off briefly if a cache is busy.
        var released = _resolvedLyricCache.TryReleaseMemory() && LyricPipelineCache.TryReleaseDefaultMemory();
        _nextLyricRelease = now + (released ? LyricIdleMilliseconds : BusyRetryMilliseconds);
    }


    private static (ILyricSource[] Sources, ILyricPayloadDecoder[] Decoders, ILyricPayloadParser[] Parsers,
        Func<TrackInfo, LyricSourceSelection> SelectSources) CreateLyricPipeline(AppSettings settings) =>
        (
            [
                new QqMusicLyricSource(),
                new KugouLyricSource(),
                new NeteaseLyricSource(),
                new LrcLibLyricSource()
            ],
            [new LyricifyPayloadDecoder()],
            [new LyricifyPayloadParser()],
            track => settings.GetLyricSourceSelection(track.SourceApp)
        );

    public LyricSyncService CreateLyricSyncService(
        AppSettings settings,
        TrackLyricOffsetStore trackLyricOffsetStore)
    {
        return new LyricSyncService(
            new Lazy<ILyricResolutionCoordinator>(() => CreatePlaybackCoordinator(settings)),
            sourceApp => TimeSpan.FromMilliseconds(settings.GetPlayerLyricOffsetMilliseconds(sourceApp)),
            (track, lyricSource) => TimeSpan.FromMilliseconds(
                trackLyricOffsetStore.GetOffsetMilliseconds(track, lyricSource)),
            prepareTrackOffsets: trackLyricOffsetStore.PrepareAsync);
    }

    private ILyricResolutionCoordinator CreatePlaybackCoordinator(AppSettings settings)
    {
        var pipeline = CreateLyricPipeline(settings);
        var localProvider = settings.EnableLocalLyrics && settings.LocalMusicFolders.Count > 0
            ? new LocalLyricProvider(settings.LocalMusicFolders)
            : null;
        return new LyricResolutionCoordinator(
            pipeline.Sources,
            pipeline.Decoders,
            pipeline.Parsers,
            LyricPipelineCache.CreateDefault(),
            localProvider: localProvider,
            resolvedLyricCache: _resolvedLyricCache,
            sourceSelectionResolver: pipeline.SelectSources);
    }

    public LyricDiagnosticRunner CreateLyricDiagnosticRunner(AppSettings settings)
    {
        var pipeline = CreateLyricPipeline(settings);
        return new LyricDiagnosticRunner(
            pipeline.Sources,
            pipeline.Decoders,
            pipeline.Parsers,
            sourceSelectionResolver: pipeline.SelectSources);
    }

    public ValueTask<ResolvedLyricCacheStoreResult> RememberResolvedLyricsAsync(
        TrackInfo track,
        ResolvedLyrics resolvedLyrics,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_resolvedLyricCache.StoreWithResult(
            track, resolvedLyrics, LyricSourceSelection.ManualCacheContext));
    }

    public void ClearLyricCache()
    {
        LyricPipelineCache.ClearDefault();
        _resolvedLyricCache.Clear();
    }

    public void Dispose() => _resolvedLyricCache.Dispose();

    public LocalMediaCoverProvider? CreateLocalMediaCoverProvider(AppSettings settings)
    {
        return settings.EnableLocalLyrics && settings.LocalMusicFolders.Count > 0
            ? new LocalMediaCoverProvider(settings.LocalMusicFolders)
            : null;
    }
}
