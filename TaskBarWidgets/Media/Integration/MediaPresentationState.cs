using System.Text.Json;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;

namespace TaskBarWidgets.Media.Integration;

internal readonly record struct MediaPresentationInput(
    PlaybackSnapshot Snapshot,
    bool IsBrowser,
    string TrackId,
    MediaLyricsFrame Lyrics,
    LyricsPresentationScene CardScene,
    MediaStyleFrame Style,
    MediaCoverFrame Cover,
    MediaBrowserFrame Browser,
    MediaSpectrumTuningFrame SpectrumTuning,
    IReadOnlyList<float> Spectrum,
    JsonElement NativeAppearance);

internal readonly record struct MediaPresentationUpdate(
    MediaFrame Frame,
    CardFrame Card,
    bool MediaFrameChanged,
    bool CardFrameChanged,
    bool SemanticFrameChanged);

internal sealed class MediaPresentationState
{
    private MediaFrame? _frame;
    private CardFrame? _card;

    internal MediaFrame? CurrentFrame => _frame;
    internal CardFrame? CurrentCard => _card;

    internal MediaPresentationUpdate Apply(MediaPresentationInput input)
    {
        var semanticFrameChanged = _frame is null || !_frame.SemanticEquals(input);
        var lyricsChanged = _frame is null || _frame.lyrics != input.Lyrics;
        var mediaChanged = semanticFrameChanged || lyricsChanged ||
            !SpectrumEquals(_frame!.spectrum, input.Spectrum, clamp: false);
        if (mediaChanged)
        {
            // Every published frame owns its bars, including lyric-only updates.
            _frame = new MediaFrame(
                version: MediaProtocol.Version,
                type: "frame",
                renderVersion: MediaProtocol.RenderVersion,
                revision: (_frame?.revision ?? -1) + 1,
                sourceId: input.Snapshot.SourceAppUserModelId,
                isPlaying: input.Snapshot.IsPlaying,
                hasMedia: input.Snapshot.Track is not null,
                isBrowser: input.IsBrowser,
                trackId: input.TrackId,
                lyrics: input.Lyrics,
                style: input.Style,
                cover: input.Cover,
                browser: input.Browser,
                spectrumTuning: input.SpectrumTuning,
                spectrum: input.Spectrum.ToArray());
        }

        var available = !input.IsBrowser &&
            input.Lyrics.currentLineIndex >= 0 &&
            !input.Lyrics.isPureMusic;
        var cardScene = input.CardScene.ToWireValue();
        var cardLyrics = input.Lyrics;
        if (cardLyrics.scene != cardScene)
        {
            cardLyrics = !lyricsChanged && _card is not null && _card.lyrics.scene == cardScene
                ? _card.lyrics
                : LyricsPresentationCalculator.ForCard(input.Lyrics, input.CardScene);
        }
        var cardChanged = _card is null || !_card.StateEquals(input, available, cardLyrics);
        if (cardChanged)
        {
            _card = new CardFrame(
                renderVersion: MediaProtocol.RenderVersion,
                revision: (_card?.revision ?? -1) + 1,
                trackId: input.TrackId,
                available: available,
                isPlaying: input.Snapshot.IsPlaying,
                lyrics: cardLyrics,
                style: input.Style,
                nativeAppearance: NativeAppearanceJson.Normalize(input.NativeAppearance));
        }

        return new MediaPresentationUpdate(
            _frame!,
            _card!,
            mediaChanged,
            cardChanged,
            semanticFrameChanged);
    }

    internal MediaFrame? UpdateSpectrum(IReadOnlyList<float> bars)
    {
        if (_frame is null || SpectrumEquals(_frame.spectrum, bars, clamp: true)) return null;

        var normalized = bars.Count == 0 ? Array.Empty<float>() : new float[bars.Count];
        for (var i = 0; i < normalized.Length; i++)
        {
            normalized[i] = Math.Clamp(bars[i], 0f, 1f);
        }
        _frame = _frame with { revision = _frame.revision + 1, spectrum = normalized };
        return _frame;
    }

    private static bool SpectrumEquals(float[] previous, IReadOnlyList<float> bars, bool clamp)
    {
        if (previous.Length != bars.Count) return false;
        if (!clamp && bars is float[] array) return previous.AsSpan().SequenceEqual(array);

        for (var i = 0; i < previous.Length; i++)
        {
            var value = bars[i];
            if (!previous[i].Equals(clamp ? Math.Clamp(value, 0f, 1f) : value)) return false;
        }
        return true;
    }
}

internal static class MediaPublicationPolicy
{
    internal static bool PublishFrame(
        MediaPresentationUpdate update,
        bool taskbarVisible,
        Action<object>? publish)
    {
        if (!update.MediaFrameChanged ||
            (!taskbarVisible && !update.SemanticFrameChanged))
        {
            return false;
        }
        publish?.Invoke(update.Frame);
        return publish is not null;
    }

    internal static bool PublishCard(
        MediaPresentationUpdate update,
        bool cardVisible,
        Action<object>? publish)
    {
        if (!update.CardFrameChanged || !cardVisible) return false;
        publish?.Invoke(update.Card);
        return publish is not null;
    }

    internal static bool PublishSpectrumFrame(
        MediaFrame? frame,
        bool taskbarVisible,
        Action<object>? publish)
    {
        if (frame is null || !taskbarVisible) return false;
        publish?.Invoke(frame);
        return publish is not null;
    }

    internal static bool PublishFrameOnReveal(
        MediaFrame? frame,
        Action<object>? publish)
    {
        if (frame is null) return false;
        // A hidden surface deliberately suppresses visual progress. Reveal is
        // the boundary where the retained complete snapshot must be sent again.
        publish?.Invoke(frame);
        return publish is not null;
    }

    internal static bool PublishCardOnReveal(
        CardFrame? card,
        Action<object>? publish)
    {
        if (card is null) return false;
        publish?.Invoke(card);
        return publish is not null;
    }
}
