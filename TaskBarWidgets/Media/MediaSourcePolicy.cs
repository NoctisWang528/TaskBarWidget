using TaskbarLyrics.Core.Models;

namespace TaskbarLyrics.App;

internal sealed record MediaSessionCandidate(string Id, string Source, bool IsPlaying, int Priority);

internal static class MediaSourcePolicy
{
    // Route by both session identity and metadata. A custom display name
    // must never admit browser or Douyin media to a lyric lookup.
    internal static PlaybackSnapshot LyricsInput(PlaybackSnapshot snapshot) =>
        IsNonLyrics(snapshot) ? snapshot with { Track = null } : snapshot;

    internal static bool IsDouyin(string? source) =>
        string.Equals(source, "electron.app.douyin", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "Douyin", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "douyin.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "抖音", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDouyin(PlaybackSnapshot snapshot) =>
        IsDouyin(snapshot.SourceAppUserModelId) || IsDouyin(snapshot.Track?.SourceApp);

    internal static bool IsNonLyrics(string? source) => IsDouyin(source) ||
        string.Equals(source, "Browser", StringComparison.OrdinalIgnoreCase) ||
        IsBrowserSource(source ?? string.Empty);

    internal static bool IsNonLyrics(PlaybackSnapshot snapshot) =>
        IsNonLyrics(snapshot.SourceAppUserModelId) || IsNonLyrics(snapshot.Track?.SourceApp);

    internal static string NormalizeSource(string? sourceAppUserModelId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppUserModelId)) return string.Empty;
        if (AppleMusicSource.IsAppleMusic(sourceAppUserModelId)) return "AppleMusic";
        if (sourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase))
        {
            return "Spotify";
        }

        if (sourceAppUserModelId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) ||
            sourceAppUserModelId.Contains("netease", StringComparison.OrdinalIgnoreCase) ||
            sourceAppUserModelId.Contains("163music", StringComparison.OrdinalIgnoreCase) ||
            sourceAppUserModelId.Contains("music.163", StringComparison.OrdinalIgnoreCase) ||
            sourceAppUserModelId.Contains("wyy", StringComparison.OrdinalIgnoreCase))
        {
            return "Netease";
        }

        if (sourceAppUserModelId.Contains("qqmusic", StringComparison.OrdinalIgnoreCase))
        {
            return "QQMusic";
        }

        if (sourceAppUserModelId.Contains("kugou", StringComparison.OrdinalIgnoreCase))
        {
            return "Kugou";
        }

        if (IsDouyin(sourceAppUserModelId)) return "Douyin";
        if (IsBrowserSource(sourceAppUserModelId)) return "Browser";

        return sourceAppUserModelId;
    }

    internal static bool IsBlockedSystemSource(string sourceAppUserModelId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppUserModelId))
        {
            return false;
        }

        return sourceAppUserModelId.Contains("explorer", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("shellexperiencehost", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("searchhost", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("startmenuexperiencehost", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBrowserSource(string sourceAppUserModelId)
    {
        return sourceAppUserModelId.Contains("msedge", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("microsoftedge", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("firefox", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("opera", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("brave", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("arc", StringComparison.OrdinalIgnoreCase) ||
               sourceAppUserModelId.Contains("vivaldi", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? Select(IReadOnlyList<MediaSessionCandidate> candidates, string? manualId, string? currentId)
    {
        if (candidates.Any(candidate => candidate.Id == manualId)) return manualId;
        var ordered = candidates.OrderByDescending(candidate => candidate.IsPlaying)
            .ThenBy(IsNonLyrics)
            .ThenBy(candidate => candidate.Priority).ToArray();
        var best = ordered.FirstOrDefault();
        if (best is null) return null;
        var current = candidates.FirstOrDefault(candidate => candidate.Id == currentId);
        // A paused music player must not displace Douyin between videos or while paused.
        if (!best.IsPlaying && current is not null &&
            (IsDouyin(current.Id) || IsDouyin(current.Source))) return current.Id;
        // Keep the current playing music source while QQ and NetEase both remain active.
        if (current is { IsPlaying: true } && best.IsPlaying &&
            !IsNonLyrics(current) && !IsNonLyrics(best)) return current.Id;
        return best.Id;
    }

    private static bool IsNonLyrics(MediaSessionCandidate candidate) =>
        IsNonLyrics(candidate.Id) || IsNonLyrics(candidate.Source);
}
