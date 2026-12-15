using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.App;

internal sealed class LocalMediaCoverProvider : IDisposable
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly string[] CommonCoverNames = ["cover", "folder", "front", "album"];

    private static readonly Regex TrackNumberPrefixRegex = new(
        @"^\s*(?:\(?\d{1,3}\)?\s*[-._ ]*)+",
        RegexOptions.Compiled);

    private static readonly Regex BracketArtistFileRegex = new(
        @"^\s*\[(?<artist>[^\]]+)\]\s*(?<title>.+)$",
        RegexOptions.Compiled);

    private const int ReadBlockSize = 64 * 1024;
    private const int EmbeddedMatchLimit = 10 * 1024 * 1024;
    private const int CacheEntryLimit = 8;
    private const int CacheLifetimeMs = 60_000;
    private const int CacheByteLimit = 1024 * 1024;

    private readonly List<string> _rootFolders;
    private readonly object _indexLock = new();
    private readonly List<CachedCover> _coverCache = [];
    private LocalMediaEntry[] _index = [];
    private readonly ILocalMediaIndex _mediaIndex;
    private int _sharedIndexVersion = -1;
    private int _isDisposed;

    static LocalMediaCoverProvider()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public LocalMediaCoverProvider(IEnumerable<string>? rootFolders)
    {
        _rootFolders = (rootFolders ?? Enumerable.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _mediaIndex = LocalMediaIndexRegistry.Acquire(_rootFolders);
    }

    public byte[]? TryGetCover(TrackInfo? track, CancellationToken cancellationToken = default)
    {
        if (IsStopped(cancellationToken) ||
            track is null ||
            _rootFolders.Count == 0 ||
            string.IsNullOrWhiteSpace(track.Title) ||
            string.Equals(track.Title, "Unknown Title", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var index = SnapshotIndex(cancellationToken);
        var entry = FindBestMatch(track, index, cancellationToken);
        if (entry is null || IsStopped(cancellationToken))
        {
            return null;
        }

        // A newly added, higher-priority sidecar must also supersede a cached miss.
        var sidecar = FindSidecar(entry.Path, cancellationToken);
        if (sidecar is not null)
        {
            try
            {
                return ReadCover(sidecar, true, index, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // As before, an unreadable sidecar falls back to the embedded cover.
            }
        }

        try
        {
            return ReadCover(entry.Path, false, index, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsStopped(CancellationToken token) =>
        token.IsCancellationRequested || Volatile.Read(ref _isDisposed) != 0;

    private LocalMediaEntry[] SnapshotIndex(CancellationToken token)
    {
        var snapshot = _mediaIndex.GetSnapshot();
        lock (_indexLock)
        {
            if (IsStopped(token))
            {
                return [];
            }

            if (snapshot.Version > _sharedIndexVersion)
            {
                var entries = new List<LocalMediaEntry>();
                foreach (var file in snapshot.Files)
                {
                    if (IsStopped(token))
                    {
                        return [];
                    }

                    if (file.Kind == LocalMediaFileKind.Audio)
                    {
                        entries.Add(CreateEntry(file.Path));
                    }
                }

                _index = entries.ToArray();
                _sharedIndexVersion = snapshot.Version;
                _coverCache.Clear();
            }

            return _index;
        }
    }

    private static LocalMediaEntry CreateEntry(string path)
    {
        var stem = TrackNumberPrefixRegex.Replace(Path.GetFileNameWithoutExtension(path), string.Empty).Trim();
        var (fileArtist, fileTitle) = SplitArtistTitle(stem);
        return new LocalMediaEntry(path, stem, fileArtist, fileTitle);
    }

    private LocalMediaEntry? FindBestMatch(
        TrackInfo track, IReadOnlyList<LocalMediaEntry> entries, CancellationToken token)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        LocalMediaEntry? bestEntry = null;
        var bestScore = 0;
        foreach (var entry in entries)
        {
            if (IsStopped(token) || stopwatch.ElapsedMilliseconds > 80)
            {
                break;
            }

            var score = ScoreEntry(track, entry);
            if (score < 70)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestEntry = entry;
            }
        }

        return bestEntry;
    }

    private static int ScoreEntry(TrackInfo track, LocalMediaEntry entry)
    {
        var score = LyricMatcher.Score(track, entry.Title, entry.Artist);
        if (score >= 70)
        {
            return score;
        }

        var normalizedStem = LyricMatcher.NormalizeForSearch(entry.Stem);
        var normalizedTitle = LyricMatcher.NormalizeForSearch(track.Title);
        if (!string.IsNullOrWhiteSpace(normalizedTitle) &&
            (normalizedStem.Contains(normalizedTitle, StringComparison.Ordinal) ||
             normalizedTitle.Contains(normalizedStem, StringComparison.Ordinal)))
        {
            return Math.Max(score, 88);
        }

        return score;
    }

    private string? FindSidecar(string audioPath, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(audioPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(audioPath);
        foreach (var name in CommonCoverNames.Prepend(stem))
        {
            foreach (var extension in ImageExtensions)
            {
                if (IsStopped(token))
                {
                    return null;
                }

                var imagePath = Path.Combine(directory, name + extension);
                if (File.Exists(imagePath))
                {
                    return imagePath;
                }
            }
        }

        return null;
    }

    private byte[]? ReadCover(string path, bool sidecar, LocalMediaEntry[] index, CancellationToken token)
    {
        if (IsStopped(token))
        {
            return null;
        }

        var file = new FileInfo(path);
        var length = file.Length;
        var modified = file.LastWriteTimeUtc;
        lock (_indexLock)
        {
            if (IsStopped(token))
            {
                return null;
            }

            var hit = _coverCache.FindIndex(item => StringComparer.OrdinalIgnoreCase.Equals(item.Path, file.FullName));
            if (hit >= 0)
            {
                var cached = _coverCache[hit];
                _coverCache.RemoveAt(hit);
                if (cached.Length == length && cached.Modified == modified &&
                    Environment.TickCount64 - cached.Created < CacheLifetimeMs)
                {
                    _coverCache.Add(cached);
                    return cached.Bytes;
                }
            }
        }

        using var stream = file.OpenRead();
        var streamLength = stream.Length;
        // An oversized sidecar still wins selection. The card already rejects it.
        if (sidecar && streamLength > CoverVisualTransitionState.MaximumImageBytes)
        {
            return null;
        }

        var cover = sidecar
            ? ReadBytes(stream, (int)streamLength, token)
            : ReadEmbeddedCover(stream, token);

        lock (_indexLock)
        {
            if (IsStopped(token))
            {
                return null;
            }

            if (ReferenceEquals(index, _index) && streamLength == length)
            {
                // Oldest first. Count misses too, and never retain a large one-off image.
                _coverCache.RemoveAll(item => StringComparer.OrdinalIgnoreCase.Equals(item.Path, file.FullName));
                _coverCache.Add(new CachedCover(file.FullName, length, modified, Environment.TickCount64, cover));
                while (_coverCache.Count > CacheEntryLimit ||
                       _coverCache.Sum(item => item.Bytes?.Length ?? 0) > CacheByteLimit)
                {
                    _coverCache.RemoveAt(0);
                }
            }
        }

        return cover;
    }

    internal byte[]? ReadEmbeddedCover(Stream stream, CancellationToken token)
    {
        // Scan both formats together, retaining offsets only. JPEG has priority even
        // when a complete PNG appears earlier. Tags may be at the end of the file.
        var jpeg = new ImageMatch([0xFF, 0xD8, 0xFF], [0xFF, 0xD9]);
        var png = new ImageMatch(
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
            [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82]);
        const int overlap = 7; // Longest marker minus one.
        var buffer = new byte[ReadBlockSize + overlap];
        var carry = 0;
        var offset = stream.Position;
        var limit = stream.Length;
        while (offset < limit && !IsStopped(token))
        {
            var count = stream.Read(buffer, carry, (int)Math.Min(ReadBlockSize, limit - offset));
            if (count == 0)
            {
                throw new EndOfStreamException();
            }

            var window = buffer.AsSpan(0, carry + count);
            jpeg.Scan(window, offset - carry);
            if (jpeg.Length > 0)
            {
                break;
            }

            png.Scan(window, offset - carry);
            if (jpeg.Finished && png.Finished)
            {
                break;
            }

            carry = Math.Min(overlap, window.Length);
            window[^carry..].CopyTo(buffer);
            offset += count;
        }

        var match = jpeg.Length > 0 ? jpeg : png;
        // Apply the frame limit after selection. An oversized but valid JPEG still
        // takes priority over PNG, just as it did when the frame filtered it.
        if (match.Length is 0 or > CoverVisualTransitionState.MaximumImageBytes || IsStopped(token))
        {
            return null;
        }

        stream.Position = match.Start;
        return ReadBytes(stream, match.Length, token);
    }

    private byte[]? ReadBytes(Stream stream, int length, CancellationToken token)
    {
        if (IsStopped(token))
        {
            return null;
        }

        var bytes = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            if (IsStopped(token))
            {
                return null;
            }

            var count = stream.Read(bytes, offset, Math.Min(ReadBlockSize, length - offset));
            if (count == 0)
            {
                throw new EndOfStreamException();
            }

            offset += count;
        }

        return IsStopped(token) ? null : bytes;
    }

    private sealed class ImageMatch(byte[] signature, byte[] endMarker)
    {
        public long Start { get; private set; } = -1;
        public int Length { get; private set; }
        public bool Finished { get; private set; }

        public void Scan(ReadOnlySpan<byte> window, long offset)
        {
            if (Finished)
            {
                return;
            }

            // Preserve the original first-signature, first-terminator semantics.
            if (Start < 0)
            {
                var index = window.IndexOf(signature);
                if (index < 0)
                {
                    return;
                }

                Start = offset + index;
            }

            var from = (int)Math.Max(0, Start + signature.Length - offset);
            var end = window[from..].IndexOf(endMarker);
            if (end >= 0)
            {
                var length = offset + from + end + endMarker.Length - Start;
                if (length is > 128 and < EmbeddedMatchLimit)
                {
                    Length = (int)length;
                }

                Finished = true;
            }
            else if (offset + window.Length - Start >= EmbeddedMatchLimit)
            {
                Finished = true;
            }
        }
    }

    private static (string Artist, string Title) SplitArtistTitle(string stem)
    {
        var bracketArtist = BracketArtistFileRegex.Match(stem);
        if (bracketArtist.Success)
        {
            return (
                bracketArtist.Groups["artist"].Value.Trim(),
                bracketArtist.Groups["title"].Value.Trim());
        }

        var separators = new[] { " - ", " – ", " — ", " _ " };
        foreach (var separator in separators)
        {
            var index = stem.IndexOf(separator, StringComparison.Ordinal);
            if (index <= 0 || index + separator.Length >= stem.Length)
            {
                continue;
            }

            return (stem[..index].Trim(), stem[(index + separator.Length)..].Trim());
        }

        return (string.Empty, stem);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _mediaIndex.Dispose();
        lock (_indexLock)
        {
            _index = [];
            _coverCache.Clear();
        }
    }

    private sealed record CachedCover(string Path, long Length, DateTime Modified, long Created, byte[]? Bytes);
    private sealed record LocalMediaEntry(string Path, string Stem, string Artist, string Title);
}
