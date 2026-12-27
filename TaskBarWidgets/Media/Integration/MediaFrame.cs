using System.Buffers;
using System.Text.Json;
using TaskbarLyrics.App;

namespace TaskBarWidgets.Media.Integration;

internal static class MediaProtocol
{
    internal const int Version = 1;
    internal const int RenderVersion = 2;

    internal static object Initialize(object quickCards) => new
    {
        version = Version,
        type = "initialize",
        renderVersion = RenderVersion,
        quickCards
    };
}

internal sealed record MediaLyricsFrame(
    string current,
    string next,
    double progress,
    int currentLineIndex,
    string trackId,
    bool isPureMusic,
    bool isPlaying,
    string currentTranslation,
    string nextTranslation,
    bool translationMode,
    bool animateTransition,
    double? wordScanProgress,
    string scene);

internal sealed record MediaStyleFrame(
    string fontFamily,
    double layoutScalePercent,
    double fontSize,
    bool showCover,
    string coverPosition,
    bool enableControlPanel,
    double coverSize,
    double coverGap,
    double coverCornerRadius,
    double viewportDescenderBuffer,
    double layoutHorizontalPadding,
    double lyricsPaneTopPadding,
    double lyricsPaneRightPadding,
    double lyricsPaneLeftPadding,
    double primaryOffsetY,
    double secondaryOffsetY,
    double lineTextBottomPadding,
    double surfaceRadius,
    double layerTransitionOffset,
    double coverFallbackFontSize,
    double spectrumWidth,
    double spectrumHeight,
    double spectrumGap,
    double spectrumBarWidth,
    double spectrumBarHeight,
    double spectrumLowHeight,
    double spectrumHighHeight,
    double spectrumMiddleHeight,
    string fontWeight,
    string primaryColor,
    string secondaryColor,
    string translationColor,
    string wordScanOverlayColor,
    string surfaceColor,
    string surfaceShadow,
    string textShadow,
    string textAlignment);

internal sealed record MediaCoverFrame(
    string dataUri,
    string fallbackText,
    string fallbackColor,
    string fallbackIconDataUri,
    string trackId);

internal sealed record MediaBrowserFrame(
    bool active,
    string title,
    string artist,
    string source,
    bool isPlaying,
    bool canPrevious,
    bool canNext,
    bool canPlayPause);

internal sealed record MediaSpectrumTuningFrame(
    double rise,
    double fall,
    double minHeight,
    double heightRange,
    double opacity,
    int barCount);

internal sealed record MediaFrame(
    int version,
    string type,
    int renderVersion,
    long revision,
    string sourceId,
    bool isPlaying,
    bool hasMedia,
    bool isBrowser,
    string trackId,
    MediaLyricsFrame lyrics,
    MediaStyleFrame? style,
    MediaCoverFrame? cover,
    MediaBrowserFrame browser,
    MediaSpectrumTuningFrame spectrumTuning,
    float[] spectrum)
{
    // null means "reuse the value already applied on this connection". A clear
    // remains an empty cover object so it can never be mistaken for reuse.
    internal MediaFrame WithConnectionDelta(MediaStyleFrame? style, MediaCoverFrame? cover) =>
        this with { style = style, cover = cover };

    internal bool SemanticEquals(in MediaPresentationInput input) =>
        version == MediaProtocol.Version &&
        type == "frame" &&
        renderVersion == MediaProtocol.RenderVersion &&
        string.Equals(sourceId, input.Snapshot.SourceAppUserModelId, StringComparison.Ordinal) &&
        isPlaying == input.Snapshot.IsPlaying &&
        hasMedia == (input.Snapshot.Track is not null) &&
        isBrowser == input.IsBrowser &&
        string.Equals(trackId, input.TrackId, StringComparison.Ordinal) &&
        style == input.Style &&
        cover == input.Cover &&
        browser == input.Browser &&
        spectrumTuning == input.SpectrumTuning;
}

internal sealed record CardFrame(
    int renderVersion,
    long revision,
    string trackId,
    bool available,
    bool isPlaying,
    MediaLyricsFrame lyrics,
    MediaStyleFrame style,
    JsonElement nativeAppearance)
{
    internal bool StateEquals(in MediaPresentationInput input, bool cardAvailable, MediaLyricsFrame cardLyrics) =>
        renderVersion == MediaProtocol.RenderVersion &&
        string.Equals(trackId, input.TrackId, StringComparison.Ordinal) &&
        available == cardAvailable &&
        isPlaying == input.Snapshot.IsPlaying &&
        lyrics == cardLyrics &&
        style == input.Style &&
        NativeAppearanceJson.Equivalent(nativeAppearance, NativeAppearanceJson.AsObject(input.NativeAppearance));
}

internal static class NativeAppearanceJson
{
    [ThreadStatic] private static ArrayBufferWriter<byte>? _buffer;
    [ThreadStatic] private static Utf8JsonWriter? _writer;

    internal static JsonElement Empty { get; } = CreateEmpty();

    // Borrow only for synchronous comparison. Retained frames always own a clone.
    internal static JsonElement AsObject(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object ? value : Empty;

    internal static JsonElement Normalize(JsonElement value) => AsObject(value).Clone();

    internal static bool Equivalent(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != JsonValueKind.Object || right.ValueKind != JsonValueKind.Object)
        {
            return left.ValueKind == right.ValueKind && left.GetRawText() == right.GetRawText();
        }

        if (!left.EnumerateObject().MoveNext() && !right.EnumerateObject().MoveNext()) return true;

        // Keep WriteTo's escape normalization, property order and exact number tokens.
        // Flush before resetting so both documents occupy adjacent spans in one buffer.
        var buffer = _buffer ??= new ArrayBufferWriter<byte>(1024);
        var writer = _writer ??= new Utf8JsonWriter(buffer);
        try
        {
            left.WriteTo(writer);
            writer.Flush();
            var split = buffer.WrittenCount;
            writer.Reset();
            right.WriteTo(writer);
            writer.Flush();
            var bytes = buffer.WrittenSpan;
            return bytes[..split].SequenceEqual(bytes[split..]);
        }
        finally
        {
            writer.Reset();
            buffer.Clear();
            // An unusually large settings payload must not set the steady-state size.
            if (buffer.Capacity > 8192)
            {
                _writer = null;
                _buffer = null;
            }
        }
    }

    private static JsonElement CreateEmpty()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}

internal sealed class MediaFrameFilter
{
    private MediaStyleFrame? _lastStyle;
    private MediaCoverFrame _lastCover = NativeMediaPayloadFactory.EmptyCover();
    private bool _hasCover;

    internal object Filter(object value)
    {
        if (value is not MediaFrame frame) return value;

        var fullSnapshot = !_hasCover;
        var styleChanged = fullSnapshot ||
            (frame.style is not null && frame.style != _lastStyle);
        var coverChanged = fullSnapshot ||
            frame.cover is not null && frame.cover != _lastCover;
        if (styleChanged) _lastStyle = frame.style;
        if (coverChanged && frame.cover is not null)
        {
            _lastCover = frame.cover;
            _hasCover = true;
        }

        // The queue retains complete frames. Only an established connection may
        // reuse its last style/cover values.
        return frame.WithConnectionDelta(
            styleChanged ? frame.style : null,
            coverChanged ? frame.cover! : null);
    }
}

internal sealed class LatestDisplayQueue
{
    private readonly object _gate = new();
    private object? _latest;
    private long _published;

    internal long PublishedCount => Interlocked.Read(ref _published);

    internal void Publish(object value)
    {
        lock (_gate) _latest = value;
        Interlocked.Increment(ref _published);
    }

    internal bool TryTake(out object? value)
    {
        lock (_gate)
        {
            value = _latest;
            _latest = null;
            return value is not null;
        }
    }

    internal void Clear()
    {
        lock (_gate) _latest = null;
    }
}
