using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class CardTrafficHistoryTests
{
    private static JsonElement Command(int offset, bool browse = true) =>
        JsonSerializer.SerializeToElement(new { weeks = 14, weeksBack = offset, browse });

    private static JsonElement Reply(JsonElement? query)
    {
        var weeksBack = query?.GetProperty("weeksBack").GetInt32() ?? 0;
        return JsonSerializer.SerializeToElement(new {
            today = "2026-12-15", oldestDate = "2020-01-02", weeks = 66, weeksBack,
            days = new[]
            {
                new { date = "2026-12-14", totalKiB = 1024, uploadKiB = 0 },
                new { date = "2026-12-15", totalKiB = 8192, uploadKiB = 512 }
            }
        });
    }

    [Fact]
    public async Task WheelUsesOneBoundedRangeAndNeverSerializesTheWholeCache()
    {
        var reads = 0;
        var data = new CardTrafficHistory((query, _) => {
            reads++;
            Assert.Equal(66, query!.Value.GetProperty("weeks").GetInt32());
            return Task.FromResult(Reply(query));
        });
        var first = await data.ReadAsync(1, Command(0, false), default);
        Assert.Equal(98, first.Days.Count);
        Assert.Equal(8192, first.PeakKiB);
        for (var offset = 1; offset <= 52; offset++)
        {
            var earlier = await data.ReadAsync(1, Command(offset), default);
            Assert.Equal(offset, earlier.WeeksBack);
            Assert.Equal(first.Days[0].Date.AddDays(-7 * offset), earlier.Days[0].Date);
            Assert.Equal(0, earlier.PeakKiB);
        }
        var restored = await data.ReadAsync(1, Command(0), default);
        Assert.Equal(0L, restored.Days[^7].UploadKiB);
        Assert.Equal(512L, restored.Days[^6].UploadKiB);
        Assert.Equal(1, reads);
        var previous = await data.ReadAsync(1, Command(53), default);
        Assert.Equal(53, previous.WeeksBack);
        await data.ReadAsync(1, Command(52), default);
        Assert.Equal(2, reads);
        var refresh = await data.ReadAsync(1, null, default);
        Assert.Equal(3, reads);
        Assert.Equal(52, refresh.WeeksBack);
        var moved = await data.ReadAsync(2, Command(52), default);
        Assert.Equal(4, reads);
        Assert.Equal(52, moved.WeeksBack);
    }

    [Fact]
    public async Task RefreshReplacesCachedDirectionsWhenOnlyTotalsRemain()
    {
        var reads = 0;
        var data = new CardTrafficHistory((query, _) => Task.FromResult(++reads == 1 ? Reply(query) :
            JsonSerializer.SerializeToElement(new
            {
                today = "2026-12-15", weeks = 66, weeksBack = 0,
                days = new[] { new { date = "2026-12-15", totalKiB = 9000 } }
            })));
        var initial = await data.ReadAsync(1, Command(0, false), default);
        Assert.Equal(512L, initial.Days[^6].UploadKiB);
        var refreshed = await data.ReadAsync(1, null, default);
        Assert.Equal(9000, refreshed.TotalKiB);
        var cached = await data.ReadAsync(1, Command(0), default);
        Assert.Equal(9000, cached.Days[^6].TotalKiB);
        Assert.All(cached.Days, day => Assert.Null(day.UploadKiB));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task SlowRefreshCannotOverwriteASelectionOrReviveARetiredConnection()
    {
        var next = new TaskCompletionSource<JsonElement>();
        var reads = 0;
        var data = new CardTrafficHistory((query, _) => ++reads == 2 ? next.Task : Task.FromResult(Reply(query)));
        await data.ReadAsync(1, Command(0, false), default);
        var late = data.ReadAsync(1, null, default);
        Assert.True(data.Loading);
        var moved = await data.ReadAsync(1, Command(4), default);
        next.SetResult(Reply(null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late);
        Assert.False(data.Loading);
        Assert.Equal(4, moved.WeeksBack);
        Assert.Equal(4, (await data.ReadAsync(1, null, default)).WeeksBack);
        Assert.Equal(0, (await data.ReadAsync(2, null, default)).WeeksBack);
    }

    [Fact]
    public async Task ScheduledRetryHonorsTheNegotiatedViewportAfterAFirstReadFailure()
    {
        var reads = 0;
        var data = new CardTrafficHistory((query, _) =>
        {
            Assert.Equal(66, query!.Value.GetProperty("weeks").GetInt32());
            if (++reads == 1) throw new TimeoutException();
            return Task.FromResult(Reply(query));
        });
        await Assert.ThrowsAsync<TimeoutException>(() => data.ReadAsync(17, Command(0, false), default));
        Assert.False(data.Loading);
        var recovered = await data.ReadAsync(17, null, default);
        Assert.Equal(14, recovered.Weeks);
        Assert.True(recovered.MaxWeeksBack > 0);
        Assert.Equal(4, (await data.ReadAsync(17, Command(4), default)).WeeksBack);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task LegacyAndInvalidRequestsDoNotChangeNativeHistorySemantics()
    {
        var reads = 0;
        var data = new CardTrafficHistory((query, _) => {
            reads++;
            Assert.Null(query);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { today = "2026-12-15", days = Array.Empty<object>() }));
        });
        var legacy = await data.ReadAsync(1, JsonSerializer.SerializeToElement(new { }), default);
        Assert.Equal(84, legacy.Days.Count);
        Assert.Equal(0, legacy.MaxWeeksBack);
        await Assert.ThrowsAsync<ArgumentException>(() => data.ReadAsync(1, Command(-1), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => data.ReadAsync(1, Command(1), new CancellationToken(true)));
        Assert.Equal(1, reads);
    }
}
