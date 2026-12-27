using System.Security.Cryptography;
using System.Text;
using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Services;

public sealed class LyricPipelineCache : ILyricPipelineCache, IVersionedLyricCache
{
    public const int RawCacheVersion = 1;
    public const int ParsedCacheVersion = 1;

    private static readonly object DefaultGate = new();
    private static (string Directory, LyricPipelineCache Cache)? _default;

    private readonly ILyricCacheStore<RawLyricCacheEnvelope> _rawStore;
    private readonly ILyricCacheStore<ParsedLyricCacheEnvelope> _parsedStore;
    private LyricCacheGeneration Generation { get; } = new();
    LyricCacheGeneration IVersionedLyricCache.Generation => Generation;

    private LyricPipelineCache(string directory)
    {
        // Directory deletion must also exclude disk reads, promotions and repairs.
        // Memory hits still bypass the gate.
        _rawStore = new JsonLyricCacheStore<RawLyricCacheEnvelope>(
            Path.Combine(directory, "lyric-pipeline-raw-v1.json"), Generation.Gate);
        _parsedStore = new JsonLyricCacheStore<ParsedLyricCacheEnvelope>(
            Path.Combine(directory, "lyric-pipeline-parsed-v1.json"), Generation.Gate);
    }

    public LyricPipelineCache(
        ILyricCacheStore<RawLyricCacheEnvelope> rawStore,
        ILyricCacheStore<ParsedLyricCacheEnvelope> parsedStore)
    {
        _rawStore = rawStore ?? throw new ArgumentNullException(nameof(rawStore));
        _parsedStore = parsedStore ?? throw new ArgumentNullException(nameof(parsedStore));
    }

    public static LyricPipelineCache CreateDefault()
    {
        // Only the default factory depends on host configuration. All coordinators for
        // the same data root must see each other's in-memory writes and invalidations.
        var directory = AppDataPaths.LyricCacheDirectory;
        lock (DefaultGate)
        {
            if (_default is { } current && string.Equals(current.Directory, directory, StringComparison.OrdinalIgnoreCase))
            {
                return current.Cache;
            }

            var cache = new LyricPipelineCache(directory);
            _default = (directory, cache);
            return cache;
        }
    }

    public static void ClearDefault()
    {
        CreateDefault().Clear();
        DeleteLegacyCacheFiles();
    }

    private void Clear() => Generation.Clear(() =>
    {
        _rawStore.Clear();
        _parsedStore.Clear();
    });

    /// <summary>
    /// Run the host's synchronous, validated Data/cache cleanup under the default
    /// stores' gate. Reload surviving files lazily even if deletion was interrupted.
    /// Does not touch final selections or offsets in Data/lyrics.
    /// </summary>
    public static void ClearDefaultWithStorage(Action clearStorage)
    {
        ArgumentNullException.ThrowIfNull(clearStorage);
        var cache = CreateDefault();
        cache.Generation.Clear(() =>
        {
            try
            {
                clearStorage();
            }
            finally
            {
                cache.ResetFileStores(persistedOnly: false);
            }
        });
    }

    // No database or cache creation for an idle player. Both file stores are
    // owned by this existing default instance and share its generation gate.
    public static bool TryReleaseDefaultMemory()
    {
        LyricPipelineCache? cache;
        lock (DefaultGate) cache = _default?.Cache;
        if (cache is null) return true;
        if (!Monitor.TryEnter(cache.Generation.Gate)) return false;
        try
        {
            cache.ResetFileStores(persistedOnly: true);
            return true;
        }
        finally { Monitor.Exit(cache.Generation.Gate); }
    }

    private void ResetFileStores(bool persistedOnly)
    {
        ((JsonLyricCacheStore<RawLyricCacheEnvelope>)_rawStore).ResetMemory(persistedOnly);
        ((JsonLyricCacheStore<ParsedLyricCacheEnvelope>)_parsedStore).ResetMemory(persistedOnly);
    }

    public bool TryGetRaw(
        LyricProviderId providerId,
        string candidateId,
        out RawLyricPayload? payload,
        out LyricAcquisitionKind acquisition)
    {
        var key = BuildKey(providerId, candidateId);
        var version = Generation.Version;
        if (!_rawStore.TryGet(key, out var envelope, out acquisition) || envelope is null)
        {
            payload = null;
            return false;
        }

        if (!IsValidRawEnvelope(envelope, providerId, candidateId))
        {
            Generation.Mutate(version, default, () => _rawStore.Remove(key));
            payload = null;
            acquisition = LyricAcquisitionKind.Unknown;
            return false;
        }

        payload = new RawLyricPayload(
            providerId,
            candidateId,
            envelope.Format,
            envelope.OriginalLyrics,
            envelope.TranslationLyrics,
            envelope.IsEncrypted,
            envelope.IsPureMusic,
            envelope.Diagnostics,
            hasStableIdentity: true);
        return true;
    }

    public void StoreRaw(RawLyricPayload payload, DateTimeOffset fetchedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.HasStableIdentity)
        {
            return;
        }

        var envelope = new RawLyricCacheEnvelope(
            RawCacheVersion,
            payload.ProviderId.Value,
            payload.CandidateId,
            payload.Format,
            ComputePayloadHash(payload),
            fetchedAtUtc,
            payload.OriginalLyrics,
            payload.TranslationLyrics,
            payload.IsEncrypted,
            payload.IsPureMusic,
            payload.Diagnostics);
        _rawStore.Store(BuildKey(payload.ProviderId, payload.CandidateId), envelope);
    }

    public void Invalidate(LyricProviderId providerId, string candidateId)
    {
        var key = BuildKey(providerId, candidateId);
        _rawStore.Remove(key);
        _parsedStore.Remove(key);
    }

    public bool TryGetParsed(
        RawLyricPayload rawPayload,
        string parserId,
        string parserVersion,
        string normalizationVersion,
        out ParsedLyrics? parsedLyrics,
        out LyricAcquisitionKind acquisition)
    {
        ArgumentNullException.ThrowIfNull(rawPayload);
        ValidateVersion(parserId, nameof(parserId));
        ValidateVersion(parserVersion, nameof(parserVersion));
        ValidateVersion(normalizationVersion, nameof(normalizationVersion));

        if (!rawPayload.HasStableIdentity)
        {
            parsedLyrics = null;
            acquisition = LyricAcquisitionKind.Unknown;
            return false;
        }

        var key = BuildKey(rawPayload.ProviderId, rawPayload.CandidateId);
        var version = Generation.Version;
        if (!_parsedStore.TryGet(key, out var envelope, out acquisition) || envelope is null)
        {
            parsedLyrics = null;
            return false;
        }

        var expectedHash = ComputePayloadHash(rawPayload);
        if (!HasMatchingIdentity(envelope, rawPayload) ||
            envelope.CacheVersion != ParsedCacheVersion ||
            string.IsNullOrWhiteSpace(envelope.RawPayloadHash) ||
            !IsUsable(envelope.Content))
        {
            Generation.Mutate(version, default, () => _parsedStore.Remove(key));
            parsedLyrics = null;
            acquisition = LyricAcquisitionKind.Unknown;
            return false;
        }

        if (!string.Equals(envelope.RawPayloadHash, expectedHash, StringComparison.Ordinal) ||
            !string.Equals(envelope.ParserId, parserId, StringComparison.Ordinal) ||
            !string.Equals(envelope.ParserVersion, parserVersion, StringComparison.Ordinal) ||
            !string.Equals(envelope.NormalizationVersion, normalizationVersion, StringComparison.Ordinal))
        {
            parsedLyrics = null;
            acquisition = LyricAcquisitionKind.Unknown;
            return false;
        }

        parsedLyrics = envelope.Content;
        return true;
    }

    public void StoreParsed(
        RawLyricPayload rawPayload,
        ParsedLyrics parsedLyrics,
        string parserId,
        string parserVersion,
        string normalizationVersion)
    {
        ArgumentNullException.ThrowIfNull(rawPayload);
        ArgumentNullException.ThrowIfNull(parsedLyrics);
        ValidateVersion(parserId, nameof(parserId));
        ValidateVersion(parserVersion, nameof(parserVersion));
        ValidateVersion(normalizationVersion, nameof(normalizationVersion));
        if (!rawPayload.HasStableIdentity || !IsUsable(parsedLyrics))
        {
            return;
        }

        var envelope = new ParsedLyricCacheEnvelope(
            ParsedCacheVersion,
            rawPayload.ProviderId.Value,
            rawPayload.CandidateId,
            ComputePayloadHash(rawPayload),
            parserId,
            parserVersion,
            normalizationVersion,
            parsedLyrics);
        _parsedStore.Store(BuildKey(rawPayload.ProviderId, rawPayload.CandidateId), envelope);
    }

    public static string ComputePayloadHash(RawLyricPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var canonical = string.Join('\u001f',
            ((int)payload.Format).ToString(System.Globalization.CultureInfo.InvariantCulture),
            payload.IsEncrypted ? "1" : "0",
            payload.IsPureMusic ? "1" : "0",
            Encode(payload.OriginalLyrics),
            Encode(payload.TranslationLyrics));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static bool IsValidRawEnvelope(
        RawLyricCacheEnvelope envelope,
        LyricProviderId providerId,
        string candidateId)
    {
        if (envelope.CacheVersion != RawCacheVersion ||
            !string.Equals(envelope.ProviderId, providerId.Value, StringComparison.Ordinal) ||
            !string.Equals(envelope.CandidateId, candidateId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(envelope.PayloadHash) ||
            (!envelope.IsPureMusic && string.IsNullOrWhiteSpace(envelope.OriginalLyrics)))
        {
            return false;
        }

        var payload = new RawLyricPayload(
            providerId,
            candidateId,
            envelope.Format,
            envelope.OriginalLyrics,
            envelope.TranslationLyrics,
            envelope.IsEncrypted,
            envelope.IsPureMusic,
            envelope.Diagnostics);
        return string.Equals(envelope.PayloadHash, ComputePayloadHash(payload), StringComparison.Ordinal);
    }

    private static bool HasMatchingIdentity(
        ParsedLyricCacheEnvelope envelope,
        RawLyricPayload payload) =>
        string.Equals(envelope.ProviderId, payload.ProviderId.Value, StringComparison.Ordinal) &&
        string.Equals(envelope.CandidateId, payload.CandidateId, StringComparison.Ordinal);

    private static bool IsUsable(ParsedLyrics? content) =>
        content is not null && (content.IsPureMusic || content.Lines.Count > 0);

    private static string BuildKey(LyricProviderId providerId, string candidateId)
    {
        if (string.IsNullOrWhiteSpace(candidateId))
        {
            throw new ArgumentException("Candidate ID cannot be empty.", nameof(candidateId));
        }

        return $"{providerId.Value}:{candidateId}";
    }

    private static string Encode(string? value) => value is null ? "-1:" : $"{value.Length}:{value}";

    private static void ValidateVersion(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Cache version identity cannot be empty.", parameterName);
        }
    }

    private static void DeleteLegacyCacheFiles()
    {
        var legacyPaths = new[]
        {
            Path.Combine(AppDataPaths.LyricCacheDirectory, "smtc-generic-lyrics.json"),
            Path.Combine(AppDataPaths.CacheDirectory, "unified-lyrics-v8.json"),
            Path.Combine(AppDataPaths.CacheDirectory, "unified-lyrics-v9.json"),
            Path.Combine(AppDataPaths.CacheDirectory, "unified-lyrics-v10.json")
        };
        foreach (var legacyPath in legacyPaths)
        {
            try
            {
                if (File.Exists(legacyPath))
                {
                    File.Delete(legacyPath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Failed to clear legacy lyric cache '{legacyPath}': {exception.Message}");
            }
        }
    }
}
