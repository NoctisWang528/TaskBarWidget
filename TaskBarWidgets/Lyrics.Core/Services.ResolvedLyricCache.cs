using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Services;

/// <summary>
/// Persists final lyric resolutions by normalized title and artist.
/// </summary>
public sealed class JsonResolvedLyricCache : IContextualResolvedLyricCache, IDisposable, IVersionedLyricCache
{
    public const int CurrentVersion = 2;
    public const string DefaultFileName = "resolved-lyrics-v1.json";
    public const string LegacyFileName = "user-lyric-bindings-v1.json";

    private const string CacheKeyVersion = "resolved-lyrics-key-v1";
    private const string ScopedCacheKeyVersion = "resolved-lyrics-key-v2";
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly string _legacyFilePath;
    private LyricCacheGeneration Generation { get; } = new();
    LyricCacheGeneration IVersionedLyricCache.Generation => Generation;
    private Dictionary<string, ResolvedLyricCacheEntry>? _entries;
    private readonly HashSet<string> _diskEntries = new(StringComparer.Ordinal);
    private bool _loadAttempted;
    private bool _persistFailed;
    private bool _disposed;

    public JsonResolvedLyricCache()
        : this(GetDefaultFilePath())
    {
    }

    public JsonResolvedLyricCache(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Resolved lyric cache path cannot be empty.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
        _legacyFilePath = GetLegacyFilePath(_filePath);
    }

    public static JsonResolvedLyricCache CreateDefault() =>
        new(GetDefaultFilePath());

    public bool TryGet(TrackInfo track, out ResolvedLyrics? resolvedLyrics)
        => TryGetCore(track, null, out resolvedLyrics);

    public bool TryGet(TrackInfo track, string context, out ResolvedLyrics? resolvedLyrics)
        => TryGetCore(track, context, out resolvedLyrics);

    private bool TryGetCore(TrackInfo track, string? context, out ResolvedLyrics? resolvedLyrics)
    {
        resolvedLyrics = null;
        if (track is null || !TryCreateCacheKey(track.Title, track.Artist, context, out var key))
        {
            return false;
        }

        lock (Generation.Gate)
        {
            if (_disposed || !EnsureLoaded() || !_entries!.TryGetValue(key, out var entry))
            {
                return false;
            }

            var acquisition = _diskEntries.Remove(key)
                ? LyricAcquisitionKind.DiskCache
                : LyricAcquisitionKind.MemoryCache;
            if (!TryCreateResolvedLyrics(entry, acquisition, out resolvedLyrics))
            {
                RemoveInvalidEntry(key);
                resolvedLyrics = null;
                return false;
            }

            return true;
        }
    }

    public bool Store(TrackInfo track, ResolvedLyrics resolvedLyrics)
        => StoreCore(track, resolvedLyrics, null).IsSaved;

    public bool Store(TrackInfo track, ResolvedLyrics resolvedLyrics, string context)
        => StoreCore(track, resolvedLyrics, context).IsSaved;

    public ResolvedLyricCacheStoreResult StoreWithResult(TrackInfo track, ResolvedLyrics resolvedLyrics)
        => StoreCore(track, resolvedLyrics, null);

    public ResolvedLyricCacheStoreResult StoreWithResult(
        TrackInfo track,
        ResolvedLyrics resolvedLyrics,
        string context) => StoreCore(track, resolvedLyrics, context);

    private ResolvedLyricCacheStoreResult StoreCore(TrackInfo track, ResolvedLyrics resolvedLyrics, string? context)
    {
        if (track is null || resolvedLyrics is null)
        {
            return new(false, "当前歌曲或歌词内容不可用。");
        }

        if (!TryCreateCacheKey(track.Title, track.Artist, context, out var key))
        {
            Log.Warn($"Resolved lyric cache rejected track '{track.Id}', candidate '{resolvedLyrics.CandidateId}': title or artist is invalid.");
            return new(false, "当前歌曲缺少有效的标题或歌手。");
        }

        if (!TryCreateEntry(track, resolvedLyrics, context, out var entry))
        {
            var reason = GetContentValidationFailure(resolvedLyrics.Content) ?? "歌词来源或候选信息无效";
            Log.Warn($"Resolved lyric cache rejected track '{track.Id}', candidate '{resolvedLyrics.CandidateId}': {reason}.");
            return new(false, $"{reason}。");
        }

        lock (Generation.Gate)
        {
            if (_disposed || !EnsureLoaded())
            {
                return new(false, !_disposed && !_loadAttempted
                    ? "歌词缓存暂时无法读取，请稍后重试。"
                    : "歌词缓存当前不可用，请重启应用后重试。");
            }

            // The generation gate also protects readers. Roll back only the key
            // being changed instead of copying every song before each save.
            var existed = _entries!.TryGetValue(key, out var previous);
            _entries[key] = entry;
            var saved = false;
            try
            {
                saved = PersistEntries(_entries);
                if (!saved) return new(false, "缓存文件写入失败，请检查用户数据目录和磁盘空间。");
            }
            finally
            {
                if (!saved)
                {
                    if (existed) _entries[key] = previous!;
                    else _entries.Remove(key);
                }
            }
            _diskEntries.Remove(key);
            return new(true, null);
        }
    }

    public void Clear() => Generation.Clear(() =>
    {
        if (_disposed) return;
        _entries = new Dictionary<string, ResolvedLyricCacheEntry>(StringComparer.Ordinal);
        _diskEntries.Clear();
        _loadAttempted = true;
        _persistFailed = false;
        DeleteFile(_filePath, "resolved lyric cache");
        if (!string.Equals(_legacyFilePath, _filePath, StringComparison.OrdinalIgnoreCase))
        {
            DeleteFile(_legacyFilePath, "legacy user lyric binding cache");
        }
    });

    public bool TryReleaseMemory()
    {
        if (!Monitor.TryEnter(Generation.Gate)) return false;
        try
        {
            // Preserve the last good snapshot after a failed replacement. An
            // empty table may represent a clear whose file deletion failed.
            if (!_persistFailed && _entries is { Count: > 0 })
            {
                _entries = null;
                _diskEntries.Clear();
                _diskEntries.TrimExcess();
                _loadAttempted = false;
            }
            return true;
        }
        finally { Monitor.Exit(Generation.Gate); }
    }

    public void Dispose()
    {
        lock (Generation.Gate)
        {
            _disposed = true;
            _entries = null;
            _diskEntries.Clear();
        }
    }

    private static string GetDefaultFilePath()
    {
        var directory = AppDataPaths.LyricsDirectory;
        return Path.Combine(directory, DefaultFileName);
    }

    private static string GetLegacyFilePath(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        return string.IsNullOrWhiteSpace(directory)
            ? Path.GetFullPath(LegacyFileName)
            : Path.Combine(directory, LegacyFileName);
    }

    private bool EnsureLoaded()
    {
        if (_loadAttempted)
        {
            return _entries is not null;
        }

        _loadAttempted = true;
        try
        {
            ResolvedLyricCacheEnvelope? envelope;
            using (var stream = OpenIfPresent(_filePath))
            {
                if (stream is null) return TryLoadLegacyOrInitializeEmpty();
                envelope = JsonSerializer.Deserialize<ResolvedLyricCacheEnvelope>(stream, SerializerOptions);
            }

            if (envelope is null ||
                (envelope.Version != CurrentVersion && envelope.Version != 1) ||
                envelope.Entries is null)
            {
                return MarkLoadFailure("version or structure is invalid");
            }

            var validEntries = new Dictionary<string, ResolvedLyricCacheEntry>(StringComparer.Ordinal);
            var invalidCount = 0;
            foreach (var pair in envelope.Entries)
            {
                if (!IsValidEntry(pair.Key, pair.Value))
                {
                    invalidCount++;
                    continue;
                }

                validEntries[pair.Key] = pair.Value!;
            }

            _entries = validEntries;
            _diskEntries.Clear();
            foreach (var key in validEntries.Keys)
            {
                _diskEntries.Add(key);
            }
            if (invalidCount > 0 && !PersistEntries(validEntries))
            {
                Log.Warn($"Invalid records in resolved lyric cache '{_filePath}' could not be removed from disk.");
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Retry only on the next explicit lookup or save. Invalid JSON and
            // unsupported versions stay quarantined until clear or restart.
            _loadAttempted = false;
            return MarkLoadFailure(exception.Message);
        }
        catch (Exception exception) when (IsPersistenceFailure(exception))
        {
            return MarkLoadFailure(exception.Message);
        }
    }

    // File.Exists also returns false on access errors. Only genuine absence
    // permits an empty cache or migration from the previous format.
    private static FileStream? OpenIfPresent(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private bool TryLoadLegacyOrInitializeEmpty()
    {
        var migratedEntries = new Dictionary<string, ResolvedLyricCacheEntry>(StringComparer.Ordinal);
        using (var stream = OpenIfPresent(_legacyFilePath))
        {
            if (stream is null)
            {
                _entries = migratedEntries;
                return true;
            }

            var envelope = JsonSerializer.Deserialize<LegacyStoreEnvelope>(stream, SerializerOptions);
            if (envelope is null ||
                envelope.Version != 1 ||
                envelope.Bindings is null)
            {
                return MarkLoadFailure("legacy cache migration failed");
            }

            foreach (var binding in envelope.Bindings)
            {
                if (!TryConvertLegacyBinding(binding, out var key, out var entry))
                {
                    return MarkLoadFailure("legacy cache migration failed");
                }

                // The old store appended newer selections, so assignment order
                // intentionally gives the last record precedence.
                migratedEntries[key] = entry!;
            }
        }

        if (!PersistEntries(migratedEntries))
        {
            _loadAttempted = false;
            return MarkLoadFailure("legacy cache migration could not be persisted");
        }

        _entries = migratedEntries;
        _diskEntries.Clear();
        foreach (var key in migratedEntries.Keys)
        {
            _diskEntries.Add(key);
        }
        DeleteFile(_legacyFilePath, "legacy user lyric binding cache after migration");
        return true;
    }

    private bool PersistEntries(IReadOnlyDictionary<string, ResolvedLyricCacheEntry> entries)
    {
        try
        {
            AtomicFile.Write(_filePath, stream => JsonSerializer.Serialize(
                stream,
                new ResolvedLyricCacheEnvelope(CurrentVersion, entries),
                SerializerOptions));
            _persistFailed = false;
            return true;
        }
        catch (Exception exception) when (IsPersistenceFailure(exception))
        {
            _persistFailed = true;
            Log.Warn($"Failed to persist resolved lyric cache '{_filePath}': {exception.Message}");
            return false;
        }
    }

    private void RemoveInvalidEntry(string key)
    {
        if (_entries is null || !_entries.Remove(key))
        {
            return;
        }

        if (!PersistEntries(_entries))
        {
            Log.Warn($"Invalid record '{key}' in resolved lyric cache '{_filePath}' could not be removed from disk.");
        }
    }

    private static bool TryCreateEntry(
        TrackInfo track,
        ResolvedLyrics resolvedLyrics,
        string? context,
        out ResolvedLyricCacheEntry entry)
    {
        entry = new ResolvedLyricCacheEntry(
            track.Id,
            track.Title,
            track.Artist,
            track.Album,
            track.SourceApp,
            track.Duration,
            track.SongId,
            resolvedLyrics.ProviderId.Value,
            resolvedLyrics.CandidateId,
            resolvedLyrics.Acquisition,
            resolvedLyrics.Diagnostics is null
                ? null
                : new Dictionary<string, string>(resolvedLyrics.Diagnostics, StringComparer.Ordinal),
            resolvedLyrics.Content,
            context);
        return IsValidEntryForTrack(track, entry);
    }

    private static bool TryConvertLegacyBinding(
        LegacyBindingRecord? binding,
        out string key,
        out ResolvedLyricCacheEntry? entry)
    {
        key = string.Empty;
        entry = null;
        if (binding is null ||
            !TryCreateCacheKey(binding.Title, binding.Artist, out key) ||
            binding.Duration <= TimeSpan.Zero)
        {
            return false;
        }

        entry = new ResolvedLyricCacheEntry(
            binding.TrackId,
            binding.Title,
            binding.Artist,
            binding.Album,
            binding.SourceApp,
            binding.Duration,
            binding.SongId,
            binding.ProviderId,
            binding.CandidateId,
            binding.Acquisition,
            binding.Diagnostics,
            binding.Content);
        if (!IsValidEntry(key, entry))
        {
            entry = null;
            return false;
        }

        return true;
    }

    private static bool IsValidEntry(string key, ResolvedLyricCacheEntry? entry)
    {
        return entry is not null &&
            TryCreateCacheKey(entry.Title, entry.Artist, entry.SelectionContext, out var expectedKey) &&
            string.Equals(key, expectedKey, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(entry.ProviderId) &&
            !string.IsNullOrWhiteSpace(entry.CandidateId) &&
            Enum.IsDefined(entry.Acquisition) &&
            entry.Diagnostics is not null &&
            entry.Diagnostics.All(pair =>
                !string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null) &&
            IsValidContent(entry.Content);
    }

    private static bool IsValidEntryForTrack(TrackInfo track, ResolvedLyricCacheEntry entry) =>
        TryCreateCacheKey(track.Title, track.Artist, entry.SelectionContext, out var key) &&
        IsValidEntry(key, entry);

    private static bool TryCreateResolvedLyrics(
        ResolvedLyricCacheEntry entry,
        LyricAcquisitionKind acquisition,
        out ResolvedLyrics? resolvedLyrics)
    {
        resolvedLyrics = null;
        if (!IsValidContent(entry.Content) ||
            string.IsNullOrWhiteSpace(entry.ProviderId) ||
            string.IsNullOrWhiteSpace(entry.CandidateId) ||
            entry.Diagnostics is null)
        {
            return false;
        }

        try
        {
            resolvedLyrics = CreateResolvedLyrics(entry, acquisition);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static ResolvedLyrics CreateResolvedLyrics(
        ResolvedLyricCacheEntry entry,
        LyricAcquisitionKind acquisition) =>
        new(
            entry.Content!,
            new LyricProviderId(entry.ProviderId!),
            entry.CandidateId!,
            acquisition,
            new Dictionary<string, string>(entry.Diagnostics!, StringComparer.Ordinal));

    private static bool IsValidContent(ParsedLyrics? content) => GetContentValidationFailure(content) is null;

    private static string? GetContentValidationFailure(ParsedLyrics? content)
    {
        if (content is null)
        {
            return "歌词内容缺失";
        }

        if (!Enum.IsDefined(content.TimingKind) ||
            !Enum.IsDefined(content.TimingProvenance) ||
            !Enum.IsDefined(content.Format) ||
            content.Lines is null ||
            (!content.IsPureMusic && content.Lines.Count == 0))
        {
            return "歌词结构无效";
        }

        for (var lineIndex = 0; lineIndex < content.Lines.Count; lineIndex++)
        {
            var line = content.Lines[lineIndex];
            if (line is null ||
                string.IsNullOrWhiteSpace(line.Text) ||
                line.StartTime < TimeSpan.Zero ||
                (line.EndTime is { } endTime && endTime < line.StartTime) ||
                line.Segments is null)
            {
                return $"第 {lineIndex + 1} 行无效";
            }

            for (var segmentIndex = 0; segmentIndex < line.Segments.Count; segmentIndex++)
            {
                var segment = line.Segments[segmentIndex];
                if (segment is null ||
                    segment.StartTime < line.StartTime ||
                    segment.EndTime <= segment.StartTime ||
                    string.IsNullOrEmpty(segment.Text) ||
                    (line.EndTime is { } lineEnd && segment.EndTime > lineEnd))
                {
                    return $"第 {lineIndex + 1} 行的第 {segmentIndex + 1} 个片段无效";
                }
            }
        }

        return null;
    }

    private static bool TryCreateCacheKey(
        string? title,
        string? artist,
        out string key)
        => TryCreateCacheKey(title, artist, null, out key);

    private static bool TryCreateCacheKey(
        string? title,
        string? artist,
        string? context,
        out string key)
    {
        key = string.Empty;
        var normalizedTitle = NormalizeRequired(title);
        var normalizedArtist = NormalizeRequired(artist);
        if (normalizedTitle is null || normalizedArtist is null)
        {
            return false;
        }

        var canonical = string.Concat(
            context is null ? CacheKeyVersion : ScopedCacheKeyVersion,
            ":title:", normalizedTitle.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ":", normalizedTitle,
            ":artist:", normalizedArtist.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ":", normalizedArtist,
            context is null ? "" : $":context:{context.Length}:{context}");
        key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return true;
    }

    private static string? NormalizeRequired(string? value)
    {
        if (value is null)
        {
            return null;
        }

        string normalized;
        try
        {
            normalized = value.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return null;
        }

        var builder = new StringBuilder(normalized.Length);
        var pendingWhitespace = false;
        foreach (var character in normalized)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingWhitespace = builder.Length > 0;
                continue;
            }

            if (pendingWhitespace)
            {
                builder.Append(' ');
                pendingWhitespace = false;
            }

            builder.Append(character);
        }

        var result = builder.ToString().Trim();
        return string.IsNullOrEmpty(result) ? null : result.ToUpperInvariant();
    }

    private bool MarkLoadFailure(string detail)
    {
        _entries = null;
        Log.Warn($"Failed to read resolved lyric cache '{_filePath}': {detail}");
        return false;
    }

    private static void DeleteFile(string filePath, string description)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Failed to delete {description} '{filePath}': {exception.Message}");
        }
    }

    private static bool IsPersistenceFailure(Exception exception) =>
        exception is IOException or
        UnauthorizedAccessException or
        JsonException or
        NotSupportedException or
        InvalidOperationException or
        ArgumentException;

    private sealed record LegacyStoreEnvelope(
        int Version,
        IReadOnlyList<LegacyBindingRecord?>? Bindings);

    private sealed record LegacyBindingRecord(
        string? TrackId,
        string? Title,
        string? Artist,
        string? Album,
        string? SourceApp,
        TimeSpan Duration,
        string? SongId,
        string? ProviderId,
        string? CandidateId,
        LyricAcquisitionKind Acquisition,
        IReadOnlyDictionary<string, string>? Diagnostics,
        ParsedLyrics? Content);
}
