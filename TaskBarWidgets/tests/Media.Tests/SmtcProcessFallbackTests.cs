using TaskbarLyrics.App;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class SmtcProcessFallbackTests
{
    private sealed class Probe(string name, string title = "") : IDisposable
    {
        public bool FailName { get; init; }
        public bool FailTitle { get; init; }
        public int NameReads { get; private set; }
        public int TitleReads { get; private set; }
        public int Disposals { get; private set; }

        public string ReadName()
        {
            NameReads++;
            return FailName ? throw new InvalidOperationException() : name;
        }

        public string ReadTitle()
        {
            TitleReads++;
            return FailTitle ? throw new InvalidOperationException() : title;
        }

        public bool FailDispose { get; init; }

        public void Dispose()
        {
            Disposals++;
            if (FailDispose) throw new InvalidOperationException();
        }
    }

    private static ProcessFallbackObservation Inspect(PlayerRecognition recognition, Func<Probe[]> snapshot) =>
        SmtcMusicSessionProvider.InspectProcessFallback(recognition, snapshot, p => p.ReadName(), p => p.ReadTitle());

    [Fact]
    public void NoEnabledFallbackSkipsEnumeration()
    {
        var scans = 0;
        var recognition = new PlayerRecognition(null, ["AppleMusic", "Browser", "Other"], ["Other"]);
        var result = Inspect(recognition, () =>
        {
            scans++;
            return [];
        });

        Assert.Equal(0, scans);
        Assert.Equal(new ProcessFallbackObservation(null, "", ""), result);
    }

    [Fact]
    public void UnrelatedAndWeakNamesAreReadOnceWithoutAccessingTitles()
    {
        var processes = Enumerable.Range(0, 512).Select(i => new Probe($"Worker{i}", "Other - Data")).ToArray();
        processes[0] = new Probe("NeteaseHelper");
        processes[1] = new Probe("163Music");
        processes[2] = new Probe("WYY");

        var result = Inspect(new(null, null, null), () => processes);

        Assert.Equal(new ProcessFallbackObservation(null, "", ""), result);
        Assert.All(processes, p => Assert.Equal((1, 0, 1), (p.NameReads, p.TitleReads, p.Disposals)));
    }

    [Theory]
    [InlineData("prefix.QQmusicApp", "QQMusic")]
    [InlineData("qqmusicplayer", "QQMusic")]
    [InlineData("KuGouMusic.exe", "Kugou")]
    [InlineData("prefix.KGMusic", "Kugou")]
    [InlineData("spotify.helper", "Spotify")]
    public void HigherPriorityMatchSkipsAllTitlesAndReleasesUnvisitedProcesses(string name, string source)
    {
        var recognition = new PlayerRecognition(["Browser", source, "Netease"], ["Browser", source, "Netease"], null);
        Probe[] processes = [new("CloudMusic", "Track - Artist"), new(name), new("unused")];

        var result = Inspect(recognition, () => processes);

        Assert.Equal(new ProcessFallbackObservation(source, "", ""), result);
        Assert.Equal(0, processes[2].NameReads);
        Assert.All(processes, p => Assert.Equal((0, 1), (p.TitleReads, p.Disposals)));
    }

    [Fact]
    public void DisabledNeteaseAndOverlappingSourceTokensRespectOrder()
    {
        var recognition = new PlayerRecognition(["Kugou", "Spotify", "QQMusic"], ["Kugou", "Spotify", "QQMusic"], null);
        Probe[] processes = [new("cloudmusic"), new("QQMusic-Spotify"), new("KGMusic-QQMusic")];

        var result = Inspect(recognition, () => processes);

        Assert.Equal("Kugou", result.Source);
        Assert.All(processes, p => Assert.Equal(0, p.TitleReads));
    }

    [Theory]
    [InlineData("CloudMusic", "NeteaseHelper")]
    [InlineData("NetEaseCloudMusic", "Helper163")]
    [InlineData("NETEASEmusic", "Helper163")]
    [InlineData("music.163.app", "NetEaseHelper")]
    [InlineData("music163", "Helper163")]
    public void EarlierTitleCandidateNeedsAConfirmedPlayer(string player, string helper)
    {
        var recognition = new PlayerRecognition(["Netease"], null, null);
        Probe[] processes =
        [
            new("QQMusic", "Other - Player"), new("Editor", "Other - Data"),
            new(helper, " First | A / B "), new(player, "Later - C")
        ];

        var result = Inspect(recognition, () => processes);

        Assert.Equal(new ProcessFallbackObservation("Netease", "First", "A / B"), result);
        Assert.Equal(new[] { 0, 0, 1, 0 }, processes.Select(p => p.TitleReads));
        Assert.All(processes, p => Assert.Equal(1, p.Disposals));
    }

    [Theory]
    [InlineData("-")]
    [InlineData("|")]
    [InlineData("—")]
    public void FirstValidSameNameTitleKeepsArtistPunctuation(string separator)
    {
        const string artists = "甲、乙 / A-B & C, D | E — F";
        Probe[] processes =
        [
            new("QQMusic") { FailName = true },
            new("Editor", "Other - Data"),
            new("CloudMusic") { FailTitle = true },
            new("CloudMusic", "   "),
            new("CloudMusic", "  网易云音乐 - 主页   "),
            new("CloudMusic", "No separator"),
            new("CloudMusic", $"  曲名  {separator}  {artists}  "),
            new("CloudMusic", "Later - Artist")
        ];

        var result = Inspect(new(null, null, null), () => processes);

        Assert.Equal(new ProcessFallbackObservation("Netease", "曲名", artists), result);
        Assert.Equal(new[] { 0, 0, 1, 1, 1, 1, 1, 0 }, processes.Select(p => p.TitleReads));
        Assert.All(processes, p => Assert.Equal((1, 1), (p.NameReads, p.Disposals)));
    }

    [Fact]
    public void UnavailableTitlesLeaveTheDetectedPlayerWithoutMetadata()
    {
        Probe[] processes = [new("CloudMusic") { FailTitle = true }, new("CloudMusic", "网易云音乐")];

        var result = Inspect(new(null, ["Netease"], null), () => processes);

        Assert.Equal(new ProcessFallbackObservation("Netease", "", ""), result);
        Assert.All(processes, p => Assert.Equal((1, 1), (p.TitleReads, p.Disposals)));
    }

    [Fact]
    public void LaterHigherPriorityNeteaseWinsOverEarlierLowerPrioritySource()
    {
        var recognition = new PlayerRecognition(["Netease", "Spotify"], ["Netease", "Spotify"], null);
        Probe[] processes = [new("Spotify", "Other - Player"), new("CloudMusic", "First - A")];

        Assert.Equal(new ProcessFallbackObservation("Netease", "First", "A"), Inspect(recognition, () => processes));
        Assert.Equal(new[] { 0, 1 }, processes.Select(p => p.TitleReads));
    }

    [Fact]
    public void CancelledLookupStopsReadingAndReleasesEvenUnvisitedProcesses()
    {
        using var cancel = new CancellationTokenSource();
        Probe[] processes = [new("CloudMusic"), new("CloudMusic") { FailDispose = true }, new("Other")];
        Assert.Throws<OperationCanceledException>(() => SmtcMusicSessionProvider.InspectProcessFallback(
            new PlayerRecognition(["Netease"], null, null), () => processes, process =>
            {
                cancel.Cancel();
                return process.ReadName();
            }, process => process.ReadTitle(), cancel.Token));
        Assert.Equal(new[] { 1, 0, 0 }, processes.Select(p => p.NameReads));
        Assert.All(processes, p => Assert.Equal((0, 1), (p.TitleReads, p.Disposals)));
    }

    [Fact]
    public void InvalidationDuringAScanPreventsStaleResultsFromEnteringTheCache()
    {
        var count = 0;
        ProcessFallbackDetectionCache? cache = null;
        cache = new ProcessFallbackDetectionCache(_ =>
        {
            if (++count == 1) cache!.Invalidate();
            return new ProcessFallbackObservation(count == 1 ? "Netease" : "Spotify", "", "");
        });

        Assert.Equal("Netease", cache.GetOrRefresh().Source);
        Assert.Equal("Spotify", cache.GetOrRefresh().Source);
        Assert.Equal("Spotify", cache.GetOrRefresh().Source);
        Assert.Equal(2, count);
    }

    [Fact]
    public void FailedEnumerationRetriesAtOneSecondAndSuccessfulObservationIsReused()
    {
        var now = DateTimeOffset.UnixEpoch;
        var scans = 0;
        var player = new Probe("cloudmusic", "Song - Artist");
        var cache = new ProcessFallbackDetectionCache(Detect, () => now);
        ProcessFallbackObservation Detect(CancellationToken _) => Inspect(new(null, null, null), () =>
        {
            if (++scans == 1) throw new InvalidOperationException();
            return [player];
        });

        Assert.False(cache.GetOrRefresh().ProcessQuerySucceeded);
        now = now.AddMilliseconds(999);
        Assert.False(cache.GetOrRefresh().ProcessQuerySucceeded);
        Assert.Equal(1, scans);
        now = now.AddMilliseconds(1);
        var result = cache.GetOrRefresh();
        Assert.Equal(new ProcessFallbackObservation("Netease", "Song", "Artist"), result);
        now = now.AddMilliseconds(999);
        Assert.Equal(result, cache.GetOrRefresh());
        Assert.Equal(2, scans);
        Assert.Equal((1, 1, 1), (player.NameReads, player.TitleReads, player.Disposals));
    }
}
