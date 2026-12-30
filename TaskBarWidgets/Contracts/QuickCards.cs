using System.Collections.ObjectModel;

namespace TaskBarWidgets.Contracts;

// Ordinary card IDs are persisted and sent over IPC. Update is a separate surface.
internal static class QuickCards
{
    internal static ReadOnlyCollection<string> Ids { get; } =
        Array.AsReadOnly<string>(["weather", "traffic", "device", "media", "peripheralBattery", "aiUsage", "display"]);

    internal const int MinimumSpeed = 50;
    internal const int DefaultSpeed = 150;
    internal const int MaximumSpeed = 300;
    internal static ReadOnlyCollection<int> FrameRates { get; } =
        Array.AsReadOnly<int>([0, 30, 60, 90, 120, 144, 165, 240]);

    // Restore a complete order before inferring columns for pre-column settings.
    // Explicit assignments always win, including for the peripheral card.
    internal static (List<string> Left, List<string> Right) Layout(
        IEnumerable<string>? savedOrder, IReadOnlyDictionary<string, int>? columns)
    {
        var order = (savedOrder ?? []).Where(Ids.Contains).Concat(Ids).Distinct(StringComparer.Ordinal);
        var left = new List<string>();
        var right = new List<string>();
        var index = 0;
        foreach (var id in order)
        {
            var column = columns?.GetValueOrDefault(id, -1) ?? -1;
            if (column is not (0 or 1)) column = id == "peripheralBattery" ? 1 : index % 2;
            (column == 0 ? left : right).Add(id);
            index++;
        }
        return (left, right);
    }

    internal static Dictionary<string, int> Columns(IEnumerable<string> left, IEnumerable<string> right)
    {
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in left) columns.Add(id, 0);
        foreach (var id in right) columns.Add(id, 1);
        return columns;
    }
}
