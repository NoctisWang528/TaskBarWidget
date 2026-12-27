namespace TaskBarWidgets.Contracts;

// Canonical descriptions and Segoe Fluent Icons glyphs. The native ring
// consumes the generated table checked by generate-peripheral-glyphs.py.
internal static class PeripheralKinds
{
    private static readonly Dictionary<string, (string Glyph, string Label)> Choices = new(StringComparer.Ordinal)
    {
        ["mouse"] = ("\uE962", "鼠标"),
        ["keyboard"] = ("\uE765", "键盘"),
        ["headset"] = ("\uE7F6", "耳机"),
        ["earbuds"] = ("\uF4C0", "入耳式耳机"),
        ["gamepad"] = ("\uE7FC", "手柄"),
        ["pen"] = ("\uF67B", "手写笔"),
        ["speaker"] = ("\uE7F5", "音箱"),
        ["touchpad"] = ("\uEFA5", "触控板"),
        ["remote"] = ("\uE8AF", "遥控器"),
        ["watch"] = ("\uE917", "手表"),
        ["tablet"] = ("\uE70A", "平板电脑"),
        ["microphone"] = ("\uE720", "麦克风"),
    };

    private const string FallbackGlyph = "\uE950";
    internal static IEnumerable<string> Selectable => Choices.Keys;
    internal static bool IsSelectable(string? kind) => kind is not null && Choices.ContainsKey(kind);
    internal static string Glyph(string kind) => Choices.TryGetValue(kind, out var value) ? value.Glyph : FallbackGlyph;
    internal static string Label(string kind) => Choices.TryGetValue(kind, out var value) ? value.Label : "外设";
}
