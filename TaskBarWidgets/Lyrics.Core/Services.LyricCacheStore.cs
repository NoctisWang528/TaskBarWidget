using System.Collections.Concurrent;
using System.Text.Json;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Services;

// External stores can keep implementing just the public cache contracts.
internal interface IVersionedLyricCache
{
    LyricCacheGeneration Generation { get; }
}

// Each live cache shares its generation with all its coordinators. The check
// and the write must hold the same gate as clearing, even on partial failure.
internal sealed class LyricCacheGeneration
{
    private long _version;

    public object Gate { get; } = new();
    public long Version => Volatile.Read(ref _version);

    public void Clear(Action clear)
    {
        lock (Gate)
        {
            try
            {
                clear();
            }
            finally
            {
                Interlocked.Increment(ref _version);
            }
        }
    }

    public void Mutate(long version, CancellationToken cancellationToken, Action mutation)
    {
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (version == _version)
            {
                mutation();
            }
        }
    }
}

public interface ILyricCacheStore<TPayload>
    where TPayload : class
{
    bool TryGet(string key, out TPayload? payload, out LyricAcquisitionKind acquisition);
    void Store(string key, TPayload payload);
    void Remove(string key);
    void Clear();
}

public sealed class JsonLyricCacheStore<TPayload> : ILyricCacheStore<TPayload>
    where TPayload : class
{
    private static readonly JsonSerializerOptions SerializerOptions = new();

    private readonly string _filePath;
    private readonly ConcurrentDictionary<string, TPayload> _memory = new(StringComparer.OrdinalIgnoreCase);
    // Hits stay lock-free. All mutations, including a cache promotion on a
    // disk hit, follow the same order in the memory and file-backed maps.
    private readonly object _diskGate;
    private Dictionary<string, TPayload>? _disk;

    public JsonLyricCacheStore(string filePath)
        : this(filePath, new object())
    {
    }

    internal JsonLyricCacheStore(string filePath, object diskGate)
    {
        _filePath = filePath;
        _diskGate = diskGate;
    }

    public bool TryGet(string key, out TPayload? payload, out LyricAcquisitionKind acquisition)
    {
        if (_memory.TryGetValue(key, out var cached))
        {
            payload = cached;
            acquisition = LyricAcquisitionKind.MemoryCache;
            return true;
        }

        lock (_diskGate)
        {
            EnsureDiskLoaded();
            if (_disk!.TryGetValue(key, out cached))
            {
                _memory[key] = cached;
                payload = cached;
                acquisition = LyricAcquisitionKind.DiskCache;
                return true;
            }
        }

        payload = null;
        acquisition = LyricAcquisitionKind.Unknown;
        return false;
    }

    public void Store(string key, TPayload payload)
    {
        lock (_diskGate)
        {
            _memory[key] = payload;
            EnsureDiskLoaded();
            _disk![key] = payload;
            SaveDisk();
        }
    }

    public void Remove(string key)
    {
        lock (_diskGate)
        {
            _memory.TryRemove(key, out _);
            EnsureDiskLoaded();
            if (_disk!.Remove(key))
            {
                SaveDisk();
            }
        }
    }

    public void Clear()
    {
        lock (_diskGate)
        {
            _memory.Clear();
            _disk = new Dictionary<string, TPayload>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Failed to clear lyric cache '{_filePath}': {exception.Message}");
            }
        }
    }

    internal void ResetMemory()
    {
        lock (_diskGate)
        {
            _memory.Clear();
            _disk = null;
        }
    }

    private void EnsureDiskLoaded()
    {
        if (_disk is not null)
        {
            return;
        }

        try
        {
            var loaded = File.Exists(_filePath)
                ? JsonSerializer.Deserialize<Dictionary<string, TPayload>>(File.ReadAllText(_filePath), SerializerOptions)
                : null;
            _disk = new Dictionary<string, TPayload>(StringComparer.OrdinalIgnoreCase);
            if (loaded is not null)
            {
                foreach (var (key, value) in loaded)
                {
                    _disk[key] = value;
                }
            }
        }
        catch (Exception exception) when (IsCacheAccessFailure(exception))
        {
            Log.Warn($"Failed to read lyric cache '{_filePath}': {exception.Message}");
            _disk = new Dictionary<string, TPayload>(StringComparer.OrdinalIgnoreCase);
            DeleteUnreadableCacheFile();
        }
    }

    private void SaveDisk()
    {
        string? temporaryPath = null;
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            temporaryPath = _filePath + $".{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, _disk, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _filePath, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception exception) when (IsCacheAccessFailure(exception))
        {
            Log.Warn($"Failed to save lyric cache '{_filePath}': {exception.Message}");
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"Failed to remove lyric cache temp file '{temporaryPath}': {exception.Message}");
                }
            }
        }
    }

    private void DeleteUnreadableCacheFile()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Failed to remove unreadable lyric cache '{_filePath}': {exception.Message}");
        }
    }

    private static bool IsCacheAccessFailure(Exception exception)
    {
        return exception is IOException or
            UnauthorizedAccessException or
            JsonException or
            NotSupportedException or
            InvalidOperationException;
    }
}
