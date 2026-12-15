using System.Text.Json;

namespace TaskBarWidgets.Media.Integration;

// Owned by Media's dispatcher. One chunk covers a full year of single-week
// moves without another trip to the monitor. Only the viewport enters a card frame.
internal sealed class CardTrafficHistory(Func<JsonElement?, CancellationToken, Task<JsonElement>> read)
{
    private const int ChunkWeeks = 66;
    private TrafficHistoryRange? _cache;
    private long _generation;
    private long _request;
    private int _width = TrafficHeatmap.LegacyWeeks;
    private int _offset;
    private bool _extended;
    internal bool Loading { get; private set; }

    internal async Task<TrafficHeatmap> ReadAsync(long generation, JsonElement? command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_generation != generation)
        {
            _generation = generation;
            _cache = null;
            _extended = false;
            _width = TrafficHeatmap.LegacyWeeks;
            _offset = 0;
        }

        // A scheduled refresh keeps the chosen viewport. Older clients issue an
        // empty command and still receive the original twelve-week projection.
        var extended = _extended;
        var width = _width;
        var offset = _offset;
        var browse = false;
        if (command is { } args)
        {
            extended = args.TryGetProperty("weeks", out var weeks);
            width = extended ? ReadNumber(weeks, 1, 52) : TrafficHeatmap.LegacyWeeks;
            offset = extended && args.TryGetProperty("weeksBack", out var back) ? ReadNumber(back, 0, int.MaxValue) : 0;
            browse = extended && args.TryGetProperty("browse", out var flag) && flag.ValueKind == JsonValueKind.True;
            // Negotiation is valid even if the first data read times out.
            // A periodic retry must still ask for the scrollable calendar.
            if (extended != _extended)
            {
                _cache = null;
                _extended = extended;
                _width = width;
                _offset = offset;
            }
        }

        var sequence = ++_request;
        Loading = true;
        try
        {
            var range = _cache;
            if (!browse || !_extended || range is null || !range.Covers(width, offset))
            {
                // Center misses between older and newer weeks to avoid thrashing
                // when a wheel reverses at a chunk boundary.
                JsonElement? query = extended ? JsonSerializer.SerializeToElement(new
                {
                    weeks = ChunkWeeks,
                    weeksBack = Math.Max(0, offset - (ChunkWeeks - width) / 2)
                }) : null;
                var response = await read(query, token);
                token.ThrowIfCancellationRequested();
                if (sequence != _request) throw new OperationCanceledException("已切换流量日期。");
                range = TrafficHistoryRange.Parse(response);
            }
            var view = range.Window(width, offset);
            _cache = range;
            _width = width;
            _offset = view.WeeksBack;
            _extended = extended;
            return view;
        }
        finally
        {
            if (sequence == _request) Loading = false;
        }
    }

    private static int ReadNumber(JsonElement value, int min, int max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max
            ? n : throw new ArgumentException("流量历史周范围无效。");
}
