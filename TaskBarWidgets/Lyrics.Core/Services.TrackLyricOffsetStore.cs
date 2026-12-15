using System.Text;
using Microsoft.EntityFrameworkCore;
using TaskbarLyrics.Core.Database;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Services;

public sealed class TrackLyricOffsetStore : IDisposable
{
    public const int MinimumOffsetMilliseconds = -5000;
    public const int MaximumOffsetMilliseconds = 5000;
    private const int DurationBucketSizeSeconds = 2;
    private const int DurationToleranceSeconds = 4;

    private readonly object _syncRoot = new();
    private readonly object _lifetimeGate = new();
    private readonly Func<UserDataDbContext>? _contextFactory;
    private volatile Dictionary<TrackLyricOffsetRecordKey, CachedOffset>? _offsets;
    // Cache only the normalized lookup key. Every frame still sees committed edits.
    private TrackInfo? _lastTrack;
    private string? _lastSource;
    private TrackLyricOffsetRecordKey _lastKey;
    private bool _schemaReady;
    private volatile bool _loadFailed;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private int _activeWrites;
    private volatile bool _disposed;

    public TrackLyricOffsetStore()
    {
    }

    internal TrackLyricOffsetStore(Func<UserDataDbContext> createContext)
    {
        _contextFactory = createContext;
    }

    private UserDataDbContext CreateContext() => _contextFactory?.Invoke() ?? new UserDataDbContext();

    public Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return _offsets is not null
            ? Task.CompletedTask
            : Task.Run(() => Prepare(cancellationToken), cancellationToken);
    }

    public int GetOffsetMilliseconds(TrackInfo? track, string? lyricSource)
    {
        return Resolve(track, lyricSource).OffsetMilliseconds;
    }

    public TrackLyricOffsetResolution Resolve(TrackInfo? track, string? lyricSource)
    {
        if (track is null || string.IsNullOrWhiteSpace(lyricSource) || string.IsNullOrWhiteSpace(track.Title))
            return TrackLyricOffsetResolution.None;

        lock (_syncRoot)
        {
            if (_offsets is { Count: 0 }) return TrackLyricOffsetResolution.None;
            if (track != _lastTrack || _lastSource != lyricSource)
            {
                if (!TryCreateIdentity(track, lyricSource, out var identity))
                    return TrackLyricOffsetResolution.None;
                _lastTrack = track;
                _lastSource = lyricSource;
                _lastKey = identity.Key;
            }
            if (_offsets is null && !_loadFailed) Prepare(CancellationToken.None);
            return _offsets is null ? TrackLyricOffsetResolution.None : ResolveBucket(_offsets, _lastKey);
        }
    }

    private void Prepare(CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || _offsets is not null)
            {
                return;
            }

            try
            {
                // A custom context can point at a different database. Only the
                // standard context has a known path before it is constructed.
                _offsets = _contextFactory is null && !LyricDatabase.HasOffsets()
                    ? new()
                    : ReadIndex(cancellationToken);
                _loadFailed = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Don't retry a failed database open on every playback frame.
                _loadFailed = true;
                _schemaReady = false;
                Log.Error($"加载单曲歌词偏移失败: {ex.Message}");
            }
        }
    }

    private Dictionary<TrackLyricOffsetRecordKey, CachedOffset> ReadIndex(CancellationToken cancellationToken)
    {
        using var context = CreateContext();
        EnsureSchema(context, cancellationToken);
        return LoadIndex(context, cancellationToken);
    }

    public async Task<TrackLyricOffsetPage> QueryEntriesAsync(
        int page,
        int pageSize,
        string? search,
        string? lyricSource,
        TrackLyricOffsetSort sort,
        CancellationToken cancellationToken = default)
    {
        // SQLite can complete its async methods synchronously on the caller's thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        await using var context = CreateContext();
        EnsureSchema(context, cancellationToken);
        var allEntries = context.TrackLyricOffsets.AsNoTracking();
        var unfilteredCount = await allEntries.CountAsync(cancellationToken).ConfigureAwait(false);
        var sources = await allEntries
            .Where(offset => offset.LyricSource != string.Empty)
            .Select(offset => offset.LyricSource)
            .Distinct()
            .OrderBy(source => source)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        IQueryable<TrackLyricOffset> query = allEntries;
        if (!string.IsNullOrWhiteSpace(lyricSource))
        {
            var selectedSource = lyricSource.Trim();
            query = query.Where(offset => offset.LyricSource == selectedSource);
        }

        foreach (var token in SplitSearchTerms(search))
        {
            var normalizedToken = NormalizeIdentityPart(token);
            if (normalizedToken.Length == 0)
            {
                continue;
            }

            query = query.Where(offset =>
                offset.NormalizedTitle.Contains(normalizedToken) ||
                offset.NormalizedArtist.Contains(normalizedToken));
        }

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageCount = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        page = Math.Min(page, pageCount);

        var orderedQuery = sort switch
        {
            TrackLyricOffsetSort.Title => query
                .OrderBy(offset => offset.DisplayTitle)
                .ThenBy(offset => offset.DisplayArtist)
                .ThenByDescending(offset => offset.UpdatedAtUtcStorage),
            TrackLyricOffsetSort.OffsetMagnitude => query
                .OrderByDescending(offset => Math.Abs(offset.OffsetMilliseconds))
                .ThenByDescending(offset => offset.UpdatedAtUtcStorage),
            _ => query.OrderByDescending(offset => offset.UpdatedAtUtcStorage)
        };
        var records = await orderedQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var entries = records
            .Select(record => new TrackLyricOffsetEntry(
                new TrackLyricOffsetRecordKey(
                    record.NormalizedTitle,
                    record.NormalizedArtist,
                    record.NormalizedLyricSource,
                    record.DurationBucketSeconds),
                record.DisplayTitle,
                record.DisplayArtist,
                record.Album,
                record.SourceApp,
                record.LyricSource,
                record.SongId,
                record.OffsetMilliseconds,
                record.UpdatedAtUtc))
            .ToArray();

        // A successful page read is an explicit recovery opportunity. Avoid
        // reopening the database on each playback frame after a transient fault.
        if (_loadFailed) Prepare(cancellationToken);

        return new TrackLyricOffsetPage(
            entries,
            sources,
            page,
            pageSize,
            pageCount,
            totalCount,
            unfilteredCount);
    }

    public Task<TrackLyricOffsetSaveResult> SetOffsetAsync(
        TrackInfo track,
        string lyricSource,
        int offsetMilliseconds,
        CancellationToken cancellationToken = default)
    {
        if (track is null || !TryCreateIdentity(track, lyricSource, out var identity))
        {
            return Task.FromResult(new TrackLyricOffsetSaveResult(false, "当前歌曲或歌词源尚不可用。"));
        }

        return WriteAsync(context => SetOffsetCoreAsync(
            context, identity.Key, track, lyricSource, offsetMilliseconds, cancellationToken), cancellationToken);
    }

    public Task<TrackLyricOffsetSaveResult> SetOffsetAsync(
        TrackLyricOffsetRecordKey recordKey,
        int offsetMilliseconds,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidKey(recordKey))
        {
            return Task.FromResult(new TrackLyricOffsetSaveResult(false, "没有找到要修改的单曲偏移记录。"));
        }

        return WriteAsync(context => SetOffsetCoreAsync(
            context, recordKey, null, null, offsetMilliseconds, cancellationToken), cancellationToken);
    }

    public Task<TrackLyricOffsetSaveResult> DeleteAsync(
        TrackLyricOffsetRecordKey recordKey,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidKey(recordKey))
        {
            return Task.FromResult(new TrackLyricOffsetSaveResult(false, "偏移记录无效。"));
        }

        return WriteAsync(async context =>
        {
            var existing = await FindEntityAsync(context, recordKey, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                context.TrackLyricOffsets.Remove(existing);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (_syncRoot)
            {
                _offsets?.Remove(recordKey);
            }

            return new TrackLyricOffsetSaveResult(true, null);
        }, cancellationToken);
    }

    public Task<TrackLyricOffsetSaveResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        return WriteAsync(async context =>
        {
            await context.TrackLyricOffsets.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            lock (_syncRoot)
            {
                _offsets = new();
                _loadFailed = false;
            }

            return new TrackLyricOffsetSaveResult(true, null);
        }, cancellationToken, "清除单曲歌词偏移失败");
    }

    private static bool IsValidKey(TrackLyricOffsetRecordKey key) =>
        !string.IsNullOrWhiteSpace(key.NormalizedTitle) &&
        key.NormalizedArtist is not null &&
        !string.IsNullOrWhiteSpace(key.NormalizedLyricSource) &&
        key.DurationBucketSeconds >= 0;

    public static bool TryCreateIdentity(
        TrackInfo track,
        string? lyricSource,
        out TrackLyricOffsetIdentity identity)
    {
        var title = NormalizeIdentityPart(track.Title);
        var artist = NormalizeIdentityPart(track.Artist);
        var normalizedLyricSource = NormalizeIdentityPart(lyricSource);
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(normalizedLyricSource))
        {
            identity = default;
            return false;
        }

        identity = new TrackLyricOffsetIdentity(
            title,
            artist,
            normalizedLyricSource,
            CreateDurationBucket(track.Duration));
        return true;
    }

    public static int CreateDurationBucket(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return 0;
        }

        return Math.Max(
            DurationBucketSizeSeconds,
            (int)Math.Round(
                duration.TotalSeconds / DurationBucketSizeSeconds,
                MidpointRounding.AwayFromZero) * DurationBucketSizeSeconds);
    }

    public static string NormalizeIdentityPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var simplified = ChineseScriptConverter.ToSimplified(
            value.Trim().Normalize(NormalizationForm.FormKC)).ToLowerInvariant();
        var builder = new StringBuilder(simplified.Length);
        foreach (var ch in simplified)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        lock (_lifetimeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_activeWrites == 0)
            {
                _writeGate.Dispose();
            }
        }
    }

    private void BeginWrite()
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeWrites++;
        }
    }

    private void EndWrite()
    {
        lock (_lifetimeGate)
        {
            _activeWrites--;
            if (_disposed && _activeWrites == 0)
            {
                _writeGate.Dispose();
            }
        }
    }

    private async Task<TrackLyricOffsetSaveResult> WriteAsync(
        Func<UserDataDbContext, Task<TrackLyricOffsetSaveResult>> write,
        CancellationToken cancellationToken,
        string operation = "保存单曲歌词偏移失败")
    {
        BeginWrite();
        try
        {
            // Queue writes in call order before moving even an uncontended write off the Dispatcher.
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                await using var context = CreateContext();
                EnsureSchema(context, cancellationToken);
                return await write(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error($"{operation}: {ex.Message}");
                return new TrackLyricOffsetSaveResult(false, ex.Message);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            EndWrite();
        }
    }

    private async Task<TrackLyricOffsetSaveResult> SetOffsetCoreAsync(
        UserDataDbContext context,
        TrackLyricOffsetRecordKey key,
        TrackInfo? track,
        string? lyricSource,
        int offsetMilliseconds,
        CancellationToken cancellationToken)
    {
        List<TrackLyricOffsetRecordKey> keysToDelete;
        lock (_syncRoot)
        {
            _offsets ??= LoadIndex(context, cancellationToken);
            _loadFailed = false;
            keysToDelete = ResolveKeysToReplace(_offsets, key);
        }

        var entity = await FindEntityAsync(context, key, cancellationToken).ConfigureAwait(false);
        if (entity is null && track is null)
        {
            return new TrackLyricOffsetSaveResult(false, "没有找到要修改的单曲偏移记录。");
        }

        foreach (var otherKey in keysToDelete)
        {
            var other = await FindEntityAsync(context, otherKey, cancellationToken).ConfigureAwait(false);
            if (other is not null)
            {
                context.TrackLyricOffsets.Remove(other);
            }
        }

        var offset = new CachedOffset(NormalizeOffset(offsetMilliseconds), DateTimeOffset.UtcNow);
        if (offset.Milliseconds == 0)
        {
            if (entity is not null)
            {
                context.TrackLyricOffsets.Remove(entity);
            }
        }
        else
        {
            if (entity is null)
            {
                entity = new TrackLyricOffset
                {
                    NormalizedTitle = key.NormalizedTitle,
                    NormalizedArtist = key.NormalizedArtist,
                    NormalizedLyricSource = key.NormalizedLyricSource,
                    DurationBucketSeconds = key.DurationBucketSeconds
                };
                context.TrackLyricOffsets.Add(entity);
            }

            // Edits from the settings list keep the latest persisted display metadata.
            if (track is not null)
            {
                entity.DisplayTitle = track.Title.Trim();
                entity.DisplayArtist = track.Artist.Trim();
                entity.Album = track.Album?.Trim() ?? string.Empty;
                entity.SourceApp = track.SourceApp?.Trim() ?? string.Empty;
                entity.LyricSource = lyricSource!.Trim();
                entity.SongId = track.SongId?.Trim() ?? string.Empty;
            }
            entity.OffsetMilliseconds = offset.Milliseconds;
            entity.UpdatedAtUtc = offset.UpdatedAtUtc;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        lock (_syncRoot)
        {
            foreach (var otherKey in keysToDelete)
            {
                _offsets.Remove(otherKey);
            }

            if (offset.Milliseconds == 0)
            {
                _offsets.Remove(key);
            }
            else
            {
                _offsets[key] = offset;
            }
        }

        return new TrackLyricOffsetSaveResult(true, null);
    }

    private void EnsureSchema(UserDataDbContext context, CancellationToken cancellationToken)
    {
        lock (_syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_schemaReady)
            {
                return;
            }

            context.Database.EnsureCreated();
            context.Database.ExecuteSqlRaw(
                "CREATE INDEX IF NOT EXISTS IX_TrackLyricOffsets_UpdatedAtUtc ON TrackLyricOffsets (UpdatedAtUtc)");
            context.Database.ExecuteSqlRaw(
                "CREATE INDEX IF NOT EXISTS IX_TrackLyricOffsets_LyricSource_UpdatedAtUtc ON TrackLyricOffsets (LyricSource, UpdatedAtUtc)");
            _schemaReady = true;
        }
    }

    // Build and publish under _syncRoot, the same lock used to publish successful writes.
    private static Dictionary<TrackLyricOffsetRecordKey, CachedOffset> LoadIndex(
        UserDataDbContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = context.TrackLyricOffsets.AsNoTracking().Select(row => new TrackLyricOffset
        {
            NormalizedTitle = row.NormalizedTitle,
            NormalizedArtist = row.NormalizedArtist,
            NormalizedLyricSource = row.NormalizedLyricSource,
            DurationBucketSeconds = row.DurationBucketSeconds,
            OffsetMilliseconds = row.OffsetMilliseconds,
            UpdatedAtUtcStorage = row.UpdatedAtUtcStorage
        });

        var index = new Dictionary<TrackLyricOffsetRecordKey, CachedOffset>();
        foreach (var row in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = new TrackLyricOffsetRecordKey(row.NormalizedTitle, row.NormalizedArtist,
                row.NormalizedLyricSource, row.DurationBucketSeconds);
            index[key] = new CachedOffset(NormalizeOffset(row.OffsetMilliseconds), row.UpdatedAtUtc);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return index;
    }

    private static TrackLyricOffsetResolution ResolveBucket(
        Dictionary<TrackLyricOffsetRecordKey, CachedOffset> offsets, TrackLyricOffsetRecordKey key)
    {
        var seconds = key.DurationBucketSeconds;
        if (offsets.Count == 0) return TrackLyricOffsetResolution.None;
        if (offsets.TryGetValue(key, out var exact))
        {
            return new(exact.Milliseconds, TrackLyricOffsetMatchKind.Exact, seconds, exact.UpdatedAtUtc);
        }

        if (seconds <= 0)
        {
            return TrackLyricOffsetResolution.None;
        }

        // Legacy records may use odd seconds. Only compare timestamps within the same distance.
        for (var distance = 1; distance <= DurationToleranceSeconds; distance++)
        {
            var lower = key with { DurationBucketSeconds = seconds - distance };
            var upper = key with { DurationBucketSeconds = seconds + distance };
            var hasUpper = offsets.TryGetValue(upper, out var after);
            if (lower.DurationBucketSeconds > 0 && offsets.TryGetValue(lower, out var before) &&
                (!hasUpper || before.UpdatedAtUtc >= after.UpdatedAtUtc))
            {
                return new(before.Milliseconds, TrackLyricOffsetMatchKind.NearbyDuration,
                    lower.DurationBucketSeconds, before.UpdatedAtUtc);
            }

            if (hasUpper)
            {
                return new(after.Milliseconds, TrackLyricOffsetMatchKind.NearbyDuration,
                    upper.DurationBucketSeconds, after.UpdatedAtUtc);
            }
        }

        return offsets.TryGetValue(key with { DurationBucketSeconds = 0 }, out var unknown)
            ? new(unknown.Milliseconds, TrackLyricOffsetMatchKind.UnknownDurationFallback, 0, unknown.UpdatedAtUtc)
            : TrackLyricOffsetResolution.None;
    }

    private static List<TrackLyricOffsetRecordKey> ResolveKeysToReplace(
        Dictionary<TrackLyricOffsetRecordKey, CachedOffset> offsets, TrackLyricOffsetRecordKey key)
    {
        // The exact row is updated or removed separately. Never remove a second nearby row.
        var keys = new List<TrackLyricOffsetRecordKey>(2);
        if (key.DurationBucketSeconds > 0)
        {
            var match = ResolveBucket(offsets, key);
            if (match.MatchKind == TrackLyricOffsetMatchKind.NearbyDuration)
            {
                keys.Add(key with { DurationBucketSeconds = match.MatchedDurationBucketSeconds });
            }

            var unknown = key with { DurationBucketSeconds = 0 };
            if (offsets.ContainsKey(unknown))
            {
                keys.Add(unknown);
            }
        }

        return keys;
    }

    private static async Task<TrackLyricOffset?> FindEntityAsync(
        UserDataDbContext context,
        TrackLyricOffsetRecordKey key,
        CancellationToken cancellationToken)
    {
        return await context.TrackLyricOffsets.FirstOrDefaultAsync(
            offset =>
                offset.NormalizedTitle == key.NormalizedTitle &&
                offset.NormalizedArtist == key.NormalizedArtist &&
                offset.NormalizedLyricSource == key.NormalizedLyricSource &&
                offset.DurationBucketSeconds == key.DurationBucketSeconds,
            cancellationToken).ConfigureAwait(false);
    }

    private static int NormalizeOffset(int value)
    {
        return Math.Clamp(value, MinimumOffsetMilliseconds, MaximumOffsetMilliseconds);
    }

    private static string[] SplitSearchTerms(string? search)
    {
        return string.IsNullOrWhiteSpace(search)
            ? Array.Empty<string>()
            : search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private readonly record struct CachedOffset(int Milliseconds, DateTimeOffset UpdatedAtUtc);
}

public readonly record struct TrackLyricOffsetIdentity(
    string NormalizedTitle,
    string NormalizedArtist,
    string NormalizedLyricSource,
    int DurationBucketSeconds)
{
    internal TrackLyricOffsetRecordKey Key => new(
        NormalizedTitle,
        NormalizedArtist,
        NormalizedLyricSource,
        DurationBucketSeconds);
}

public readonly record struct TrackLyricOffsetRecordKey(
    string NormalizedTitle,
    string NormalizedArtist,
    string NormalizedLyricSource,
    int DurationBucketSeconds);

public sealed record TrackLyricOffsetEntry(
    TrackLyricOffsetRecordKey Key,
    string DisplayTitle,
    string DisplayArtist,
    string Album,
    string SourceApp,
    string LyricSource,
    string SongId,
    int OffsetMilliseconds,
    DateTimeOffset UpdatedAtUtc);

public sealed record TrackLyricOffsetPage(
    IReadOnlyList<TrackLyricOffsetEntry> Entries,
    IReadOnlyList<string> LyricSources,
    int Page,
    int PageSize,
    int PageCount,
    int TotalCount,
    int UnfilteredCount);

public enum TrackLyricOffsetSort
{
    Updated,
    Title,
    OffsetMagnitude
}

public readonly record struct TrackLyricOffsetResolution(
    int OffsetMilliseconds,
    TrackLyricOffsetMatchKind MatchKind,
    int MatchedDurationBucketSeconds,
    DateTimeOffset? UpdatedAtUtc)
{
    public static TrackLyricOffsetResolution None => new(0, TrackLyricOffsetMatchKind.None, 0, null);
    public bool HasStoredOffset => MatchKind != TrackLyricOffsetMatchKind.None;
}

public readonly record struct TrackLyricOffsetSaveResult(bool IsSaved, string? ErrorMessage);

public enum TrackLyricOffsetMatchKind
{
    None,
    Exact,
    NearbyDuration,
    UnknownDurationFallback
}
