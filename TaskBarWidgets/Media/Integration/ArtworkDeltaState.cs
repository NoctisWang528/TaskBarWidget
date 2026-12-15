namespace TaskBarWidgets.Media.Integration;

// Each client owns its sent artwork. Input frames are complete and can be
// reused, even when this connection omits an unchanged image.
internal sealed class ArtworkDeltaState
{
    private long _generation = -1;
    private long _revision = -1;
    private string? _cover;
    private Dictionary<string, string> _icons = new(StringComparer.Ordinal);

    internal MediaControlPayload Filter(MediaControlPayload media, long generation, bool requested)
    {
        var sameConnection = generation == _generation;
        // A queued card reply can predate a snapshot written just before it.
        // The client ignores that reply, so it must not advance our memory.
        if (media.revision < (sameConnection ? _revision : -1)) return media;

        var delta = sameConnection && requested;
        var cover = delta && media.coverDataUrl == _cover ? null : media.coverDataUrl;
        var sources = media.sources;
        // Rebuild from this frame only. A source that disappears and returns
        // must send its icon again, including an empty string to clear it.
        var icons = new Dictionary<string, string>(sources.Length, StringComparer.Ordinal);
        for (var i = 0; i < sources.Length; i++)
        {
            var item = sources[i];
            var icon = item.iconDataUrl ?? "";
            icons[item.id] = icon;
            if (!delta || !_icons.TryGetValue(item.id, out var known) || known != icon) continue;
            if (sources == media.sources) sources = (MediaControlPayload.Source[])sources.Clone();
            sources[i] = item with { iconDataUrl = null };
        }

        _generation = generation;
        _revision = media.revision ?? -1;
        _cover = media.coverDataUrl;
        _icons = icons;
        return cover == media.coverDataUrl && sources == media.sources
            ? media : media with { coverDataUrl = cover, sources = sources };
    }
}
