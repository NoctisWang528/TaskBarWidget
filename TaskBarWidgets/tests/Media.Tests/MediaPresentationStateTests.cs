using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace TaskBarWidgets.Media.Tests;

public sealed class MediaPresentationStateTests(ITestOutputHelper output)
{
    [Fact]
    public void UnchangedStateDoesNotPublishOrAdvanceRevision()
    {
        var state = new MediaPresentationState();
        var input = CreateInput();
        var first = state.Apply(input);
        Assert.True(first.MediaFrameChanged);
        Assert.True(first.CardFrameChanged);
        Assert.Equal(0, first.Frame.revision);
        Assert.Equal(0, first.Card.revision);

        var second = state.Apply(input);
        Assert.False(second.MediaFrameChanged);
        Assert.False(second.CardFrameChanged);
        Assert.Equal(first.Frame, second.Frame);
        Assert.Equal(first.Card, second.Card);
    }

    [Fact]
    public void PauseResumeAndSeekAdvanceRevisionOnlyWhenPresentationChanges()
    {
        var state = new MediaPresentationState();
        var playing = CreateInput();
        var initial = state.Apply(playing);

        var paused = state.Apply(playing with
        {
            Snapshot = playing.Snapshot with { IsPlaying = false },
            Lyrics = playing.Lyrics with { isPlaying = false },
            Browser = playing.Browser with { isPlaying = false }
        });
        Assert.True(paused.MediaFrameChanged);
        Assert.True(paused.CardFrameChanged);
        Assert.Equal(initial.Frame.revision + 1, paused.Frame.revision);
        Assert.Equal(initial.Card.revision + 1, paused.Card.revision);

        var resumed = state.Apply(playing);
        Assert.True(resumed.MediaFrameChanged);
        Assert.True(resumed.CardFrameChanged);
        Assert.Equal(paused.Frame.revision + 1, resumed.Frame.revision);

        var seeked = state.Apply(playing with
        {
            Snapshot = playing.Snapshot with { Position = TimeSpan.FromSeconds(45) },
            Lyrics = playing.Lyrics with { progress = 0.75, wordScanProgress = 0.7 }
        });
        Assert.True(seeked.MediaFrameChanged);
        Assert.True(seeked.CardFrameChanged);
        Assert.Equal(resumed.Frame.revision + 1, seeked.Frame.revision);
    }

    [Fact]
    public void SourceAndTrackChangesReplaceTheWholeSnapshot()
    {
        var state = new MediaPresentationState();
        var first = state.Apply(CreateInput());
        var changed = state.Apply(CreateInput() with
        {
            Snapshot = CreateInput().Snapshot with { SourceAppUserModelId = "cloudmusic.exe" },
            TrackId = "NETEASE|OTHER|ARTIST",
            Lyrics = CreateInput().Lyrics with { current = "other", trackId = "NETEASE|OTHER|ARTIST" }
        });

        Assert.Equal("cloudmusic.exe", changed.Frame.sourceId);
        Assert.Equal("NETEASE|OTHER|ARTIST", changed.Card.trackId);
        Assert.Equal("other", changed.Card.lyrics.current);
        Assert.Equal(first.Frame.revision + 1, changed.Frame.revision);
    }

    [Fact]
    public void NativeAppearanceChangesOnlyTheCompleteCardSnapshot()
    {
        var state = new MediaPresentationState();
        var first = state.Apply(CreateInput());
        using var appearance = JsonDocument.Parse("""{"fontFamily":"Segoe UI","taskbar":{"height":48}}""");
        var changed = state.Apply(CreateInput() with
        {
            NativeAppearance = appearance.RootElement
        });

        Assert.False(changed.MediaFrameChanged);
        Assert.True(changed.CardFrameChanged);
        Assert.Equal(first.Frame.revision, changed.Frame.revision);
        Assert.Equal(first.Card.revision + 1, changed.Card.revision);
        Assert.Equal("Segoe UI", changed.Card.nativeAppearance.GetProperty("fontFamily").GetString());
    }

    [Fact]
    public void CardOwnsTheAppearanceAndIgnoresEquivalentEscapesUntilCleared()
    {
        var input = CreateInput();
        var state = new MediaPresentationState();
        using (var document = JsonDocument.Parse("""{"fontFamily":"宋体","size":12}"""))
        {
            state.Apply(input with { NativeAppearance = document.RootElement });
        }

        var card = state.CurrentCard!;
        Assert.Equal("宋体", card.nativeAppearance.GetProperty("fontFamily").GetString());
        using var escaped = JsonDocument.Parse("""{ "fontFamily": "\u5b8b\u4f53", "size":12 }""");
        var repeated = state.Apply(input with { NativeAppearance = escaped.RootElement });
        Assert.Same(card, repeated.Card);
        Assert.False(repeated.CardFrameChanged);

        var cleared = state.Apply(input with { NativeAppearance = default });
        Assert.False(cleared.MediaFrameChanged);
        Assert.True(cleared.CardFrameChanged);
        Assert.Equal(card.revision + 1, cleared.Card.revision);
        Assert.Equal("{}", cleared.Card.nativeAppearance.GetRawText());
        using var invalid = JsonDocument.Parse("[1,2]");
        Assert.Same(cleared.Card, state.Apply(input with { NativeAppearance = invalid.RootElement }).Card);
    }

    [Fact]
    public void ProjectedCardLyricsFollowSceneAndProgressIndependently()
    {
        var state = new MediaPresentationState();
        var input = CreateInput();
        input = input with { Lyrics = input.Lyrics with { scene = "spectrum" } };
        var initial = state.Apply(input);
        Assert.Equal("lyrics", initial.Card.lyrics.scene);
        Assert.Same(initial.Card, state.Apply(input).Card);

        input = input with { CardScene = LyricsPresentationScene.Message };
        var message = state.Apply(input);
        Assert.Same(initial.Frame, message.Frame);
        Assert.Equal(initial.Card.revision + 1, message.Card.revision);
        Assert.Equal("message", message.Card.lyrics.scene);

        var advanced = state.Apply(input with { Lyrics = input.Lyrics with { wordScanProgress = 0.8 } });
        Assert.False(advanced.SemanticFrameChanged);
        Assert.Equal(0.8, advanced.Card.lyrics.wordScanProgress);
        Assert.Equal("message", advanced.Card.lyrics.scene);
        Assert.Equal("spectrum", advanced.Frame.lyrics.scene);
    }

    [Fact]
    public void SnapshotsOwnBarsAndOnlySpectrumTicksClampThem()
    {
        var state = new MediaPresentationState();
        float[] bars = [-1f, 2f, float.NaN, -0f];
        Assert.Null(state.UpdateSpectrum(bars));
        var input = CreateInput() with { Spectrum = bars };
        var initial = state.Apply(input);
        Assert.NotSame(bars, initial.Frame.spectrum);
        Assert.Equal(-1f, initial.Frame.spectrum[0]);
        Assert.Same(initial.Frame, state.Apply(input).Frame);

        var tick = state.UpdateSpectrum(bars)!;
        Assert.NotSame(bars, tick.spectrum);
        Assert.Equal([0f, 1f, float.NaN, -0f], tick.spectrum);
        Assert.Null(state.UpdateSpectrum(new List<float> { -3f, 4f, float.NaN, 0f }));
        bars[0] = 0.25f;
        var changed = state.Apply(input);
        Assert.False(changed.SemanticFrameChanged);
        Assert.Same(initial.Card, changed.Card);
        Assert.Equal(tick.revision + 1, changed.Frame.revision);
        Assert.Equal(0f, tick.spectrum[0]);
        Assert.Equal(-1f, initial.Frame.spectrum[0]);

        var lyric = state.Apply(input with { Lyrics = input.Lyrics with { progress = 0.9 } });
        Assert.NotSame(changed.Frame.spectrum, lyric.Frame.spectrum);
        bars[0] = 0.75f;
        Assert.Equal(0.25f, lyric.Frame.spectrum[0]);
        Assert.Empty(state.UpdateSpectrum([])!.spectrum);
        Assert.Null(state.UpdateSpectrum([]));
    }

    [Fact]
    public void SpectrumUpdatesOnlyAdvanceTheNativeFrame()
    {
        var state = new MediaPresentationState();
        var initial = state.Apply(CreateInput());
        var frame = state.UpdateSpectrum([0.25f, 0.5f]);
        Assert.NotNull(frame);
        Assert.Equal(initial.Frame.revision + 1, frame!.revision);
        Assert.Equal([0.25f, 0.5f], frame.spectrum);
        Assert.Null(state.UpdateSpectrum([0.25f, 0.5f]));
        Assert.Equal(initial.Card, state.CurrentCard);
    }

    [Fact]
    public void HiddenFirstPlaybackPauseResumeAndSourceChangePublishSemanticFrames()
    {
        var state = new MediaPresentationState();
        var published = new List<MediaFrame>();
        void Publish(object value) => published.Add((MediaFrame)value);

        var noMedia = CreateNoMediaInput();
        Assert.True(MediaPublicationPolicy.PublishFrame(
            state.Apply(noMedia),
            taskbarVisible: false,
            Publish));

        var playing = CreateInput();
        Assert.True(MediaPublicationPolicy.PublishFrame(
            state.Apply(playing),
            taskbarVisible: false,
            Publish));

        var paused = playing with
        {
            Snapshot = playing.Snapshot with { IsPlaying = false },
            Lyrics = playing.Lyrics with { isPlaying = false },
            Browser = playing.Browser with { isPlaying = false }
        };
        Assert.True(MediaPublicationPolicy.PublishFrame(
            state.Apply(paused),
            taskbarVisible: false,
            Publish));

        Assert.True(MediaPublicationPolicy.PublishFrame(
            state.Apply(playing),
            taskbarVisible: false,
            Publish));

        var switched = CreateInput() with
        {
            Snapshot = CreateInput().Snapshot with { SourceAppUserModelId = "cloudmusic.exe" },
            TrackId = "NETEASE|OTHER|ARTIST",
            Lyrics = CreateInput().Lyrics with
            {
                trackId = "NETEASE|OTHER|ARTIST",
                current = "other"
            }
        };
        Assert.True(MediaPublicationPolicy.PublishFrame(
            state.Apply(switched),
            taskbarVisible: false,
            Publish));

        Assert.Equal(5, published.Count);
        Assert.False(published[0].isPlaying);
        Assert.True(published[1].isPlaying);
        Assert.False(published[2].isPlaying);
        Assert.True(published[3].isPlaying);
        Assert.Equal("cloudmusic.exe", published[4].sourceId);
    }

    [Fact]
    public void HiddenVisualOnlyProgressDoesNotProduceHighFrequencyFrames()
    {
        var state = new MediaPresentationState();
        var initial = CreateInput();
        state.Apply(initial);
        var published = new List<MediaFrame>();
        var progressed = initial with
        {
            Lyrics = initial.Lyrics with
            {
                progress = 0.9,
                wordScanProgress = 0.85
            }
        };

        var update = state.Apply(progressed);
        Assert.True(update.MediaFrameChanged);
        Assert.False(update.SemanticFrameChanged);
        Assert.False(MediaPublicationPolicy.PublishFrame(
            update,
            taskbarVisible: false,
            value => published.Add((MediaFrame)value)));
        Assert.Empty(published);

        var unchanged = state.Apply(progressed);
        Assert.False(unchanged.MediaFrameChanged);
        Assert.False(MediaPublicationPolicy.PublishFrame(
            unchanged,
            taskbarVisible: false,
            value => published.Add((MediaFrame)value)));
    }

    [Fact]
    public void RevealingSurfacesReplaysRetainedCompleteSnapshots()
    {
        var state = new MediaPresentationState();
        var input = CreateInput();
        var initial = state.Apply(input);
        var progressed = state.Apply(input with
        {
            Lyrics = input.Lyrics with
            {
                progress = 0.9,
                wordScanProgress = 0.85
            }
        });

        var mediaFrames = new List<MediaFrame>();
        var cardFrames = new List<CardFrame>();
        Assert.False(MediaPublicationPolicy.PublishFrame(
            progressed,
            taskbarVisible: false,
            value => mediaFrames.Add((MediaFrame)value)));
        Assert.Empty(mediaFrames);

        var retainedFrame = state.CurrentFrame!;
        var retainedCard = state.CurrentCard!;
        Assert.True(MediaPublicationPolicy.PublishFrameOnReveal(
            retainedFrame,
            value => mediaFrames.Add((MediaFrame)value)));
        Assert.True(MediaPublicationPolicy.PublishCardOnReveal(
            retainedCard,
            value => cardFrames.Add((CardFrame)value)));

        Assert.Single(mediaFrames);
        Assert.Same(retainedFrame, mediaFrames[0]);
        Assert.NotNull(mediaFrames[0].style);
        Assert.NotNull(mediaFrames[0].cover);
        Assert.Same(retainedCard, Assert.Single(cardFrames));
        Assert.Equal(progressed.Frame.revision, mediaFrames[0].revision);
    }

    [Fact]
    public void RepeatedFramesAvoidTemporarySnapshotsAndSpectrumIterators()
    {
        using var document = JsonDocument.Parse("""{"fontFamily":"宋体","fontSize":15,"fontItalic":false}""");
        float[] low = new float[32];
        float[] high = new float[32];
        high[0] = 0.75f;
        var input = CreateInput() with { NativeAppearance = document.RootElement.Clone(), Spectrum = low };
        var advanced = input with { Lyrics = input.Lyrics with { progress = 0.8, wordScanProgress = 0.75 } };
        var state = new MediaPresentationState();
        var first = state.Apply(input);
        var borrowed = input with { NativeAppearance = document.RootElement };
        var idle = BytesPerCall(_ => state.Apply(borrowed));
        var idleSpectrum = BytesPerCall(_ => state.UpdateSpectrum(low));

        // Reproduce the old temporary records and second revision copies on lyric changes.
        var oldLyrics = BytesPerCall(i =>
        {
            var next = i % 2 == 0 ? advanced : input;
            var frame = first.Frame with { lyrics = next.Lyrics, spectrum = next.Spectrum.ToArray() };
            var card = first.Card with { lyrics = LyricsPresentationCalculator.ForCard(next.Lyrics, next.CardScene) };
            GC.KeepAlive(frame with { revision = i });
            GC.KeepAlive(card with { revision = i });
        });
        var lyrics = BytesPerCall(i => state.Apply(i % 2 == 0 ? advanced : input));

        var oldSpectrum = BytesPerCall(i =>
        {
            var bars = i % 2 == 0 ? high : low;
            var normalized = bars.Select(value => Math.Clamp(value, 0f, 1f)).ToArray();
            GC.KeepAlive(first.Frame with { revision = i, spectrum = normalized });
        });
        var spectrum = BytesPerCall(i => state.UpdateSpectrum(i % 2 == 0 ? high : low));
        output.WriteLine($"B/call idle {idle}, idle spectrum {idleSpectrum}, " +
            $"lyrics {oldLyrics} -> {lyrics}, spectrum {oldSpectrum} -> {spectrum}");
        Assert.InRange(idle, 0, 16);
        Assert.InRange(idleSpectrum, 0, 16);
        Assert.True(lyrics > 0 && lyrics < oldLyrics);
        Assert.True(spectrum > 0 && spectrum < oldSpectrum);
    }

    private static long BytesPerCall(Action<int> operation)
    {
        for (var i = 0; i < 32; i++) operation(i);
        const int iterations = 512;
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++) operation(i);
        return (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
    }

    private static MediaPresentationInput CreateInput()
    {
        var snapshot = new PlaybackSnapshot(
            true,
            TimeSpan.FromSeconds(20),
            new TrackInfo(
                "song",
                "Title",
                "Artist",
                "Album",
                "QQMusic",
                TimeSpan.FromMinutes(4)),
            SourceAppUserModelId: "qqmusic.exe",
            CanSeek: true);
        var lyrics = new MediaLyricsFrame(
            "current",
            "next",
            0.4,
            2,
            "QQMUSIC|TITLE|ARTIST",
            false,
            true,
            "",
            "",
            false,
            true,
            0.35,
            "lyrics");
        return new MediaPresentationInput(
            snapshot,
            false,
            "QQMUSIC|TITLE|ARTIST",
            lyrics,
            LyricsPresentationScene.Lyrics,
            NativeMediaPayloadFactory.CreateStyle(new AppSettings(), 1),
            NativeMediaPayloadFactory.CreateCover(
                "data:image/png;base64,AAA",
                "Q",
                "rgba(67,160,71,1)",
                "",
                "QQMUSIC|TITLE|ARTIST"),
            new MediaBrowserFrame(
                false,
                "Title",
                "Artist",
                "qqmusic.exe",
                true,
                true,
                true,
                true),
            NativeMediaPayloadFactory.CreateSpectrumTuning(
                SpectrumTuningSettings.CreateDefault()),
            [],
            NativeAppearanceJson.Empty);
    }

    private static MediaPresentationInput CreateNoMediaInput()
    {
        var snapshot = new PlaybackSnapshot(false, TimeSpan.Zero, null);
        var lyrics = new MediaLyricsFrame(
            "等待播放...",
            "",
            0,
            -1,
            "",
            false,
            false,
            "",
            "",
            false,
            true,
            null,
            "noPlayback");
        return new MediaPresentationInput(
            snapshot,
            false,
            "",
            lyrics,
            LyricsPresentationScene.NoPlayback,
            NativeMediaPayloadFactory.CreateStyle(new AppSettings(), 1),
            NativeMediaPayloadFactory.EmptyCover(),
            new MediaBrowserFrame(false, "", "", "", false, false, false, false),
            NativeMediaPayloadFactory.CreateSpectrumTuning(
                SpectrumTuningSettings.CreateDefault()),
            [],
            NativeAppearanceJson.Empty);
    }
}
