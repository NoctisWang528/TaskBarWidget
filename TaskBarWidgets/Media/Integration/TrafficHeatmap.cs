using System.Globalization;
using System.Text.Json;

namespace TaskBarWidgets.Media.Integration;

internal readonly record struct TrafficUsage(double TotalKiB)
{
    internal long? UploadKiB { get; private init; }

    internal static TrafficUsage? Parse(JsonElement day, bool extended)
    {
        if (!day.TryGetProperty("totalKiB", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out var total) || !double.IsFinite(total) || total < 0) return null;

        // Direction is optional. An invalid split must never discard a usable total.
        if (extended && day.TryGetProperty("uploadKiB", out var up) && TrySafeKiB(value, out var exactTotal) &&
            TrySafeKiB(up, out var sent) && sent <= exactTotal)
            return new TrafficUsage(total) { UploadKiB = sent };
        return new TrafficUsage(total);
    }

    private static bool TrySafeKiB(JsonElement value, out long kib)
    {
        kib = 0;
        // Parse integers directly, including whole values written as 10.0 or 1e1.
        // Going through double could round a fractional KiB into a valid split.
        return value.ValueKind == JsonValueKind.Number &&
            (value.TryGetInt64(out kib) || long.TryParse(value.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out kib)) &&
            kib is >= 0 and <= 9_007_199_254_740_991L;
    }
}

internal readonly record struct TrafficHeatmapDay(DateOnly Date, int Week, int Weekday, TrafficUsage? Usage, bool IsFuture)
{
    internal double? TotalKiB => Usage?.TotalKiB;
    internal long? UploadKiB => Usage?.UploadKiB;
    internal string Description => $"{Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} · {(IsFuture ? "未来日期" : TotalKiB is { } total ? TrafficHeatmap.FormatUsage(total) : "没有记录")}";
}

internal sealed record TrafficHeatmap(DateOnly Today, string ScopeLabel, IReadOnlyList<TrafficHeatmapDay> Days,
    int WeeksBack, int MaxWeeksBack, double TotalKiB, double PeakKiB)
{
    internal const int LegacyWeeks = 12;
    internal int Weeks => Days.Count / 7;

    // Relative to the visible window; future, unknown and recorded zero
    // remain separate from the four positive bands used by token-monitor.
    internal int LevelFor(TrafficHeatmapDay day)
    {
        if (day.IsFuture) return -1;
        if (day.TotalKiB is not { } total) return 0;
        if (total <= 0) return 1;
        var ratio = PeakKiB > 0 ? total / PeakKiB : 0;
        return ratio >= .75 ? 5 : ratio >= .50 ? 4 : ratio >= .25 ? 3 : 2;
    }

    internal static TrafficHeatmap Parse(JsonElement payload) =>
        TrafficHistoryRange.Parse(payload).Window(LegacyWeeks, 0);

    internal static TrafficHeatmap Create(DateOnly today, IReadOnlyDictionary<DateOnly, TrafficUsage>? usage = null, string scopeLabel = "当前监测范围") =>
        CreateWindow(today, usage, scopeLabel, LegacyWeeks, 0, 0);

    internal static TrafficHeatmap CreateWindow(DateOnly today, IReadOnlyDictionary<DateOnly, TrafficUsage>? usage,
        string scopeLabel, int weeks, int weeksBack, int maxWeeksBack)
    {
        var start = DateOnly.FromDayNumber((today.DayNumber / 7 - weeksBack - weeks + 1) * 7);
        var days = new TrafficHeatmapDay[weeks * 7];
        double sum = 0, peak = 0;
        for (var index = 0; index < days.Length; index++)
        {
            var date = start.AddDays(index);
            var future = date > today;
            TrafficUsage? day = null;
            if (!future && usage is not null && usage.TryGetValue(date, out var recorded) &&
                double.IsFinite(recorded.TotalKiB) && recorded.TotalKiB >= 0)
            {
                day = recorded;
                sum += recorded.TotalKiB;
                peak = Math.Max(peak, recorded.TotalKiB);
            }
            days[index] = new(date, index / 7, index % 7, day, future);
        }
        return new(today, scopeLabel, days, weeksBack, maxWeeksBack, sum, peak);
    }

    internal static string FormatUsage(double totalKiB) => totalKiB switch
    {
        > 0 and < 10.24 => "<0.01 MB",
        >= 1024 * 1024 => $"{totalKiB / (1024 * 1024):0.##} GB",
        _ => $"{totalKiB / 1024:0.##} MB"
    };
}

// Week offsets count backwards from the week containing Today. The returned
// block and the scrollable history have independent bounds.
internal sealed class TrafficHistoryRange
{
    private const int YearWeeks = 52;
    private const int MaxBlockWeeks = 104; // Native TrafficHistorySnapshot::ParseWindow
    private readonly DateOnly _today;
    private readonly string _scopeLabel;
    private readonly Dictionary<DateOnly, TrafficUsage> _usage;
    private readonly int _weeks;
    private readonly int _weeksBack;
    private readonly int _historyWeeks;

    private TrafficHistoryRange(DateOnly today, string scopeLabel, Dictionary<DateOnly, TrafficUsage> usage,
        int weeks, int weeksBack, int historyWeeks)
    {
        _today = today;
        _scopeLabel = scopeLabel;
        _usage = usage;
        _weeks = weeks;
        _weeksBack = weeksBack;
        _historyWeeks = historyWeeks;
    }

    internal static TrafficHistoryRange Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("today", out var todayValue) || !TryDate(todayValue, out var today) ||
            !payload.TryGetProperty("days", out var dayValues) || dayValues.ValueKind != JsonValueKind.Array)
            throw new FormatException("流量历史格式无效");

        // DateOnly day zero is a Monday, so week indices stay continuous across years.
        var currentWeek = today.DayNumber / 7;
        var weeks = TrafficHeatmap.LegacyWeeks;
        var weeksBack = 0;
        var oldest = today;
        var extended = payload.TryGetProperty("weeks", out var width);
        var hasOffset = payload.TryGetProperty("weeksBack", out var offset);
        if (extended != hasOffset || (extended &&
            (width.ValueKind != JsonValueKind.Number || !width.TryGetInt32(out weeks) || weeks is < 1 or > MaxBlockWeeks ||
             offset.ValueKind != JsonValueKind.Number || !offset.TryGetInt32(out weeksBack) || weeksBack < 0)))
            throw new FormatException("流量历史周范围无效");

        if (weeksBack > currentWeek + 1 - weeks || (currentWeek - weeksBack) * 7 + 6 > DateOnly.MaxValue.DayNumber)
            throw new FormatException("流量历史超出日期范围");

        if (extended && payload.TryGetProperty("oldestDate", out var first) && first.ValueKind != JsonValueKind.Null &&
            (!TryDate(first, out oldest) || oldest > today))
            throw new FormatException("流量历史起始日期无效");

        var usage = new Dictionary<DateOnly, TrafficUsage>();
        foreach (var value in dayValues.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("date", out var dateValue) ||
                !TryDate(dateValue, out var date) || date > today) continue;
            var back = currentWeek - date.DayNumber / 7;
            if (back < weeksBack || back >= weeksBack + weeks || TrafficUsage.Parse(value, extended) is not { } day)
                continue;
            usage[date] = day; // A later valid total replaces the entire row, including any previous split.
            if (date < oldest) oldest = date;
        }

        var scope = payload.TryGetProperty("scopeLabel", out var scopeValue) && scopeValue.ValueKind == JsonValueKind.String
            ? scopeValue.GetString() : null;
        var historyWeeks = extended ? Math.Max(YearWeeks, currentWeek - oldest.DayNumber / 7 + 1) : TrafficHeatmap.LegacyWeeks;
        return new(today, string.IsNullOrWhiteSpace(scope) ? "当前监测范围" : scope, usage, weeks, weeksBack, historyWeeks);
    }

    private static bool TryDate(JsonElement value, out DateOnly date)
    {
        date = default;
        return value.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private (int Weeks, int Back, int MaxBack) Normalize(int weeks, int weeksBack)
    {
        if (_historyWeeks == TrafficHeatmap.LegacyWeeks) return (TrafficHeatmap.LegacyWeeks, 0, 0);
        weeks = Math.Clamp(weeks, 1, YearWeeks);
        var maxBack = _historyWeeks - weeks;
        return (weeks, Math.Clamp(weeksBack, 0, maxBack), maxBack);
    }

    private bool Contains(int weeks, int back) => back >= _weeksBack && back + weeks <= _weeksBack + _weeks;

    internal bool Covers(int weeks, int weeksBack)
    {
        var window = Normalize(weeks, weeksBack);
        return Contains(window.Weeks, window.Back);
    }

    internal TrafficHeatmap Window(int weeks, int weeksBack)
    {
        var window = Normalize(weeks, weeksBack);
        if (!Contains(window.Weeks, window.Back))
            throw new InvalidOperationException("请求的流量窗口超出已获取的历史范围。");
        return TrafficHeatmap.CreateWindow(_today, _usage, _scopeLabel, window.Weeks, window.Back, window.MaxBack);
    }
}
