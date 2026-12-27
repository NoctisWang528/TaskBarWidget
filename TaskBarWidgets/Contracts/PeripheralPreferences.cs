namespace TaskBarWidgets.Contracts;

// Shared by the settings editor and Media. An icon is a presentation choice,
// never a source of identity or a reason to open a device.
internal static class PeripheralPreferences
{
    internal static bool IsValidId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static Dictionary<string, string> NormalizeIcons(
        IEnumerable<KeyValuePair<string, string>>? icons, Func<string, string>? canonicalId = null)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (icons is null) return result;
        // A saved choice on the surviving identity always wins. Otherwise the
        // lowest old ID wins independently of JSON property or discovery order.
        foreach (var (key, kind) in icons.Where(pair => IsValidId(pair.Key) && PeripheralKinds.IsSelectable(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var id = canonicalId?.Invoke(key) ?? key;
            if (!IsValidId(id)) continue;
            if (result.ContainsKey(id))
            {
                if (key == id) result[id] = kind;
            }
            else if (result.Count < 256) result.Add(id, kind);
        }
        return result;
    }
}
