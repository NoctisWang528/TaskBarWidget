using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace TaskbarLyrics.App;

internal static class CoverIdentity
{
    public static string FromSnapshot(PlaybackSnapshot snapshot)
    {
        if (snapshot.Track is not { } track) return string.Empty;
        var metadata = FromMetadata(track.SourceApp, track.SongId, track.Title, track.Artist, track.Album);
        // Different browsers can expose identical normalized metadata. The
        // artwork belongs to the originating session, not the generic source.
        return string.IsNullOrWhiteSpace(snapshot.SourceAppUserModelId)
            ? metadata
            : Compose("session", snapshot.SourceAppUserModelId, metadata);
    }

    public static string FromMetadata(
        string? sourceApp,
        string? songId,
        string? title,
        string? artist,
        string? album)
    {
        var normalizedSource = Normalize(sourceApp);
        var normalizedSongId = Normalize(songId);
        return !string.IsNullOrEmpty(normalizedSongId)
            ? Compose("song", normalizedSource, normalizedSongId)
            : Compose(
                "metadata",
                normalizedSource,
                Normalize(title),
                Normalize(artist),
                Normalize(album));
    }

    private static string Compose(string scope, params string[] parts)
    {
        var builder = new StringBuilder(scope);
        foreach (var part in parts)
        {
            builder.Append('|').Append(part.Length).Append(':').Append(part);
        }

        return builder.ToString();
    }

    private static string Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

internal sealed class CoverVisualTransitionState
{
    // The media frame accepts the same encoded image size from all sources.
    internal const int MaximumImageBytes = 512 * 1024;

    internal static readonly TimeSpan DefaultRetention = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Players can report a new track several hundred milliseconds before publishing its artwork.
    /// </summary>
    internal static readonly TimeSpan DefaultFallbackSettleDelay = TimeSpan.FromMilliseconds(800);

    private readonly TimeSpan _retention;
    private readonly TimeSpan _fallbackSettleDelay;
    private readonly Func<DateTimeOffset> _utcNow;
    private DateTimeOffset _transitionDeadlineUtc;
    private DateTimeOffset _fallbackSettleDeadlineUtc;

    internal CoverVisualTransitionState()
        : this(DefaultRetention, DefaultFallbackSettleDelay, () => DateTimeOffset.UtcNow)
    {
    }

    internal CoverVisualTransitionState(TimeSpan retention, Func<DateTimeOffset> utcNow)
        : this(retention, DefaultFallbackSettleDelay, utcNow)
    {
    }

    internal CoverVisualTransitionState(
        TimeSpan retention,
        TimeSpan fallbackSettleDelay,
        Func<DateTimeOffset> utcNow)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retention, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(fallbackSettleDelay, TimeSpan.Zero);

        _retention = retention;
        _fallbackSettleDelay = fallbackSettleDelay;
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
    }

    internal string RequestedIdentity { get; private set; } = string.Empty;

    internal string VisualIdentity { get; private set; } = string.Empty;

    internal bool Begin(string? identity)
    {
        var normalizedIdentity = (identity ?? string.Empty).Trim();
        if (string.Equals(RequestedIdentity, normalizedIdentity, StringComparison.Ordinal))
        {
            return false;
        }

        RequestedIdentity = normalizedIdentity;
        var now = _utcNow();
        _transitionDeadlineUtc = string.IsNullOrEmpty(normalizedIdentity)
            ? now
            : now + _retention;
        _fallbackSettleDeadlineUtc = string.IsNullOrEmpty(normalizedIdentity)
            ? now
            : now + _fallbackSettleDelay;
        return true;
    }

    internal bool IsVisualFor(string? identity)
    {
        return string.Equals(VisualIdentity, identity ?? string.Empty, StringComparison.Ordinal);
    }

    internal bool ShouldRetainPreviousVisual()
    {
        return !string.IsNullOrEmpty(RequestedIdentity) &&
               !IsVisualFor(RequestedIdentity) &&
               _utcNow() < _transitionDeadlineUtc;
    }

    /// <summary>
    /// True right after a track change while its artwork may still be arriving. The caller holds the
    /// previous visual instead of switching to the fallback icon, so a late cover cannot flash the
    /// fallback in and immediately replace it.
    /// </summary>
    internal bool ShouldDebounceFallback()
    {
        return VisualIdentity.Length > 0 &&
               !string.IsNullOrEmpty(RequestedIdentity) &&
               !IsVisualFor(RequestedIdentity) &&
               _utcNow() < _fallbackSettleDeadlineUtc;
    }

    // The frame holds the encoded visual. Do not keep its raw input alive
    // just to recognize repeated SMTC samples or an identical replacement.
    private WeakReference<byte[]>? _visualBytes;

    internal bool CanReuseImage(string identity, byte[]? incoming)
    {
        if (_visualBytes is null || !IsVisualFor(identity)) return false;
        if (incoming is not { Length: > 0 and <= MaximumImageBytes }) return true;
        return _visualBytes.TryGetTarget(out var previous) &&
            (ReferenceEquals(previous, incoming) || previous.AsSpan().SequenceEqual(incoming));
    }

    internal void MarkVisual(string identity, byte[]? bytes)
    {
        VisualIdentity = identity;
        _visualBytes = bytes is { Length: > 0 and <= MaximumImageBytes } ? new(bytes) : null;
    }
}

internal sealed record ProcessFallbackObservation(
    string? Source,
    string InferredTitle,
    string InferredArtist,
    bool ProcessQuerySucceeded = true);

internal sealed class ProcessFallbackDetectionCache
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private sealed record Entry(ProcessFallbackObservation? Observation, DateTimeOffset RefreshAt);

    private readonly Func<CancellationToken, ProcessFallbackObservation> _detect;
    private readonly Func<DateTimeOffset> _utcNow;
    private Entry _entry = new(null, default);

    internal ProcessFallbackDetectionCache(
        Func<CancellationToken, ProcessFallbackObservation> detect, Func<DateTimeOffset>? utcNow = null)
    {
        _detect = detect;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    internal ProcessFallbackObservation GetOrRefresh(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = Volatile.Read(ref _entry);
        var now = _utcNow();
        if (entry.Observation is { } cached && now < entry.RefreshAt) return cached;

        // Inspect processes outside the event gate. A concurrent change of
        // recognition order must not repopulate the cache with the old order.
        var observation = _detect(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.CompareExchange(ref _entry, new(observation, now + RefreshInterval), entry);
        return observation;
    }

    internal void Invalidate() => Volatile.Write(ref _entry, new(null, default));
}

// Accessed under the provider's event gate. Each read owns its cancellation source until
// completion, even when a new session publishes the same track identity.
internal sealed class SmtcCoverCache
{
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private string? _identity;
    private CancellationTokenSource? _pending;
    private DateTimeOffset? _retryAfter;

    internal byte[]? Bytes { get; private set; }
    internal bool IsLoading => _pending is not null;
    internal bool RetryDue(DateTimeOffset now) => _retryAfter <= now;

    internal void DeferDueRetry(DateTimeOffset now)
    {
        if (RetryDue(now)) _retryAfter = now + RetryInterval;
    }

    internal void Clear()
    {
        var pending = _pending;
        _pending = null;
        _identity = null;
        Bytes = null;
        _retryAfter = null;
        // Never invoke WinRT cancellation callbacks while holding the provider lock.
        if (pending is not null) _ = pending.CancelAsync();
    }

    internal CancellationTokenSource? Begin(string identity, bool hasThumbnail, DateTimeOffset now)
    {
        if (_identity != identity) Clear();
        if (Bytes is not null || IsLoading) return null;
        if (!hasThumbnail)
        {
            // Delay polling, but accept a newly supplied thumbnail immediately.
            _identity = null;
            _retryAfter = now + RetryInterval;
            return null;
        }

        if (now < _retryAfter) return null;
        _identity = identity;
        _retryAfter = null;
        return _pending = new CancellationTokenSource(ReadTimeout);
    }

    internal bool Complete(CancellationTokenSource read, byte[]? bytes, DateTimeOffset now)
    {
        if (!ReferenceEquals(read, _pending)) return false;
        _pending = null;
        Bytes = read.IsCancellationRequested ? null : bytes;
        _retryAfter = Bytes is null ? now + RetryInterval : null;
        return true;
    }
}

public sealed class SmtcMusicSessionProvider : IMusicSessionProvider, IMediaPlaybackController, IPlayerRecognitionController, IDisposable
{
    private string? _selectedSourceId;
    private readonly Func<long> _tickCount;

    internal event Action? Invalidated;

    public SmtcMusicSessionProvider() : this(() => Environment.TickCount64) { }
    internal SmtcMusicSessionProvider(
        Func<long> tickCount,
        Func<CancellationToken, Task<GlobalSystemMediaTransportControlsSessionManager?>>? requestManager = null)
    {
        _tickCount = tickCount;
        _requestManager = requestManager;
        _processFallbackDetectionCache = new(InspectProcessFallback);
    }

    internal void SelectSource(string sourceId)
    {
        lock (_eventGate)
        {
            if (_isDisposed != 0) return;
            _selectedSourceId = string.IsNullOrWhiteSpace(sourceId) ? null : sourceId;
            ResetPlaybackTransitionLocked();
        }
        Invalidate();
    }

    internal IReadOnlyList<TaskBarWidgets.Media.Integration.MediaSourceChoice> GetSourceChoices() =>
        GetSourceChoicesCached();

    internal (bool Previous, bool Next, bool PlayPause) GetControlCapabilities()
    {
        var manager = _manager;
        var session = manager is null ? null : SelectSessionForControl(manager);
        if (session is null) return (false, false, false);
        var playback = GetSessionPlaybackState(session);
        return (playback.Previous, playback.Next, playback.PlayPause);
    }
    private static readonly Regex TitleArtistRegex = new(
        @"^(?<title>.+?)\s*[-|—]\s*(?<artist>.+)$",
        RegexOptions.Compiled);

    private readonly Func<CancellationToken, Task<GlobalSystemMediaTransportControlsSessionManager?>>? _requestManager;
    private readonly SemaphoreSlim _managerLock = new(1, 1);
    private readonly TimelinePositionStrategyRegistry _timelineStrategyRegistry = TimelinePositionStrategyRegistry.CreateDefault();
    private readonly ActiveSessionCache<GlobalSystemMediaTransportControlsSession> _activeSessionCache = new();
    private readonly DouyinPlaybackGate _douyinPlayback = new();
    private PlaybackSnapshot? _lastRawSnapshot;
    private int _playbackRevision;
    private readonly ProcessFallbackDetectionCache _processFallbackDetectionCache;
    private volatile GlobalSystemMediaTransportControlsSessionManager? _manager;
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _subscribedSessions =
        new(ReferenceEqualityComparer.Instance);
    private GlobalSystemMediaTransportControlsSession[] _sessionCache = [];
    private readonly Dictionary<GlobalSystemMediaTransportControlsSession, SessionPlaybackState> _sessionPlaybackCache =
        new(ReferenceEqualityComparer.Instance);
    private readonly object _eventGate = new();
    private CachedMediaMetadata? _metadataCache;
    private bool _metadataRefreshRequested;
    private readonly SmtcCoverCache _cover = new();
    private bool _sessionCacheValid;
    private IReadOnlyList<TaskBarWidgets.Media.Integration.MediaSourceChoice> _sourceChoicesCache = [];
    private bool _sourceChoicesCacheValid;
    private long _playbackCacheGeneration;
    private SmtcTimelineDiagnostics? _lastTimelineDiagnostics;
    private string? _currentLyricSourceApp;
    private int _currentPlayerLyricOffsetMilliseconds;
    private int _currentTrackLyricOffsetMilliseconds;
    private volatile PlayerRecognition _recognition = new(null, null, null);
    private string _lastQqMetadataDiagnosticsKey = string.Empty;
    private int _coverReadSequence;
    private string _lastCoverThumbnailDiagnosticsKey = string.Empty;
    private string _lastMediaPropertiesErrorKey = string.Empty;
    private DateTimeOffset _nextMediaPropertiesErrorLogUtc;
    private string _lastPlaybackStateRefreshErrorKey = string.Empty;
    private DateTimeOffset _nextPlaybackStateRefreshErrorLogUtc;
    private string _lastSessionReadErrorKey = string.Empty;
    private DateTimeOffset _nextSessionReadErrorLogUtc;
    private int _isDisposed;

    public void SetRecognitionOrder(
        IReadOnlyList<string>? order,
        IReadOnlyCollection<string>? enabledSources = null,
        IReadOnlyCollection<string>? customSources = null)
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;
        var recognition = new PlayerRecognition(order, enabledSources, customSources);
        lock (_eventGate)
        {
            if (_isDisposed != 0) return;
            _recognition = recognition;
            _processFallbackDetectionCache.Invalidate();
            ResetPlaybackTransitionLocked();
        }
        Invalidate();
    }

    private void ResetPlaybackTransitionLocked()
    {
        _douyinPlayback.Reset();
        _lastRawSnapshot = new(false, TimeSpan.Zero, null);
        _activeSessionCache.Clear();
        InvalidateCache(metadata: true, sources: true);
    }

    internal PlaybackSnapshot CommitPlaybackSnapshot(PlaybackSnapshot raw)
    {
        lock (_eventGate)
        {
            if (_isDisposed != 0) return new(false, TimeSpan.Zero, null);
            _lastRawSnapshot = raw;
            return _douyinPlayback.Observe(raw, _tickCount());
        }
    }

    public SmtcTimelineDiagnostics? GetLastTimelineDiagnostics()
    {
        return _lastTimelineDiagnostics;
    }

    internal PlaybackSnapshot RefreshPlaybackState(PlaybackSnapshot snapshot) =>
        RefreshPlaybackState(snapshot, static (session, raw) =>
        {
            if (session is null) return raw;
            var state = ReadSessionPlaybackState(session);
            return raw with { IsPlaying = state.IsPlaying, CanSeek = state.CanSeek };
        });

    internal PlaybackSnapshot RefreshPlaybackState(
        PlaybackSnapshot snapshot,
        Func<GlobalSystemMediaTransportControlsSession?, PlaybackSnapshot, PlaybackSnapshot> read)
    {
        // Retained Douyin output must never become the raw input for a new loss deadline.
        PlaybackSnapshot? raw;
        GlobalSystemMediaTransportControlsSession? session;
        long generation;
        lock (_eventGate)
        {
            if (_isDisposed != 0) return new(false, TimeSpan.Zero, null);
            raw = _lastRawSnapshot;
            session = _activeSessionCache.Current;
            if (session is not null && !_subscribedSessions.Contains(session))
                return _douyinPlayback.Current ?? new(false, TimeSpan.Zero, null);
            generation = _playbackCacheGeneration;
        }

        PlaybackSnapshot refreshed;
        try
        {
            refreshed = read(session, raw ?? snapshot);
        }
        catch (Exception exception)
        {
            var nowUtc = DateTimeOffset.UtcNow;
            var errorKey = $"{exception.GetType().FullName}|{exception.HResult:X8}";
            if (!string.Equals(
                    errorKey,
                    _lastPlaybackStateRefreshErrorKey,
                    StringComparison.Ordinal) ||
                nowUtc >= _nextPlaybackStateRefreshErrorLogUtc)
            {
                _lastPlaybackStateRefreshErrorKey = errorKey;
                _nextPlaybackStateRefreshErrorLogUtc = nowUtc.AddSeconds(30);
                Log.Diagnostic(
                    "SMTC",
                    $"PlaybackStateRefreshFailed Exception='{exception.GetType().Name}' " +
                    $"HResult=0x{exception.HResult:X8}");
            }

            refreshed = raw ?? snapshot;
        }

        lock (_eventGate)
        {
            if (_isDisposed != 0) return new(false, TimeSpan.Zero, null);
            if (generation != _playbackCacheGeneration || !ReferenceEquals(raw, _lastRawSnapshot) ||
                !ReferenceEquals(session, _activeSessionCache.Current))
                return _douyinPlayback.Current ?? new(false, TimeSpan.Zero, null);

            return CommitPlaybackSnapshot(refreshed);
        }
    }

    internal static PlaybackSnapshot ApplyLatestPlaybackState(
        PlaybackSnapshot snapshot,
        bool isPlaying)
    {
        return snapshot.IsPlaying == isPlaying
            ? snapshot
            : snapshot with { IsPlaying = isPlaying };
    }

    public void SetCurrentLyricSource(string? sourceApp)
    {
        _currentLyricSourceApp = sourceApp;
    }

    public string GetCurrentLyricSource()
    {
        return _currentLyricSourceApp ?? string.Empty;
    }

    public void SetCurrentLyricOffsets(int playerOffsetMilliseconds, int trackOffsetMilliseconds)
    {
        Volatile.Write(ref _currentPlayerLyricOffsetMilliseconds, playerOffsetMilliseconds);
        Volatile.Write(ref _currentTrackLyricOffsetMilliseconds, trackOffsetMilliseconds);
    }

    public LyricOffsetDiagnostics GetCurrentLyricOffsets()
    {
        var playerOffset = Volatile.Read(ref _currentPlayerLyricOffsetMilliseconds);
        var trackOffset = Volatile.Read(ref _currentTrackLyricOffsetMilliseconds);
        return new LyricOffsetDiagnostics(playerOffset, trackOffset, playerOffset + trackOffset);
    }

    public async Task TryControlAsync(MediaControlAction action, CancellationToken cancellationToken)
    {
        try
        {
            var manager = await GetManagerAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var session = manager is null ? null : SelectSessionForControl(manager);
            if (session is null)
            {
                throw new InvalidOperationException("媒体来源已关闭。");
            }

            switch (action)
            {
                case MediaControlAction.TogglePlayPause:
                    var playback = GetSessionPlaybackState(session);
                    cancellationToken.ThrowIfCancellationRequested();
                    var displayedDouyin = _douyinPlayback.ControlSourceId is { } controlId &&
                        string.Equals(controlId, session.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase);
                    // During a transition the displayed pause button must not resume a temporarily paused video.
                    if (displayedDouyin ? _douyinPlayback.Current!.IsPlaying :
                        playback.IsPlaying)
                    {
                        EnsureCommandAccepted(await session.TryPauseAsync());
                        if (displayedDouyin) ConfirmDouyinPlayback(session, false);
                    }
                    else
                    {
                        EnsureCommandAccepted(await session.TryPlayAsync());
                        if (displayedDouyin) ConfirmDouyinPlayback(session, true);
                    }
                    break;
                case MediaControlAction.PreviousTrack:
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureCommandAccepted(await session.TrySkipPreviousAsync());
                    break;
                case MediaControlAction.NextTrack:
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureCommandAccepted(await session.TrySkipNextAsync());
                    break;
                case MediaControlAction.SeekBackward:
                    await TrySeekAsync(session, TimeSpan.FromSeconds(-5), cancellationToken);
                    break;
                case MediaControlAction.SeekForward:
                    await TrySeekAsync(session, TimeSpan.FromSeconds(5), cancellationToken);
                    break;
            }
            var trackChanged = action is MediaControlAction.PreviousTrack or MediaControlAction.NextTrack;
            if (!trackChanged) Interlocked.Increment(ref _playbackRevision);
            InvalidateCache(metadata: trackChanged, sources: true);
            Invalidate();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.Warn($"SMTC media hotkey command failed: {exception}");
            throw;
        }
    }

    public Task ExecuteAsync(MediaControlAction action, CancellationToken cancellationToken) =>
        TryControlAsync(action, cancellationToken);

    private void ConfirmDouyinPlayback(GlobalSystemMediaTransportControlsSession session, bool isPlaying)
    {
        var sourceId = session.SourceAppUserModelId;
        lock (_eventGate)
        {
            // A metadata refresh does not invalidate an explicit play/pause.
            if (_isDisposed != 0 || !string.Equals(_douyinPlayback.ControlSourceId, sourceId,
                StringComparison.OrdinalIgnoreCase)) return;
            _douyinPlayback.ConfirmPlayback(isPlaying, _tickCount());
            _lastRawSnapshot = _douyinPlayback.Current;
            _activeSessionCache.Remember(session);
            Interlocked.Increment(ref _playbackRevision);
        }
    }

    public async Task SeekToAsync(TimeSpan position, CancellationToken cancellationToken)
    {
        try
        {
            var manager = await GetManagerAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var session = manager is null ? null : SelectSessionForControl(manager);
            if (session is null || !GetSessionPlaybackState(session).CanSeek)
            {
                throw new InvalidOperationException("当前媒体来源不支持调整进度。");
            }

            var timeline = session.GetTimelineProperties();
            if (timeline.EndTime <= timeline.StartTime)
            {
                throw new InvalidOperationException("当前媒体没有可用的进度范围。");
            }

            var target = TimeSpan.FromTicks(Math.Clamp(position.Ticks, timeline.StartTime.Ticks, timeline.EndTime.Ticks));
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCommandAccepted(await session.TryChangePlaybackPositionAsync(target.Ticks));
            Interlocked.Increment(ref _playbackRevision);
            InvalidateCache(metadata: false, sources: false);
            Invalidate();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.Warn($"SMTC seek command failed: {exception}");
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        lock (_eventGate)
        {
            DisconnectLocked();
            _processFallbackDetectionCache.Invalidate();
            _lastRawSnapshot = null;
            _douyinPlayback.Reset();
            _sourceChoicesCache = [];
        }
        // A request may still be waiting for its turn. Let all waiters observe
        // disposal and release normally. No semaphore wait handle is allocated.
        GC.SuppressFinalize(this);
    }

    internal static void EnsureCommandAccepted(bool accepted)
    {
        if (!accepted) throw new InvalidOperationException("播放器未接受此操作，请检查播放源是否仍可用。");
    }

    private async Task TrySeekAsync(
        GlobalSystemMediaTransportControlsSession session,
        TimeSpan offset,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timeline = session.GetTimelineProperties();
        var playback = GetSessionPlaybackState(session);
        if (!playback.CanSeek)
            throw new InvalidOperationException("当前媒体来源不支持调整进度。");
        var current = ComputeExtrapolatedPosition(
            timeline,
            playback.IsPlaying,
            DateTimeOffset.UtcNow,
            out _);
        var target = current + offset;
        if (target < timeline.StartTime)
        {
            target = timeline.StartTime;
        }
        else if (timeline.EndTime > timeline.StartTime && target > timeline.EndTime)
        {
            target = timeline.EndTime;
        }

        cancellationToken.ThrowIfCancellationRequested();
        EnsureCommandAccepted(await session.TryChangePlaybackPositionAsync(target.Ticks));
        Interlocked.Increment(ref _playbackRevision);
        InvalidateCache(metadata: false, sources: false);
        Invalidate();
    }

    public Task<PlaybackSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default) =>
        GetCurrentAsync(forceMetadataRefresh: false, cancellationToken);

    internal async Task<PlaybackSnapshot> GetCurrentAsync(
        bool forceMetadataRefresh,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (Volatile.Read(ref _isDisposed) != 0) return new(false, TimeSpan.Zero, null);
            var revision = Volatile.Read(ref _playbackRevision);
            var raw = await SmtcSessionReadBoundary.ReadAsync(
                token => ReadCurrentSnapshotAsync(forceMetadataRefresh, revision, token),
                () =>
                {
                    lock (_eventGate)
                    {
                        if (_isDisposed != 0 || revision != _playbackRevision) return new(false, TimeSpan.Zero, null);
                        DisconnectLocked();
                        // Supersede other reads from this manager, but allow this
                        // fallback snapshot to commit without looping on failure.
                        revision = Interlocked.Increment(ref _playbackRevision);
                    }
                    return BuildProcessFallbackSnapshot(cancellationToken);
                },
                LogSessionReadUnavailable,
                cancellationToken);
            // Selection, control and metadata events supersede an in-flight snapshot.
            lock (_eventGate)
            {
                if (revision == Volatile.Read(ref _playbackRevision)) return CommitPlaybackSnapshot(raw);
            }
        }
    }

    private void LogSessionReadUnavailable(Exception? exception)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var errorKey = exception is null ? "missing-timeline" : $"{exception.GetType().Name}|{exception.HResult:X8}";
        if (_lastSessionReadErrorKey == errorKey && nowUtc < _nextSessionReadErrorLogUtc) return;
        _lastSessionReadErrorKey = errorKey;
        _nextSessionReadErrorLogUtc = nowUtc.AddSeconds(30);
        Log.Diagnostic("SMTC", $"SessionReadUnavailable Reason='{errorKey}' Action='process-fallback'.");
    }

    private async Task<PlaybackSnapshot?> ReadCurrentSnapshotAsync(
        bool forceMetadataRefresh,
        int revision,
        CancellationToken cancellationToken)
    {
        var manager = await GetManagerAsync(cancellationToken);
        var session = manager is null ? null : SelectSession(manager);
        lock (_eventGate)
        {
            if (_isDisposed != 0 || revision != _playbackRevision || !ReferenceEquals(manager, _manager))
                return new(false, TimeSpan.Zero, null);
            _activeSessionCache.Remember(session);
            if (manager is null) DisconnectLocked();
            else if (session is null) ClearMetadataLocked();
        }
        if (session is null) return BuildProcessFallbackSnapshot(cancellationToken);

        var playbackState = GetSessionPlaybackState(session);
        var timeline = session.GetTimelineProperties();
        if (timeline is null) return null;
        var nowUtc = DateTimeOffset.UtcNow;

        var sourceAppUserModelId = session.SourceAppUserModelId ?? string.Empty;
        var recognition = _recognition;
        var rawSource = recognition.Resolve(sourceAppUserModelId);
        var sourceApp = recognition.CanUseForMetadata(rawSource)
            ? rawSource : _processFallbackDetectionCache.GetOrRefresh(cancellationToken).Source ?? rawSource;

        var isPlaying = playbackState.IsPlaying;
        var position = timeline.Position;
        var extrapolatedPosition = ComputeExtrapolatedPosition(timeline, isPlaying, nowUtc, out var lastUpdateAge);

        string title;
        string artist;
        string album;
        byte[]? coverImageBytes = null;
        bool isCoverLoading = false;
        string? songId;

        CachedMediaMetadata? previous;
        bool useCached;
        lock (_eventGate)
        {
            if (_isDisposed != 0 || revision != Volatile.Read(ref _playbackRevision))
                return new PlaybackSnapshot(false, TimeSpan.Zero, null);

            if (_metadataCache is { } cached &&
                (!ReferenceEquals(cached.Session, session) || cached.SourceApp != sourceApp))
            {
                ClearMetadataLocked();
            }

            previous = _metadataCache;
            // Reacquire a fresh thumbnail on retry instead of pinning the WinRT reference.
            useCached = !forceMetadataRefresh && !_metadataRefreshRequested &&
                previous is not null && !_cover.RetryDue(nowUtc);
            if (useCached)
            {
                coverImageBytes = _cover.Bytes;
                isCoverLoading = _cover.IsLoading;
            }
        }
        if (useCached)
        {
            title = previous!.Title;
            artist = previous.Artist;
            album = previous.Album;
            songId = previous.SongId;
        }
        else
        {
            try
            {
                var media = await session.TryGetMediaPropertiesAsync().AsTask(cancellationToken);
                title = media?.Title?.Trim() ?? string.Empty;
                artist = media?.Artist?.Trim() ?? string.Empty;
                album = media?.AlbumTitle?.Trim() ?? string.Empty;
                songId = null;

                if (media?.Genres != null)
                {
                    if (sourceApp.Equals("Netease", StringComparison.OrdinalIgnoreCase))
                    {
                        songId = media.Genres
                            .FirstOrDefault(x => x.StartsWith("NCM-", StringComparison.OrdinalIgnoreCase))?
                            .Replace("NCM-", "");
                    }
                    else if (sourceApp.Equals("QQMusic", StringComparison.OrdinalIgnoreCase))
                    {
                        songId = media.Genres
                            .FirstOrDefault(x => x.StartsWith("QQ-", StringComparison.OrdinalIgnoreCase))?
                            .Replace("QQ-", "");
                    }
                }

                // 从 Genres 流派元数据列表中解析播放器写入的 SongId (例如网易云 NCM-, QQ音乐 QQ-)
                if (media?.Genres != null && sourceApp.Equals("QQMusic", StringComparison.OrdinalIgnoreCase))
                {
                    var genresText = string.Join(" | ", media.Genres);
                    var diagnosticsKey = $"{title}|{artist}|{album}|{songId}|{genresText}";
                    if (!string.Equals(_lastQqMetadataDiagnosticsKey, diagnosticsKey, StringComparison.Ordinal))
                    {
                        _lastQqMetadataDiagnosticsKey = diagnosticsKey;
                        Log.Debug($"SMTC QQMusic metadata: Album='{album}', SongId='{songId ?? string.Empty}', Genres='{genresText}'");
                    }
                }

                var thumbnail = media?.Thumbnail;
                cancellationToken.ThrowIfCancellationRequested();
                (coverImageBytes, isCoverLoading) = UpdateMetadata(
                    new CachedMediaMetadata(session, sourceApp, title, artist, album, songId),
                    thumbnail, nowUtc, revision);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Keep the last known metadata during a transient SMTC read failure.
                title = previous?.Title ?? string.Empty;
                artist = previous?.Artist ?? string.Empty;
                album = previous?.Album ?? string.Empty;
                songId = previous?.SongId;
                lock (_eventGate)
                {
                    if (previous is not null && ReferenceEquals(previous, _metadataCache) &&
                        revision == Volatile.Read(ref _playbackRevision))
                    {
                        _metadataRefreshRequested = false;
                        _cover.DeferDueRetry(DateTimeOffset.UtcNow);
                        coverImageBytes = _cover.Bytes;
                        isCoverLoading = _cover.IsLoading;
                    }
                }

                var errorKey = $"{sourceApp}|{ex.GetType().FullName}|{ex.HResult:X8}|{ex.Message}";
                if (!string.Equals(errorKey, _lastMediaPropertiesErrorKey, StringComparison.Ordinal) ||
                    nowUtc >= _nextMediaPropertiesErrorLogUtc)
                {
                    _lastMediaPropertiesErrorKey = errorKey;
                    _nextMediaPropertiesErrorLogUtc = nowUtc.AddSeconds(30);
                    Log.Diagnostic(
                        "COVER-SMTC",
                        $"MediaPropertiesFailed Source='{ToLogValue(sourceApp)}' Exception='{ex.GetType().Name}' " +
                        $"HResult=0x{ex.HResult:X8} Message='{ToLogValue(ex.Message)}'");
                }
            }
        }

        if (sourceApp.Equals("Netease", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(title) || string.Equals(title, "Unknown Title", StringComparison.OrdinalIgnoreCase)))
        {
            var observation = _processFallbackDetectionCache.GetOrRefresh(cancellationToken);
            if (!string.IsNullOrWhiteSpace(observation.InferredTitle))
            {
                title = observation.InferredTitle;
                artist = observation.InferredArtist;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            title = "Unknown Title";
        }

        if (string.IsNullOrWhiteSpace(artist))
        {
            artist = "Unknown Artist";
        }

        var trackId = $"{sourceApp}|{title}|{artist}";
        var track = new TrackInfo(trackId, title, artist, album, sourceApp, timeline.EndTime, songId);
        var diagnostics = new SmtcTimelineDiagnostics(
            CapturedAtUtc: nowUtc,
            SourceAppUserModelId: sourceAppUserModelId,
            NormalizedSource: rawSource,
            ResolvedSource: sourceApp,
            IsPlaying: isPlaying,
            RawPosition: position,
            LastUpdatedTimeUtc: timeline.LastUpdatedTime,
            LastUpdateAge: lastUpdateAge,
            ExtrapolatedPosition: extrapolatedPosition,
            SelectedPosition: position,
            StrategyName: string.Empty,
            Title: title,
            Artist: artist,
            IsFallbackSnapshot: false);
        var selection = _timelineStrategyRegistry.Select(diagnostics);
        diagnostics = diagnostics with
        {
            SelectedPosition = selection.Position,
            StrategyName = selection.StrategyName
        };
        PublishDiagnostics(diagnostics);
        return new PlaybackSnapshot(
            IsPlaying: isPlaying,
            Position: selection.Position,
            Track: track,
            CoverImageBytes: coverImageBytes,
            RawPosition: position,
            ExtrapolatedPosition: extrapolatedPosition,
            IsCoverLoading: isCoverLoading,
            SourceAppUserModelId: sourceAppUserModelId,
            CanSeek: playbackState.CanSeek);
    }

    private PlaybackSnapshot BuildProcessFallbackSnapshot(CancellationToken cancellationToken)
    {
        var observation = _processFallbackDetectionCache.GetOrRefresh(cancellationToken);
        var preferredSource = observation.Source;
        if (string.Equals(preferredSource, "Netease", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(observation.InferredTitle))
            {
                PublishFallbackDiagnostics(
                    sourceAppUserModelId: string.Empty,
                    resolvedSource: "Netease",
                    title: observation.InferredTitle,
                    artist: observation.InferredArtist);
                return new PlaybackSnapshot(
                    IsPlaying: false,
                    Position: TimeSpan.Zero,
                    Track: new TrackInfo(
                        Id: $"Netease|{observation.InferredTitle}|{observation.InferredArtist}",
                        Title: observation.InferredTitle,
                        Artist: observation.InferredArtist,
                        Album: string.Empty,
                        SourceApp: "Netease",
                        Duration: TimeSpan.Zero),
                    CoverImageBytes: null);
            }

            PublishFallbackDiagnostics(
                sourceAppUserModelId: string.Empty,
                resolvedSource: "Netease",
                title: "Unknown Title",
                artist: "Unknown Artist");
            return new PlaybackSnapshot(
                IsPlaying: false,
                Position: TimeSpan.Zero,
                Track: new TrackInfo(
                    Id: "Netease|ProcessFallback",
                    Title: "Unknown Title",
                    Artist: "Unknown Artist",
                    Album: string.Empty,
                    SourceApp: "Netease",
                    Duration: TimeSpan.Zero),
                CoverImageBytes: null);
        }

        if (string.Equals(preferredSource, "QQMusic", StringComparison.OrdinalIgnoreCase))
        {
            PublishFallbackDiagnostics(
                sourceAppUserModelId: string.Empty,
                resolvedSource: "QQMusic",
                title: "Unknown Title",
                artist: "Unknown Artist");
            return new PlaybackSnapshot(
                IsPlaying: false,
                Position: TimeSpan.Zero,
                Track: new TrackInfo(
                    Id: "QQMusic|ProcessFallback",
                    Title: "Unknown Title",
                    Artist: "Unknown Artist",
                    Album: string.Empty,
                    SourceApp: "QQMusic",
                    Duration: TimeSpan.Zero),
                CoverImageBytes: null);
        }

        if (string.Equals(preferredSource, "Kugou", StringComparison.OrdinalIgnoreCase))
        {
            PublishFallbackDiagnostics(
                sourceAppUserModelId: string.Empty,
                resolvedSource: "Kugou",
                title: "Unknown Title",
                artist: "Unknown Artist");
            return new PlaybackSnapshot(
                IsPlaying: false,
                Position: TimeSpan.Zero,
                Track: new TrackInfo(
                    Id: "Kugou|ProcessFallback",
                    Title: "Unknown Title",
                    Artist: "Unknown Artist",
                    Album: string.Empty,
                    SourceApp: "Kugou",
                    Duration: TimeSpan.Zero),
                CoverImageBytes: null);
        }

        PublishFallbackDiagnostics(string.Empty, preferredSource ?? string.Empty, string.Empty, string.Empty);
        return new PlaybackSnapshot(false, TimeSpan.Zero, null);
    }

    private static TimeSpan ComputeExtrapolatedPosition(
        GlobalSystemMediaTransportControlsSessionTimelineProperties timeline,
        bool isPlaying,
        DateTimeOffset nowUtc,
        out TimeSpan lastUpdateAge)
    {
        lastUpdateAge = nowUtc - timeline.LastUpdatedTime;
        if (lastUpdateAge < TimeSpan.Zero)
        {
            lastUpdateAge = TimeSpan.Zero;
        }

        if (!isPlaying)
        {
            return timeline.Position;
        }

        return timeline.Position + lastUpdateAge;
    }

    private void PublishDiagnostics(SmtcTimelineDiagnostics diagnostics)
    {
        _lastTimelineDiagnostics = diagnostics;
    }

    private void PublishFallbackDiagnostics(
        string sourceAppUserModelId,
        string resolvedSource,
        string title,
        string artist)
    {
        PublishDiagnostics(new SmtcTimelineDiagnostics(
            CapturedAtUtc: DateTimeOffset.UtcNow,
            SourceAppUserModelId: sourceAppUserModelId,
            NormalizedSource: string.Empty,
            ResolvedSource: resolvedSource,
            IsPlaying: false,
            RawPosition: TimeSpan.Zero,
            LastUpdatedTimeUtc: DateTimeOffset.UtcNow,
            LastUpdateAge: TimeSpan.Zero,
            ExtrapolatedPosition: TimeSpan.Zero,
            SelectedPosition: TimeSpan.Zero,
            StrategyName: "Fallback",
            Title: title,
            Artist: artist,
            IsFallbackSnapshot: true));
    }

    private GlobalSystemMediaTransportControlsSession? SelectSession(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        return SelectSession(GetSessionsCached(manager));
    }

    private GlobalSystemMediaTransportControlsSession? SelectSessionForControl(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        var sessions = GetSessionsCached(manager);
        // Never send a retained Douyin display's commands to a paused fallback player.
        // Look up by source ID because SMTC may recreate the session object between videos.
        if (_douyinPlayback.ControlSourceId is not null)
            return _douyinPlayback.FindControlSession(sessions, session => session.SourceAppUserModelId);
        var activeSession = _activeSessionCache.FindIn(sessions);
        if (activeSession is not null)
        {
            return activeSession;
        }

        var selectedSession = SelectSession(sessions);
        lock (_eventGate)
        {
            if (_isDisposed != 0 || !ReferenceEquals(manager, _manager)) return null;
            _activeSessionCache.Remember(selectedSession);
        }
        return selectedSession;
    }

    private GlobalSystemMediaTransportControlsSession? SelectSession(
        IEnumerable<GlobalSystemMediaTransportControlsSession>? sessions)
    {
        var recognition = _recognition;
        var available = new List<GlobalSystemMediaTransportControlsSession>();
        var candidates = new List<MediaSessionCandidate>();
        foreach (var session in sessions ?? [])
        {
            if (session is null) continue;
            var id = session.SourceAppUserModelId;
            if (!recognition.TryResolveSession(id, out var source)) continue;
            available.Add(session);
            candidates.Add(new MediaSessionCandidate(id, source, GetSessionPlaybackState(session).IsPlaying,
                recognition.Priority(source)));
        }
        var current = _activeSessionCache.FindIn(available);
        var selected = MediaSourcePolicy.Select(candidates, _selectedSourceId,
            _douyinPlayback.ControlSourceId ?? current?.SourceAppUserModelId);
        if (!available.Any(session => session.SourceAppUserModelId == _selectedSourceId) &&
            !string.Equals(_selectedSourceId, _douyinPlayback.ControlSourceId, StringComparison.OrdinalIgnoreCase)) _selectedSourceId = null;
        return available.FirstOrDefault(session => session.SourceAppUserModelId == selected);
    }
    private async Task<GlobalSystemMediaTransportControlsSessionManager?> GetManagerAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _isDisposed) != 0) return null;
        if (_manager is { } cached) return cached;

        await _managerLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _isDisposed) != 0) return null;
            if (_manager is { } existing) return existing;

            var manager = _requestManager is null
                ? await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancellationToken)
                : await _requestManager(cancellationToken);
            lock (_eventGate)
            {
                if (_isDisposed != 0 || manager is null) return null;
                manager.SessionsChanged += OnSessionsChanged;
                _manager = manager;
                return manager;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _managerLock.Release();
        }
    }

    private GlobalSystemMediaTransportControlsSession[] GetSessionsCached(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        long generation;
        lock (_eventGate)
        {
            generation = _playbackCacheGeneration;
            if (_isDisposed != 0 || !ReferenceEquals(manager, _manager)) return [];
            if (_sessionCacheValid)
            {
                return _sessionCache;
            }
        }

        var sessions = manager.GetSessions()
            .Where(session => session is not null)
            .ToArray();
        lock (_eventGate)
        {
            // A disconnect during GetSessions must not restore the old session on the next read.
            if (_isDisposed != 0 || !ReferenceEquals(manager, _manager)) return [];
            if (generation != _playbackCacheGeneration) return sessions;
            EnsureSessionSubscriptions(sessions);
            _sessionCache = sessions;
            _sessionCacheValid = true;
        }
        return sessions;
    }

    private IReadOnlyList<TaskBarWidgets.Media.Integration.MediaSourceChoice> GetSourceChoicesCached()
    {
        var manager = _manager;
        if (manager is null)
        {
            return _sourceChoicesCacheValid ? _sourceChoicesCache : [];
        }
        lock (_eventGate)
        {
            if (_sourceChoicesCacheValid) return _sourceChoicesCache;
        }

        var recognition = _recognition;
        var sessions = GetSessionsCached(manager);
        var sources = ResolveSourceChoices(sessions.Select(session => session.SourceAppUserModelId), recognition);
        lock (_eventGate)
        {
            // A changed preference or session list can invalidate the cache during enumeration.
            if (!ReferenceEquals(recognition, _recognition) || !ReferenceEquals(sessions, _sessionCache) ||
                !_sessionCacheValid) return sources;
            _sourceChoicesCache = sources;
            _sourceChoicesCacheValid = true;
        }
        return sources;
    }

    internal static IReadOnlyList<TaskBarWidgets.Media.Integration.MediaSourceChoice> ResolveSourceChoices(
        IEnumerable<string?> sourceIds,
        PlayerRecognition recognition)
    {
        var choices = new List<TaskBarWidgets.Media.Integration.MediaSourceChoice>();
        foreach (var id in sourceIds.Distinct(StringComparer.Ordinal))
        {
            if (id is null || !recognition.TryResolveSession(id, out var source)) continue;
            choices.Add(new(id, MediaSourcePolicy.IsDouyin(id) ? "抖音" : source));
        }
        return choices.ToArray();
    }

    private SessionPlaybackState GetSessionPlaybackState(
        GlobalSystemMediaTransportControlsSession session)
    {
        long generation;
        lock (_eventGate)
        {
            generation = _playbackCacheGeneration;
            if (_sessionPlaybackCache.TryGetValue(session, out var cached)) return cached;
        }

        var state = ReadSessionPlaybackState(session);

        lock (_eventGate)
        {
            if (_isDisposed == 0 && generation == _playbackCacheGeneration)
            {
                _sessionPlaybackCache[session] = state;
            }
        }
        return state;
    }

    private static SessionPlaybackState ReadSessionPlaybackState(
        GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var playback = session.GetPlaybackInfo();
            var controls = playback?.Controls;
            return new SessionPlaybackState(
                playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                controls?.IsPlaybackPositionEnabled == true,
                controls?.IsPreviousEnabled == true,
                controls?.IsNextEnabled == true,
                controls?.IsPlayEnabled == true ||
                    controls?.IsPauseEnabled == true ||
                    controls?.IsPlayPauseToggleEnabled == true);
        }
        catch
        {
            return new SessionPlaybackState(false, false, false, false, false);
        }
    }

    // The published manager is also the only manager with an event subscription.
    private void DisconnectLocked()
    {
        _activeSessionCache.Clear();
        ClearMetadataLocked();
        InvalidateCache(metadata: false, sources: true);
        DetachSessionSubscriptionLocked();
        if (_manager is { } manager)
        {
            _manager = null;
            manager.SessionsChanged -= OnSessionsChanged;
        }
    }

    private void EnsureSessionSubscriptions(
        IEnumerable<GlobalSystemMediaTransportControlsSession> sessions)
    {
        var desired = new HashSet<GlobalSystemMediaTransportControlsSession>(
            sessions,
            ReferenceEqualityComparer.Instance);
        lock (_eventGate)
        {
            foreach (var session in _subscribedSessions.Except(desired).ToArray())
            {
                session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
                _subscribedSessions.Remove(session);
            }
            foreach (var session in desired)
            {
                if (!_subscribedSessions.Add(session)) continue;
                session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            }
        }
    }

    private void DetachSessionSubscriptionLocked()
    {
        foreach (var session in _subscribedSessions.ToArray())
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        _subscribedSessions.Clear();
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        SessionsChangedEventArgs args)
    {
        lock (_eventGate)
        {
            if (_isDisposed != 0 || !ReferenceEquals(sender, _manager)) return;
            InvalidateCache(metadata: true, sources: true);
            DetachSessionSubscriptionLocked();
        }
        Invalidate();
    }

    private void OnMediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        lock (_eventGate)
        {
            if (_isDisposed != 0 || !ReferenceEquals(sender, _activeSessionCache.Current)) return;
            // The event can describe the same track. Keep its artwork until identity is known.
            _metadataRefreshRequested = true;
            Interlocked.Increment(ref _playbackRevision);
            InvalidateCache(metadata: false, sources: false);
        }
        Invalidate();
    }

    private void OnPlaybackInfoChanged(
        GlobalSystemMediaTransportControlsSession sender,
        PlaybackInfoChangedEventArgs args)
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;
        InvalidateCache(metadata: false, sources: true);
        Invalidate();
    }

    private void OnTimelinePropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        TimelinePropertiesChangedEventArgs args)
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;
        if (!ReferenceEquals(sender, _activeSessionCache.Current)) return;
        Invalidate();
    }

    private void ClearMetadataLocked()
    {
        _metadataCache = null;
        _metadataRefreshRequested = false;
        _cover.Clear();
        _lastCoverThumbnailDiagnosticsKey = string.Empty;
    }

    private void InvalidateCache(bool metadata, bool sources)
    {
        lock (_eventGate)
        {
            if (metadata)
            {
                Interlocked.Increment(ref _playbackRevision);
                ClearMetadataLocked();
            }
            if (sources)
            {
                _sessionCacheValid = false;
                _sourceChoicesCacheValid = false;
                _sessionCache = [];
            }
            _sessionPlaybackCache.Clear();
            _playbackCacheGeneration++;
        }
    }

    private void Invalidate()
    {
        if (Volatile.Read(ref _isDisposed) != 0) return;
        var handlers = Invalidated;
        if (handlers is null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception exception)
            {
                Log.Warn($"SMTC invalidation callback failed: {exception.Message}");
            }
        }
    }

    private ProcessFallbackObservation InspectProcessFallback(CancellationToken cancellationToken) =>
        InspectProcessFallback<Process>(_recognition, Process.GetProcesses,
            static process => process.ProcessName, static process => process.MainWindowTitle, cancellationToken);

    internal static ProcessFallbackObservation InspectProcessFallback<T>(
        PlayerRecognition recognition,
        Func<T[]> snapshotProcesses,
        Func<T, string?> readName,
        Func<T, string?> readWindowTitle,
        CancellationToken cancellationToken = default) where T : IDisposable
    {
        cancellationToken.ThrowIfCancellationRequested();
        var qqPriority = recognition.Priority("QQMusic");
        var neteasePriority = recognition.Priority("Netease");
        var spotifyPriority = recognition.Priority("Spotify");
        var kugouPriority = recognition.Priority("Kugou");
        var firstPriority = Math.Min(Math.Min(qqPriority, neteasePriority), Math.Min(spotifyPriority, kugouPriority));
        if (firstPriority == int.MaxValue)
        {
            return new ProcessFallbackObservation(null, string.Empty, string.Empty);
        }

        T[] processes;
        try
        {
            processes = snapshotProcesses();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProcessFallbackObservation(null, string.Empty, string.Empty, ProcessQuerySucceeded: false);
        }

        try
        {
            string? source = null;
            var priority = int.MaxValue;
            List<T>? neteaseCandidates = null;
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? name;
                try
                {
                    name = readName(process);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Access can fail for protected or exiting processes.
                    continue;
                }
                if (string.IsNullOrEmpty(name)) continue;

                // Substring matching also covers QQMusicApp, QQMusicPlayer and KugouMusic.
                if (qqPriority < priority && name.Contains("qqmusic", StringComparison.OrdinalIgnoreCase))
                {
                    source = "QQMusic";
                    priority = qqPriority;
                }
                if (spotifyPriority < priority && name.Contains("spotify", StringComparison.OrdinalIgnoreCase))
                {
                    source = "Spotify";
                    priority = spotifyPriority;
                }
                if (kugouPriority < priority &&
                    (name.Contains("kugou", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("kgmusic", StringComparison.OrdinalIgnoreCase)))
                {
                    source = "Kugou";
                    priority = kugouPriority;
                }
                if (priority == firstPriority && source != "Netease") break;
                if (neteasePriority == int.MaxValue || neteasePriority > priority) continue;

                // Title candidates are broader than source matches and can precede the player.
                var cloudMusic = name.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase);
                if (!cloudMusic && !name.Contains("netease", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("163", StringComparison.OrdinalIgnoreCase)) continue;

                (neteaseCandidates ??= []).Add(process);
                if (neteasePriority < priority &&
                    (cloudMusic || name.Contains("neteasemusic", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("music.163", StringComparison.OrdinalIgnoreCase) ||
                     name.Contains("music163", StringComparison.OrdinalIgnoreCase)))
                {
                    source = "Netease";
                    priority = neteasePriority;
                }
            }

            if (source == "Netease" && neteaseCandidates is not null &&
                TryInferTrackFromNeteaseProcess(neteaseCandidates, readWindowTitle, cancellationToken, out var title, out var artist))
            {
                return new ProcessFallbackObservation(source, title, artist);
            }
            return new ProcessFallbackObservation(source, string.Empty, string.Empty);
        }
        finally
        {
            foreach (var process in processes)
            {
                try { process.Dispose(); }
                catch (Exception) { /* Still close the remaining process handles. */ }
            }
        }
    }

    private static bool TryInferTrackFromNeteaseProcess<T>(
        List<T> candidates,
        Func<T, string?> readWindowTitle,
        CancellationToken cancellationToken,
        out string title,
        out string artist)
    {
        title = string.Empty;
        artist = string.Empty;

        foreach (var process in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? windowTitle;
            try
            {
                windowTitle = readWindowTitle(process)?.Trim();
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The player may have exited since we read its name.
                continue;
            }
            if (string.IsNullOrEmpty(windowTitle)) continue;

            if (windowTitle.Contains("网易云音乐", StringComparison.OrdinalIgnoreCase) &&
                windowTitle.Length <= 12)
            {
                continue;
            }

            var match = TitleArtistRegex.Match(windowTitle);
            if (!match.Success)
            {
                continue;
            }

            title = match.Groups["title"].Value.Trim();
            artist = match.Groups["artist"].Value.Trim();

            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(artist))
            {
                artist = "Unknown Artist";
            }

            return true;
        }

        return false;
    }

    internal static async Task<CoverReadResult> ReadCoverBytesAsync(
        IRandomAccessStreamReference thumbnail,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = await thumbnail.OpenReadAsync().AsTask(cancellationToken).ConfigureAwait(false);
            return await ReadCoverStreamAsync(stream, stream.ContentType ?? string.Empty, stopwatch, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new CoverReadResult(null, string.Empty, ex.Message, ex, 0, stopwatch.ElapsedMilliseconds);
        }
    }

    internal static async Task<CoverReadResult> ReadCoverStreamAsync(
        IRandomAccessStream stream,
        string contentType,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Snapshot Size once. The player can change the stream between property reads.
        var length = stream.Size;
        if (length is 0 or > CoverVisualTransitionState.MaximumImageBytes)
        {
            var reason = length == 0 ? "Thumbnail stream is empty" : $"Thumbnail stream is too large ({length} bytes)";
            return new CoverReadResult(null, contentType, reason, null, 0, stopwatch.ElapsedMilliseconds);
        }

        var size = (uint)length;
        using var input = stream.GetInputStreamAt(0);
        using var dataReader = new DataReader(input);
        var loadedSize = await dataReader.LoadAsync(size).AsTask(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (loadedSize != size)
        {
            return new CoverReadResult(
                null,
                contentType,
                $"Thumbnail stream was only partially loaded ({loadedSize}/{size} bytes)",
                null,
                loadedSize,
                stopwatch.ElapsedMilliseconds);
        }

        var bytes = new byte[size];
        dataReader.ReadBytes(bytes);
        return new CoverReadResult(bytes, contentType, string.Empty, null, loadedSize, stopwatch.ElapsedMilliseconds);
    }

    private (byte[]? Bytes, bool IsLoading) UpdateMetadata(
        CachedMediaMetadata metadata,
        IRandomAccessStreamReference? thumbnail,
        DateTimeOffset nowUtc,
        int revision)
    {
        var metadataKey = CoverIdentity.FromMetadata(
            metadata.SourceApp, metadata.SongId, metadata.Title, metadata.Artist, metadata.Album);
        var thumbnailState = thumbnail is null ? "Missing" : "Provided";
        var thumbnailDiagnosticsKey = $"{metadataKey}|{thumbnailState}";
        bool thumbnailStateChanged;
        CancellationTokenSource? read;
        byte[]? cachedCover;
        bool isLoading;
        lock (_eventGate)
        {
            // A selection change, disconnect or metadata event can race TryGetMediaPropertiesAsync.
            if (_isDisposed != 0 || revision != Volatile.Read(ref _playbackRevision)) return (null, false);
            _metadataCache = metadata;
            _metadataRefreshRequested = false;
            thumbnailStateChanged = _lastCoverThumbnailDiagnosticsKey != thumbnailDiagnosticsKey;
            _lastCoverThumbnailDiagnosticsKey = thumbnailDiagnosticsKey;
            read = _cover.Begin(metadataKey, thumbnail is not null, nowUtc);
            cachedCover = _cover.Bytes;
            isLoading = _cover.IsLoading;
        }

        if (thumbnailStateChanged)
        {
            Log.Diagnostic(
                "COVER-SMTC",
                $"Thumbnail{thumbnailState} Track='{ToLogValue(metadataKey)}'");
        }

        // Publish pending state before starting work, including synchronously failing reads.
        if (read is not null)
        {
            _ = ReadCoverBytesInBackgroundAsync(metadataKey, thumbnail!, read);
        }
        return (cachedCover, isLoading);
    }

    private async Task ReadCoverBytesInBackgroundAsync(
        string metadataKey,
        IRandomAccessStreamReference thumbnail,
        CancellationTokenSource request)
    {
        using var read = request;
        var readSequence = Interlocked.Increment(ref _coverReadSequence);
        Log.Diagnostic(
            "COVER-SMTC",
            $"ReadStarted Sequence={readSequence} Track='{ToLogValue(metadataKey)}'");

        var stopwatch = Stopwatch.StartNew();
        CoverReadResult result;
        try
        {
            // WinRT cancellation can be advisory. Also bound how long the cache remains pending.
            result = await ReadCoverBytesAsync(thumbnail, stopwatch, read.Token)
                .WaitAsync(read.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            result = new CoverReadResult(null, string.Empty, ex.Message, ex, 0, stopwatch.ElapsedMilliseconds);
        }

        bool isStale;
        byte[]? bytes;
        lock (_eventGate)
        {
            isStale = !_cover.Complete(read, result.Bytes, DateTimeOffset.UtcNow);
            bytes = _cover.Bytes;
        }

        if (isStale)
        {
            Log.Diagnostic(
                "COVER-SMTC",
                $"ReadDiscarded Sequence={readSequence} Reason='Read superseded' Track='{ToLogValue(metadataKey)}' " +
                $"ElapsedMs={result.ElapsedMilliseconds}");
            return;
        }

        if (bytes is { Length: > 0 })
        {
            Log.Diagnostic(
                "COVER-SMTC",
                $"ReadSucceeded Sequence={readSequence} Track='{ToLogValue(metadataKey)}' Bytes={bytes.Length} " +
                $"ContentType='{ToLogValue(result.ContentType)}' Signature='{GetByteSignature(bytes)}' " +
                $"ElapsedMs={result.ElapsedMilliseconds}");
            Invalidate();
            return;
        }

        var exceptionText = result.Exception is null
            ? string.Empty
            : $" Exception='{result.Exception.GetType().Name}' HResult=0x{result.Exception.HResult:X8}";
        Log.Diagnostic(
            "COVER-SMTC",
            $"ReadFailed Sequence={readSequence} Track='{ToLogValue(metadataKey)}' " +
            $"ContentType='{ToLogValue(result.ContentType)}' LoadedBytes={result.LoadedBytes} " +
            $"Reason='{ToLogValue(result.FailureReason)}'{exceptionText} ElapsedMs={result.ElapsedMilliseconds} " +
            $"RetryAfterMs={(int)SmtcCoverCache.RetryInterval.TotalMilliseconds}");
        Invalidate();
    }

    private static string GetByteSignature(byte[] bytes)
    {
        return Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 12)));
    }

    private static string ToLogValue(string? value)
    {
        var normalized = (value ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return normalized.Length <= 240 ? normalized : normalized[..240];
    }

    private sealed record SessionPlaybackState(
        bool IsPlaying,
        bool CanSeek,
        bool Previous,
        bool Next,
        bool PlayPause);

    private sealed record CachedMediaMetadata(
        GlobalSystemMediaTransportControlsSession Session,
        string SourceApp,
        string Title,
        string Artist,
        string Album,
        string? SongId);

    internal sealed record CoverReadResult(
        byte[]? Bytes,
        string ContentType,
        string FailureReason,
        Exception? Exception,
        uint LoadedBytes,
        long ElapsedMilliseconds);

}
