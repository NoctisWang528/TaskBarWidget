namespace TaskBarWidgets.UI.Settings;

internal static class ReorderSequence
{
    // WinUI can coalesce all movement before release. The terminal sample
    // uses exactly the same threshold as an intermediate pointer event.
    public static bool IsDrag(double dx, double dy) => dx * dx + dy * dy >= 6 * 6;

    // Gaps are measured in the arranged, pre-removal list. A source from
    // another lane has index -1. Preview and commit use the same adjustment.
    public static int InsertionIndex(int sourceIndex, int gap, int count)
    {
        gap = Math.Clamp(gap, 0, count);
        return sourceIndex >= 0 && sourceIndex < gap ? gap - 1 : gap;
    }

    public static string[] MoveToGap(IReadOnlyList<string> order, string id, int gap)
    {
        var result = order.ToList();
        var source = result.IndexOf(id);
        if (source < 0) return result.ToArray();
        var insertion = InsertionIndex(source, gap, result.Count);
        result.RemoveAt(source);
        result.Insert(insertion, id);
        return result.ToArray();
    }

    // Scrolling depends on elapsed time and distance into the edge band,
    // independent of how frequently the mouse reports movement.
    public static double EdgeDelta(double position, double size, double band, double seconds)
    {
        if (size <= 0 || band <= 0 || seconds <= 0 || position < 0 || position > size) return 0;
        var edge = Math.Min(position, size - position);
        var depth = 1 - edge / Math.Min(size / 2, band);
        if (depth <= 0) return 0;
        var distance = 760 * depth * depth * Math.Min(seconds, .05);
        return position < size / 2 ? -distance : distance;
    }
}
