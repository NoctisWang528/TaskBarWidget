using Microsoft.EntityFrameworkCore;
using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Database;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.Core.Services;

public sealed class SongSearchMapResolver : ILyricMappingResolver
{
    private volatile bool _schemaReady;

    // Microsoft.Data.Sqlite executes commands synchronously. The cold model
    // build and first query must not stall the playback dispatcher.
    public ValueTask<LyricMapping> ResolveAsync(TrackInfo track, CancellationToken cancellationToken) =>
        new(Task.Run(() => Read(track, cancellationToken), cancellationToken));

    public LyricMapping Resolve(TrackInfo track) => Read(track, CancellationToken.None);

    private LyricMapping Read(TrackInfo track, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_schemaReady && !LyricDatabase.HasMappings())
                return LyricMapping.Unchanged(track);
            return QueryMappings(track, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.Error($"查询 SQLite 映射库失败: {exception.Message}");
            return LyricMapping.Unchanged(track);
        }
    }

    private LyricMapping QueryMappings(TrackInfo track, CancellationToken cancellationToken)
    {
        using var db = new SongSearchMapDbContext();
        if (!_schemaReady)
        {
            db.EnsureSchema(cancellationToken);
            _schemaReady = true;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = db.SongSearchMaps.AsNoTracking().Where(candidate =>
            candidate.OriginalTitle == track.Title &&
            candidate.OriginalArtist == track.Artist).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var map = SelectBestMapping(candidates, track.Album);
        if (map is null)
        {
            return LyricMapping.Unchanged(track);
        }
        Log.Info($"SQLite 别名映射命中: {track.Title} - {track.Artist}");
        return new LyricMapping(
            string.IsNullOrWhiteSpace(map.MappedTitle) ? track.Title : map.MappedTitle,
            string.IsNullOrWhiteSpace(map.MappedArtist) ? track.Artist : map.MappedArtist,
            map.PreferredProvider,
            map.IsMarkedAsPureMusic,
            string.IsNullOrWhiteSpace(map.MappedAlbum) ? track.Album : map.MappedAlbum);
    }

    internal static SongSearchMap? SelectBestMapping(
        IEnumerable<SongSearchMap> candidates,
        string album)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var matches = candidates as SongSearchMap[] ?? candidates.ToArray();
        var exact = matches.FirstOrDefault(candidate => candidate.OriginalAlbum == album);
        if (exact is not null)
        {
            return exact;
        }

        var legacy = matches.FirstOrDefault(candidate => string.IsNullOrWhiteSpace(candidate.OriginalAlbum));
        if (legacy is not null)
        {
            return legacy;
        }

        return matches.Length == 1 ? matches[0] : null;
    }
}
