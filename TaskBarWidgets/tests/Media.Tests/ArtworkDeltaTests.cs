using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class ArtworkDeltaTests
{
    private static MediaControlPayload Frame(string cover = "cover", string? icon = "icon", long? revision = null) =>
        new(new MediaControlState("歌", "A", "B", 12.5, 120, true, false, true, false, true,
            icon is null ? null : [new("qq", "音乐")]), cover, _ => icon!) { revision = revision };

    [Fact]
    public void UiReplyHasTheControlFieldsAndCountsOnlyTransmittedUtf8Bytes()
    {
        var state = new ArtworkDeltaState();
        var full = Frame() with { toolWindowTheme = 2 };
        var first = state.Filter(full, 7, requested: true);
        Assert.Equal((11L, 5L, 4L), first.PayloadBytes());
        var json = JsonSerializer.SerializeToElement(first, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("歌", json.GetProperty("title").GetString());
        Assert.Equal("A", json.GetProperty("artist").GetString());
        Assert.Equal("B", json.GetProperty("source").GetString());
        Assert.Equal(12.5, json.GetProperty("positionSeconds").GetDouble());
        Assert.Equal(120, json.GetProperty("durationSeconds").GetDouble());
        Assert.True(json.GetProperty("isPlaying").GetBoolean());
        Assert.False(json.GetProperty("canPrevious").GetBoolean());
        Assert.True(json.GetProperty("canNext").GetBoolean());
        Assert.False(json.GetProperty("canPlayPause").GetBoolean());
        Assert.True(json.GetProperty("canSeek").GetBoolean());
        Assert.Equal("cover", json.GetProperty("coverDataUrl").GetString());
        Assert.Equal("qq", json.GetProperty("sources")[0].GetProperty("id").GetString());
        Assert.Equal("音乐", json.GetProperty("sources")[0].GetProperty("label").GetString());
        Assert.Equal("icon", json.GetProperty("sources")[0].GetProperty("iconDataUrl").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("selectedSourceId").ValueKind);
        Assert.Equal(2, json.GetProperty("toolWindowTheme").GetInt32());
        Assert.False(json.TryGetProperty("revision", out _));

        var next = state.Filter(full, 7, requested: true);
        Assert.Equal((11L, 0L, 0L), next.PayloadBytes());
        var delta = JsonSerializer.SerializeToElement(next);
        Assert.False(delta.TryGetProperty("coverDataUrl", out _));
        Assert.False(delta.GetProperty("sources")[0].TryGetProperty("iconDataUrl", out _));
        Assert.Equal((11L, 5L, 4L), full.PayloadBytes());
        Assert.Same(full, state.Filter(full, 7, requested: false));
        Assert.Same(full, state.Filter(full, 8, requested: true));
        Assert.Null(state.Filter(full, 8, requested: true).coverDataUrl);
    }

    [Fact]
    public void ClearsAreExplicitAndChangedImagesAreIndependent()
    {
        var state = new ArtworkDeltaState();
        state.Filter(Frame(), 1, true);
        var changed = state.Filter(Frame("new"), 1, true);
        Assert.Equal("new", changed.coverDataUrl);
        Assert.Null(changed.sources[0].iconDataUrl);
        changed = state.Filter(Frame("new", "changed"), 1, true);
        Assert.Null(changed.coverDataUrl);
        Assert.Equal("changed", changed.sources[0].iconDataUrl);
        var cleared = JsonSerializer.SerializeToElement(state.Filter(Frame("", ""), 1, true));
        Assert.Equal("", cleared.GetProperty("coverDataUrl").GetString());
        Assert.Equal("", cleared.GetProperty("sources")[0].GetProperty("iconDataUrl").GetString());
    }

    [Fact]
    public void RejectedRevisionOnReconnectCannotPrimeArtworkForTheFirstValidFrame()
    {
        var state = new ArtworkDeltaState();
        state.Filter(Frame(revision: 15), 1, true);
        state.Filter(Frame(revision: -2), 2, true);
        var current = Frame(revision: 1);
        Assert.Same(current, state.Filter(current, 2, true));
    }

    [Fact]
    public void OlderCardReplyCannotChangeImageMemoryAndReturningSourcesResendTheirIcons()
    {
        var state = new ArtworkDeltaState();
        state.Filter(Frame(revision: 5), 1, true);
        var old = Frame("B", "old", revision: 4);
        Assert.Same(old, state.Filter(old, 1, true));
        var current = state.Filter(Frame("B", revision: 6), 1, true);
        Assert.Equal("B", current.coverDataUrl);
        Assert.Null(current.sources[0].iconDataUrl);
        var empty = state.Filter(Frame(icon: null, revision: 7), 1, true);
        Assert.Empty(JsonSerializer.SerializeToElement(empty).GetProperty("sources").EnumerateArray());
        Assert.Equal("icon", state.Filter(Frame(revision: 8), 1, true).sources[0].iconDataUrl);
        Assert.Equal("cover", state.Filter(Frame(revision: 1), 2, true).coverDataUrl);
    }

    [Fact]
    public void SnapshotAndDirectReplyShareCardRevisionAndReadEachIconOnce()
    {
        var reads = new List<string>();
        var state = new MediaControlState("", "", "", 0, 0, false, false, false, false, false,
            [new("qq", "QQMusic"), new("other", "Other")], "qq");
        var controls = new MediaControlPayload(state, "", source => { reads.Add(source.Id); return "icon"; });
        var builder = new CardSnapshotBuilder(new());
        var snapshot = JsonSerializer.SerializeToElement(builder.Build(new(), controls, null, null, null, connected: true));
        var media = snapshot.GetProperty("media");
        Assert.Equal(1, media.GetProperty("revision").GetInt64());
        Assert.Equal("qq", media.GetProperty("selectedSourceId").GetString());
        Assert.Equal("QQ 音乐", media.GetProperty("sources")[0].GetProperty("label").GetString());
        Assert.False(media.TryGetProperty("toolWindowTheme", out _));
        Assert.True(snapshot.TryGetProperty("toolWindowTheme", out _));
        Assert.Equal(2, builder.DescribeMedia(controls).revision);
        Assert.Equal(new[] { "qq", "other" }, reads);
    }
}
