namespace TaskbarLyrics.App;

// Only services that capture part of a settings snapshot need a rebuild.
// Presentation and player recognition use the new snapshot on every apply.
internal readonly record struct AppSettingsChangeSet(bool LocalMediaLibraryChanged, bool LyricSyncServiceChanged)
{
    internal static AppSettingsChangeSet Create(AppSettings current, AppSettings next)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);

        var libraryChanged = current.EnableLocalLyrics != next.EnableLocalLyrics ||
            !SameFolders(current.LocalMusicFolders, next.LocalMusicFolders);
        return new(libraryChanged, libraryChanged || !SamePlayers(current.PlayerSources, next.PlayerSources));
    }

    private static bool SameFolders(List<string>? current, List<string>? next) =>
        ReferenceEquals(current, next) ||
        current is not null && next is not null && current.SequenceEqual(next, StringComparer.OrdinalIgnoreCase);

    private static bool SamePlayers(Dictionary<string, PlayerSourceSettings>? current,
        Dictionary<string, PlayerSourceSettings>? next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current is null || next is null || current.Count != next.Count) return false;

        foreach (var (source, before) in current)
        {
            if (!next.TryGetValue(source, out var after) ||
                before?.LyricOffsetMilliseconds != after?.LyricOffsetMilliseconds ||
                !SameProviders(before?.LyricProviders, after?.LyricProviders)) return false;
        }
        return true;
    }

    private static bool SameProviders(List<LyricProviderPreference>? current, List<LyricProviderPreference>? next)
    {
        // Normal snapshots already own equivalent lists. Only different raw
        // values need the legacy fallback for missing or invalid preferences.
        if (ReferenceEquals(current, next) ||
            current is not null && next is not null && current.SequenceEqual(next)) return true;
        return PlayerSourceSettings.NormalizeLyricProviders(current)
            .SequenceEqual(PlayerSourceSettings.NormalizeLyricProviders(next));
    }
}
