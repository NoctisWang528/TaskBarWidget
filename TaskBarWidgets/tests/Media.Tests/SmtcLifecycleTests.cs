using TaskbarLyrics.App;
using TaskbarLyrics.Core.Models;
using Windows.Media.Control;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class SmtcLifecycleTests
{
    private static PlaybackSnapshot Playing(string id) => new(
        true, TimeSpan.Zero, new TrackInfo(id, id, "", "", id, TimeSpan.Zero),
        CoverImageBytes: [1], SourceAppUserModelId: id);

    [Fact]
    public async Task DisposeDuringManagerRequestDrainsWaitersWithoutRetryOrFallback()
    {
        var pending = new TaskCompletionSource<GlobalSystemMediaTransportControlsSessionManager?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var provider = new SmtcMusicSessionProvider(() => 0, _ =>
        {
            requests++;
            return pending.Task;
        });
        provider.CommitPlaybackSnapshot(Playing("Douyin"));
        var first = provider.GetCurrentAsync();
        var queued = provider.GetCurrentAsync();
        provider.Dispose();
        pending.SetResult(null);

        var results = await Task.WhenAll(first, queued, provider.GetCurrentAsync())
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, requests);
        Assert.Null(provider.GetLastTimelineDiagnostics());
        Assert.All(results, snapshot => Assert.Null(snapshot.Track));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResetDuringPlaybackReadCannotRestoreHeldDouyin(bool changeRecognition)
    {
        using var provider = new SmtcMusicSessionProvider(() => 0);
        var playing = provider.CommitPlaybackSnapshot(Playing("Douyin"));
        var result = provider.RefreshPlaybackState(playing, (_, raw) =>
        {
            if (changeRecognition) provider.SetRecognitionOrder(null);
            else provider.SelectSource("QQMusic.exe");
            return raw with { CanSeek = true };
        });

        Assert.Null(result.Track);
        Assert.Null(provider.RefreshPlaybackState(playing).CoverImageBytes);
        var paused = Playing("QQMusic.exe") with { IsPlaying = false };
        Assert.Same(paused, provider.CommitPlaybackSnapshot(paused));
    }

    [Fact]
    public void ResetRejectsOldReadEvenWhenTheSameSnapshotIsReused()
    {
        using var provider = new SmtcMusicSessionProvider(() => 0);
        var playing = provider.CommitPlaybackSnapshot(Playing("QQMusic.exe"));
        var result = provider.RefreshPlaybackState(playing, (_, raw) =>
        {
            provider.SelectSource(raw.SourceAppUserModelId);
            provider.CommitPlaybackSnapshot(raw);
            return raw with { IsPlaying = false };
        });

        Assert.Same(playing, result);
        Assert.Same(playing, provider.RefreshPlaybackState(playing));
    }

    [Fact]
    public void LateRefreshCannotOverwriteNewerSnapshotEvenForSameSource()
    {
        using var provider = new SmtcMusicSessionProvider(() => 0);
        var previous = provider.CommitPlaybackSnapshot(Playing("QQMusic.exe"));
        var latest = previous with { Position = TimeSpan.FromSeconds(9) };
        var result = provider.RefreshPlaybackState(previous, (_, raw) =>
        {
            provider.CommitPlaybackSnapshot(latest);
            return raw with { IsPlaying = false };
        });

        Assert.Same(latest, result);
        Assert.Same(latest, provider.RefreshPlaybackState(previous));
    }
}
