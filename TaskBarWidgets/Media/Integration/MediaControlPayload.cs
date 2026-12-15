using System.Text;
using System.Text.Json.Serialization;

namespace TaskBarWidgets.Media.Integration;

// Both clients use the same control fields. Only card replies carry a revision,
// and only the settings client's flat reply carries its own window theme.
internal sealed record MediaControlPayload
{
    private readonly MediaControlState _state;

    internal MediaControlPayload(MediaControlState state, string cover, Func<MediaSourceChoice, string> icon)
    {
        _state = state;
        coverDataUrl = cover;
        sources = (state.Sources ?? []).Select(item => new Source(item.Id,
            MediaSourcePresentation.Label(item), icon(item) ?? "")).ToArray();
    }

    internal sealed record Source(string id, string label,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? iconDataUrl);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? revision { get; init; }
    public string title => _state.Title;
    public string artist => _state.Artist;
    public string source => _state.Source;
    public double positionSeconds => _state.PositionSeconds;
    public double durationSeconds => _state.DurationSeconds;
    public bool isPlaying => _state.IsPlaying;
    public bool canPrevious => _state.CanPrevious;
    public bool canNext => _state.CanNext;
    public bool canPlayPause => _state.CanPlayPause;
    public bool canSeek => _state.CanSeek;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? coverDataUrl { get; init; }
    public Source[] sources { get; init; }
    public string? selectedSourceId => _state.SelectedSourceId;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? toolWindowTheme { get; init; }

    // Count only the fields actually sent, without re-encoding the JSON envelope.
    internal (long Text, long Cover, long Icons) PayloadBytes()
    {
        static long Bytes(string? value) => value is null ? 0 : Encoding.UTF8.GetByteCount(value);
        var text = Bytes(title) + Bytes(artist) + Bytes(source);
        long icons = 0;
        foreach (var item in sources)
        {
            text += Bytes(item.label);
            icons += Bytes(item.iconDataUrl);
        }
        return (text, Bytes(coverDataUrl), icons);
    }
}
