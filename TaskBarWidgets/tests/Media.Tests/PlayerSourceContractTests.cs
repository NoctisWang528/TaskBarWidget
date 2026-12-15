using TaskBarWidgets.Contracts;
using System.Text.Json;
using TaskbarLyrics.App;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

[Collection("MediaSettingsServiceSerial")]
public sealed class PlayerSourceContractTests
{
    private static readonly string[] Ids = ["QQMusic", "Netease", "Kugou", "Spotify", "AppleMusic", "Browser"];

    [Fact]
    public void BuiltInsHaveIndependentSettingsAndZeroOffsets()
    {
        var settings = new AppSettings();
        Assert.Equal(Ids, BuiltInPlayers.Ids);
        Assert.Equal(Ids[..^1], BuiltInPlayers.AppIds);
        Assert.Equal(Ids, settings.SourceRecognitionOrder);
        Assert.Equal(Ids, settings.GetEnabledPlayerSources());
        Assert.Equal(Ids, settings.PlayerSources.Keys);
        foreach (var id in Ids)
        {
            Assert.True(settings.PlayerSources.ContainsKey(id.ToLowerInvariant()));
            Assert.Equal(0, AppSettings.GetDefaultPlayerLyricOffsetMilliseconds(id));
            Assert.Equal(0, settings.GetPlayerLyricOffsetMilliseconds(id));
            Assert.False(settings.AddCustomPlayerSource(id.ToLowerInvariant(), "duplicate"));
        }
        Assert.NotSame(settings.PlayerSources["QQMusic"].LyricProviders, settings.PlayerSources["Kugou"].LyricProviders);
        settings.SetPlayerLyricOffsetMilliseconds("  NETEASEMUSIC ", 120);
        Assert.Equal(120, settings.GetPlayerLyricOffsetMilliseconds("Netease"));
        Assert.Equal(0, AppSettings.GetDefaultPlayerLyricOffsetMilliseconds("other.app"));
    }

    [Fact]
    public void EachEnableKeyRoundTripsAndOnlyChangesThatSource()
    {
        AppSettings? saved = null;
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: settings => { saved = settings; return true; },
            getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        foreach (var id in Ids)
        {
            var current = new AppSettings();
            var key = BuiltInPlayers.All.Single(item => item.Id == id).Key;
            var patch = JsonSerializer.SerializeToElement(new Dictionary<string, bool> { [key] = false });
            service.ApplyServiceSettings(current, patch);
            var disabled = Assert.IsType<AppSettings>(saved);
            Assert.Equal(Ids.Where(name => name != id), disabled.GetEnabledPlayerSources());
            var reply = service.ReadServiceSettings(disabled);
            foreach (var name in Ids)
            {
                Assert.Equal(id != name, reply.GetProperty("enable" + name).GetBoolean());
                Assert.Equal(0, reply.GetProperty("defaultPlayerLyricOffsets").GetProperty(name).GetInt32());
            }
        }
    }

    [Fact]
    public async Task EditingOrderRestoresCanonicalSpellingAndAppendsMissingAndDisabledSources()
    {
        var current = new AppSettings { EnableSpotify = false };
        Assert.True(current.AddCustomPlayerSource("My.Player", "Player", enabled: false));
        using var service = MediaSettingsServiceTestFactory.Create(
            saveSettings: _ => true, getDisplays: () => [], getPrimaryDpiScale: () => 1, getWorkAreaWidth: () => 1920);
        var reply = await service.ExecuteServiceCommandAsync(current, "reorderSources",
            JsonSerializer.SerializeToElement(new[] { "my.player", "BROWSER", "browser", "unknown", " spotify ", "kugou" }));
        Assert.Equal(new[] { "My.Player", "Browser", "Kugou", "QQMusic", "Netease", "Spotify", "AppleMusic" },
            reply.GetProperty("settings").GetProperty("sourceRecognitionOrder").Deserialize<string[]>());
    }

    [Theory]
    [InlineData("Spotify-QQMusic", "Spotify")]
    [InlineData("QQMusic-cloudmusic", "Netease")]
    [InlineData("Foo.163music!App", "Netease")]
    [InlineData("music.163.app", "Netease")]
    [InlineData("WYY", "Netease")]
    [InlineData("QQMusic.exe", "QQMusic")]
    [InlineData("KuGou", "Kugou")]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App", "AppleMusic")]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App.other", "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App.other")]
    [InlineData("Apple Music", "AppleMusic")]
    [InlineData("App.Douyin", "App.Douyin")]
    [InlineData("electron.app.douyin", "Douyin")]
    [InlineData("My.App", "My.App")]
    [InlineData(null, "")]
    public void SessionIdentityPreservesAliasPrecedenceAndExactPackageNames(string? id, string expected) =>
        Assert.Equal(expected, MediaSourcePolicy.NormalizeSource(id));

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData("ShellExperienceHost.exe")]
    [InlineData("SearchHost.exe")]
    [InlineData("StartMenuExperienceHost.exe")]
    public void SystemSessionsCannotBeEnabledAsCustomPlayers(string id)
    {
        using var provider = new SmtcMusicSessionProvider(() => 0);
        provider.SetRecognitionOrder([id], [id], [id]);
        Assert.False(provider.CanUseSource(id));
    }

    [Fact]
    public void WithoutExplicitSettingsOnlyMusicAppsAreEnabled()
    {
        using var provider = new SmtcMusicSessionProvider(() => 0);
        provider.SetRecognitionOrder(null);
        Assert.All(Ids[..^1], id => Assert.True(provider.CanUseSource(id)));
        Assert.False(provider.CanUseSource("msedge.exe"));
        provider.SetRecognitionOrder(null, Ids);
        Assert.True(provider.CanUseSource("msedge.exe"));
    }
}
