using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class TrafficHeatmapTests
{
    [Theory]
    [InlineData("2026-10-13", "2026-07-27", 1)]
    [InlineData("2024-03-03", "2023-12-11", 6)]
    [InlineData("2024-01-01", "2023-10-16", 0)]
    public void CalendarContainsTwelveMondayWeeksAndDisablesOnlyFutureDates(string today, string start, int currentWeekday)
    {
        var map = TrafficHeatmap.Create(DateOnly.Parse(today));
        Assert.Equal(84, map.Days.Count);
        Assert.Equal(DateOnly.Parse(start), map.Days[0].Date);
        Assert.Equal(DayOfWeek.Monday, map.Days[0].Date.DayOfWeek);
        Assert.Equal(DayOfWeek.Sunday, map.Days[^1].Date.DayOfWeek);
        Assert.Equal(12, map.Days.Select(day => day.Week).Distinct().Count());
        Assert.Equal(7, map.Days.Select(day => day.Weekday).Distinct().Count());
        Assert.Equal(6 - currentWeekday, map.Days.Count(day => day.IsFuture));
        Assert.Equal(84, map.Days.Select(day => day.Date).Distinct().Count());
        Assert.All(map.Days, day => Assert.Equal(map.Days[0].Date.AddDays(day.Week * 7 + day.Weekday), day.Date));
    }

    [Fact]
    public void DailyTotalsDeduplicateAndPreserveUnknownZeroAndFutureStates()
    {
        using var json = JsonDocument.Parse("""
            {"today":"2026-10-13","scopeLabel":"以太网","days":[
              {"date":"2026-10-12","totalKiB":1024},
              {"date":"2026-10-12","totalKiB":2048},
              {"date":"2026-10-13","totalKiB":0},
              {"date":"2026-10-14","totalKiB":8192},
              {"date":"2026-10-11","totalKiB":-1},
              {"date":"2026-10-10","totalKiB":"0"},
              {"date":"2020-01-01","totalKiB":900000}
            ]}
            """);
        var map = TrafficHeatmap.Parse(json.RootElement);
        Assert.Equal("以太网", map.ScopeLabel);
        Assert.Equal(2048, map.TotalKiB);
        var known = map.Days.Single(day => day.Date == new DateOnly(2026, 10, 12));
        var zero = map.Days.Single(day => day.Date == map.Today);
        var missing = map.Days.Single(day => day.Date == new DateOnly(2026, 10, 11));
        var future = map.Days.Single(day => day.Date == new DateOnly(2026, 10, 14));
        Assert.Equal(2048, known.TotalKiB);
        Assert.Equal(1, map.LevelFor(zero));
        Assert.Contains("0 MB", zero.Description);
        Assert.Equal(0, map.LevelFor(missing));
        Assert.Null(missing.TotalKiB);
        Assert.Contains("没有记录", missing.Description);
        Assert.Equal(-1, map.LevelFor(future));
        Assert.Null(future.TotalKiB);
        Assert.Contains("未来日期", future.Description);
    }

    [Theory]
    [InlineData(0, "0 MB")]
    [InlineData(1, "<0.01 MB")]
    [InlineData(10.24, "0.01 MB")]
    [InlineData(512, "0.5 MB")]
    [InlineData(102400, "100 MB")]
    [InlineData(1048576, "1 GB")]
    [InlineData(5242880, "5 GB")]
    public void UsageUnitsPreserveDailyTotals(double total, string label)
    {
        Assert.Equal(label, TrafficHeatmap.FormatUsage(total));
    }

    [Fact]
    public void RelativeBandsUseWindowPeakAndRecomputeWhenTodayGrows()
    {
        var today = new DateOnly(2026, 10, 16);
        var totals = new Dictionary<DateOnly, TrafficUsage>();
        var values = new[] { 0d, 1d, 5d, 10d, 15d, 20d };
        for (var index = 0; index < values.Length; index++) totals[today.AddDays(index - 5)] = new(values[index] * 1024 * 1024);
        totals[today.AddDays(1)] = new(999d * 1024 * 1024); // Future and out-of-window values cannot set the scale.
        totals[today.AddDays(-100)] = new(999d * 1024 * 1024);
        var map = TrafficHeatmap.Create(today, totals);
        Assert.Equal(20d * 1024 * 1024, map.PeakKiB);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 5 }, map.Days.Where(day => totals.ContainsKey(day.Date) && !day.IsFuture).Select(map.LevelFor));
        totals[today] = new(40d * 1024 * 1024);
        var updated = TrafficHeatmap.Create(today, totals);
        Assert.Equal(3, updated.LevelFor(updated.Days.Single(day => day.Date == today.AddDays(-2))));
        var empty = TrafficHeatmap.Create(today);
        Assert.Equal(0, empty.PeakKiB);
        Assert.All(empty.Days, day => Assert.Equal(day.IsFuture ? -1 : 0, empty.LevelFor(day)));
        var zero = TrafficHeatmap.Create(today, new Dictionary<DateOnly, TrafficUsage> { [today] = new(0) });
        Assert.Equal(0, zero.PeakKiB);
        Assert.Equal(1, zero.LevelFor(zero.Days.Single(day => day.Date == today)));
    }

    [Fact]
    public void SeventeenMonthsIncludeBothEndpointWeeksWithoutInventingDaysAcrossBlockEdges()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            today = "2026-12-15", oldestDate = "2025-07-15", weeks = 66, weeksBack = 0, days = Array.Empty<object>()
        });
        Assert.Equal(84, TrafficHeatmap.Parse(payload).Days.Count);
        var recent = TrafficHistoryRange.Parse(payload);
        var latest = recent.Window(14, int.MinValue);
        Assert.Equal(98, latest.Days.Count);
        Assert.Equal(0, latest.WeeksBack);
        Assert.Equal(61, latest.MaxWeeksBack);
        Assert.Equal(new DateOnly(2026, 12, 20), latest.Days[^1].Date);
        Assert.True(recent.Covers(14, 52));
        Assert.False(recent.Covers(14, 53));
        Assert.False(recent.Covers(14, int.MaxValue));
        Assert.Throws<InvalidOperationException>(() => recent.Window(14, 53));

        var earlier = TrafficHistoryRange.Parse(JsonSerializer.SerializeToElement(new
        {
            today = "2026-12-15", oldestDate = "2025-07-15", weeks = 66, weeksBack = 9,
            days = new[] { new { date = "2025-07-15", totalKiB = 123 } }
        }));
        Assert.False(earlier.Covers(14, 8));
        Assert.Throws<InvalidOperationException>(() => earlier.Window(14, 8));
        Assert.True(earlier.Covers(14, 9));
        Assert.True(earlier.Covers(14, int.MaxValue));
        var oldest = earlier.Window(14, int.MaxValue);
        Assert.Equal(61, oldest.WeeksBack);
        Assert.Equal(new DateOnly(2025, 7, 14), oldest.Days[0].Date);
        Assert.Null(oldest.Days[0].TotalKiB);
        Assert.Equal(123, oldest.Days[1].TotalKiB);
        Assert.Equal(new DateOnly(2025, 10, 19), oldest.Days[^1].Date);
        Assert.Equal(123, oldest.TotalKiB);
    }

    [Theory]
    [InlineData(int.MinValue, int.MinValue, 1, 0)]
    [InlineData(1, int.MaxValue, 1, 51)]
    [InlineData(14, 39, 14, 38)]
    [InlineData(52, 1, 52, 0)]
    [InlineData(int.MaxValue, int.MaxValue, 52, 0)]
    public void EmptyExtendedHistoryAllowsExactlyOneYear(int width, int back, int expectedWidth, int expectedBack)
    {
        var range = TrafficHistoryRange.Parse(JsonSerializer.SerializeToElement(new
        {
            today = "2024-01-07", weeks = 66, weeksBack = 0, days = Array.Empty<object>()
        }));
        Assert.True(range.Covers(width, back));
        var map = range.Window(width, back);
        Assert.Equal(expectedWidth, map.Weeks);
        Assert.Equal(expectedBack, map.WeeksBack);
        Assert.Equal(52 - expectedWidth, map.MaxWeeksBack);
        Assert.Equal(expectedWidth * 7, map.Days.Count);
        Assert.Equal(new DateOnly(2024, 1, 7).AddDays(-7 * expectedBack), map.Days[^1].Date);
        Assert.All(map.Days, day => Assert.Equal(0, map.LevelFor(day)));
    }

    [Fact]
    public void ScrollingRecomputesPeakAndDayLevelsFromTheSameSparseLeapYearHistory()
    {
        TrafficHistoryRange range;
        using (var json = JsonDocument.Parse("""
            {"today":"2024-03-05","scopeLabel":"有线","weeks":66,"weeksBack":0,"oldestDate":"2024-02-26","days":[
              {"date":"2024-02-26","totalKiB":0,"uploadKiB":0},
              {"date":"2024-02-27","totalKiB":1,"uploadKiB":0},
              {"date":"2024-02-28","totalKiB":5,"uploadKiB":5},
              {"date":"2024-02-29","totalKiB":999,"uploadKiB":1},
              {"date":"2024-02-29","totalKiB":10,"uploadKiB":4},
              {"date":"2024-02-29","totalKiB":-1,"uploadKiB":0},
              {"date":"2024-03-01","totalKiB":12,"uploadKiB":3},
              {"date":"2024-03-01","totalKiB":15},
              {"date":"2024-03-02","totalKiB":10,"uploadKiB":3},
              {"date":"2024-03-02","totalKiB":20,"uploadKiB":21},
              {"date":"2024-03-03","totalKiB":"0","uploadKiB":0},
              {"date":"2024-03-05","totalKiB":100,"uploadKiB":37},
              {"date":"2024-03-06","totalKiB":1000,"uploadKiB":1}
            ]}
            """))
            range = TrafficHistoryRange.Parse(json.RootElement);

        var latest = range.Window(14, 0);
        var earlier = range.Window(14, 1);
        Assert.Equal(151, latest.TotalKiB);
        Assert.Equal(100, latest.PeakKiB);
        Assert.Equal(-1, latest.LevelFor(latest.Days[^5]));
        Assert.Null(latest.Days[^5].UploadKiB);
        Assert.Equal(37L, latest.Days[^6].UploadKiB);
        Assert.Equal(2, latest.LevelFor(latest.Days.Single(day => day.Date == new DateOnly(2024, 2, 29))));
        Assert.Equal(51, earlier.TotalKiB);
        Assert.Equal(20, earlier.PeakKiB);
        Assert.Equal(new DateOnly(2023, 11, 27), earlier.Days[0].Date);
        Assert.Equal(new DateOnly(2024, 2, 29), earlier.Days[^4].Date);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 5, 0 }, earlier.Days.TakeLast(7).Select(earlier.LevelFor));

        var builder = new CardSnapshotBuilder(new());
        var traffic = JsonSerializer.SerializeToElement(builder.SetTraffic(earlier));
        Assert.Equal(1, traffic.GetProperty("revision").GetInt64());
        Assert.Equal("有线", traffic.GetProperty("scopeLabel").GetString());
        Assert.Equal("2024-03-05", traffic.GetProperty("today").GetString());
        Assert.Equal(14, traffic.GetProperty("weeks").GetInt32());
        Assert.Equal(1, traffic.GetProperty("weeksBack").GetInt32());
        Assert.Equal(38, traffic.GetProperty("maxWeeksBack").GetInt32());
        Assert.Equal(51, traffic.GetProperty("totalKiB").GetDouble());
        Assert.Equal(20, traffic.GetProperty("peakKiB").GetDouble());
        var days = traffic.GetProperty("days").EnumerateArray().ToArray();
        Assert.Equal("2024-02-29", days[^4].GetProperty("date").GetString());
        Assert.Equal(10, days[^4].GetProperty("totalKiB").GetDouble());
        Assert.Equal(98, days.Length);
        Assert.Equal(new long[] { 0, 0, 5, 4 }, days.TakeLast(7).Take(4).Select(day => day.GetProperty("uploadKiB").GetInt64()));
        Assert.Equal(4, days.Count(day => day.TryGetProperty("uploadKiB", out _)));
        Assert.DoesNotContain(days, day => day.TryGetProperty("downloadKiB", out _));
        Assert.True(days[^7].GetProperty("known").GetBoolean());
        Assert.False(days[^1].GetProperty("known").GetBoolean());
        Assert.DoesNotContain(days, day => day.GetProperty("isToday").GetBoolean());
    }

    [Theory]
    [InlineData("10", "null")]
    [InlineData("10", "\"0\"")]
    [InlineData("10", "true")]
    [InlineData("10", "{}")]
    [InlineData("10", "[]")]
    [InlineData("10", "-1")]
    [InlineData("10", "11")]
    [InlineData("10", "0.5")]
    [InlineData("10", "1e400")]
    [InlineData("10", "1e-400")]
    [InlineData("10.5", "1")]
    [InlineData("9007199254740991", "9007199254740990.5")]
    [InlineData("9007199254740990.5", "1")]
    [InlineData("9007199254740992", "0")]
    [InlineData("9007199254740992", "9007199254740992")]
    public void InvalidSplitPreservesTheOriginalTotalAndOmitsUpload(string total, string upload)
    {
        using var json = JsonDocument.Parse($$"""
            {"today":"2026-12-14","weeks":66,"weeksBack":0,"days":[
              {"date":"2026-12-14","totalKiB":{{total}},"uploadKiB":{{upload}}}
            ]}
            """);
        var expected = json.RootElement.GetProperty("days")[0].GetProperty("totalKiB").GetDouble();
        var map = TrafficHistoryRange.Parse(json.RootElement).Window(14, 0);
        Assert.Equal(expected, map.TotalKiB);
        Assert.Equal(expected, map.PeakKiB);
        Assert.Null(map.Days[^7].UploadKiB);
        var traffic = JsonSerializer.SerializeToElement(new CardSnapshotBuilder(new()).SetTraffic(map));
        var days = traffic.GetProperty("days").EnumerateArray().ToArray();
        var today = Assert.Single(days, day => day.GetProperty("isToday").GetBoolean());
        Assert.True(today.GetProperty("known").GetBoolean());
        Assert.Equal(expected, today.GetProperty("totalKiB").GetDouble());
        Assert.All(days, day => Assert.False(day.TryGetProperty("uploadKiB", out _)));
    }

    [Fact]
    public void SafeIntegerLimitIsInclusiveAndInvalidTotalsCannotSupplyUpload()
    {
        using var json = JsonDocument.Parse("""
            {"today":"2026-12-16","weeks":66,"weeksBack":0,"days":[
              {"date":"2026-12-13","totalKiB":9007199254740991,"uploadKiB":9007199254740991},
              {"date":"2026-12-14","totalKiB":1e400,"uploadKiB":0},
              {"date":"2026-12-15","uploadKiB":0},
              {"date":"2026-12-16","totalKiB":10.0,"uploadKiB":3e0},
              {"date":"2026-12-17","totalKiB":100,"uploadKiB":50}
            ]}
            """);
        var traffic = JsonSerializer.SerializeToElement(new CardSnapshotBuilder(new()).SetTraffic(json.RootElement));
        var days = traffic.GetProperty("days").EnumerateArray().TakeLast(8).ToArray();
        Assert.Equal(9_007_199_254_740_991L, days[0].GetProperty("uploadKiB").GetInt64());
        Assert.Equal(3L, days[3].GetProperty("uploadKiB").GetInt64());
        Assert.True(days[4].GetProperty("isFuture").GetBoolean());
        Assert.All(new[] { days[1], days[2], days[4] }, day =>
        {
            Assert.False(day.GetProperty("known").GetBoolean());
            Assert.False(day.TryGetProperty("uploadKiB", out _));
        });
    }

    [Fact]
    public void LegacyResponseStaysAtTwelveWeeksAndBothBuilderOverloadsShareRevision()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            today = "2026-12-15", days = new[]
            {
                new { date = "2025-07-15", totalKiB = 999, uploadKiB = 99 },
                new { date = "2026-12-15", totalKiB = 10, uploadKiB = 2 }
            }
        });
        var range = TrafficHistoryRange.Parse(payload);
        Assert.True(range.Covers(14, 0));
        var fallback = range.Window(14, 20);
        Assert.Equal(12, fallback.Weeks);
        Assert.Equal(0, fallback.WeeksBack);
        Assert.Equal(0, fallback.MaxWeeksBack);
        Assert.Equal(10, fallback.TotalKiB);
        var builder = new CardSnapshotBuilder(new());
        builder.SetTraffic(fallback);
        var projected = JsonSerializer.SerializeToElement(builder.SetTraffic(payload));
        Assert.Equal(2, projected.GetProperty("revision").GetInt64());
        Assert.Equal(12, projected.GetProperty("weeks").GetInt32());
        Assert.Equal(0, projected.GetProperty("weeksBack").GetInt32());
        Assert.Equal(0, projected.GetProperty("maxWeeksBack").GetInt32());
        Assert.Equal(84, projected.GetProperty("days").GetArrayLength());
        Assert.All(projected.GetProperty("days").EnumerateArray(), day => Assert.False(day.TryGetProperty("uploadKiB", out _)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(105, 0)]
    [InlineData(66, -1)]
    [InlineData(66, int.MaxValue)]
    public void InvalidBlockCannotBecomeAnEmptyWindow(int weeks, int weeksBack)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            today = "2026-12-15", weeks, weeksBack, days = Array.Empty<object>()
        });
        Assert.Throws<FormatException>(() => TrafficHistoryRange.Parse(payload));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"today\":\"2026-13-01\",\"days\":[]}")]
    [InlineData("{\"today\":\"2026-10-13\",\"days\":null}")]
    public void InvalidHistoryCannotBeShownAsZeroUsage(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        Assert.Throws<FormatException>(() => TrafficHeatmap.Parse(json.RootElement));
    }
}
