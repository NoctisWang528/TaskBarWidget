using TaskBarWidgets.Contracts;

namespace TaskbarLyrics.App;

// One immutable settings snapshot per selection. SMTC owns session I/O and
// invalidation, not the classification or priority of an application ID.
internal sealed class PlayerRecognition
{
    private readonly HashSet<string> _enabled;
    private readonly HashSet<string> _custom;

    internal PlayerRecognition(IReadOnlyList<string>? order, IReadOnlyCollection<string>? enabledSources,
        IReadOnlyCollection<string>? customSources)
    {
        _enabled = new(enabledSources ?? BuiltInPlayers.AppIds, StringComparer.OrdinalIgnoreCase);
        _custom = new(customSources ?? [], StringComparer.OrdinalIgnoreCase);
        // Requested aliases have priority, followed by enabled built-ins and
        // then the remaining enabled sources in their original order.
        Order = Array.AsReadOnly((order ?? []).Select(NormalizeRecognitionSource)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Concat(BuiltInPlayers.Ids).Where(_enabled.Contains)
            .Concat(_enabled).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    internal IReadOnlyList<string> Order { get; }

    internal int Priority(string source)
    {
        for (var i = 0; i < Order.Count; i++)
            if (string.Equals(Order[i], source, StringComparison.OrdinalIgnoreCase)) return i;
        return int.MaxValue;
    }

    internal string Resolve(string? id) =>
        id is not null && _custom.Contains(id) ? id : MediaSourcePolicy.NormalizeSource(id);

    internal bool TryResolveSession(string? id, out string source)
    {
        source = string.Empty;
        if (string.IsNullOrWhiteSpace(id) || MediaSourcePolicy.IsBlockedSystemSource(id)) return false;
        source = Resolve(id);
        // NormalizeSource already classifies browser IDs as the Browser category.
        var configurable = _custom.Contains(id) || BuiltInPlayers.Ids.Contains(source, StringComparer.OrdinalIgnoreCase);
        return !configurable || _enabled.Contains(source);
    }

    // A generic session can normalize to the ID of a disabled custom source.
    // Keep the session selectable, but retain process fallback for its metadata.
    internal bool CanUseForMetadata(string source) =>
        TryResolveSession(source, out var normalized) && (!_custom.Contains(normalized) || _enabled.Contains(normalized));

    // Older saved orders accept different aliases and precedence than live IDs.
    private static string NormalizeRecognitionSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        if (AppleMusicSource.IsAppleMusic(source)) return "AppleMusic";
        if (source.Contains("qqmusic", StringComparison.OrdinalIgnoreCase))
        {
            return "QQMusic";
        }

        if (source.Contains("netease", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
        {
            return "Netease";
        }

        if (source.Contains("spotify", StringComparison.OrdinalIgnoreCase))
        {
            return "Spotify";
        }

        if (source.Contains("kugou", StringComparison.OrdinalIgnoreCase))
        {
            return "Kugou";
        }

        return source.Trim();
    }
}
