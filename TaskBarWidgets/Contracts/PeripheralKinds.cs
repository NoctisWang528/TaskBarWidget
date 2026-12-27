namespace TaskBarWidgets.Contracts;

// Canonical descriptions and Segoe Fluent Icons glyphs. The native ring
// consumes the generated table checked by generate-peripheral-glyphs.py.
internal static class PeripheralKinds
{
    internal static string Glyph(string kind) => Describe(kind).Glyph;
    internal static string Label(string kind) => Describe(kind).Label;

    private static (string Glyph, string Label) Describe(string kind) => kind switch
    {
        "mouse" => ("\uE962", "鼠标"),
        "keyboard" => ("\uE765", "键盘"),
        "headset" => ("\uE7F6", "耳机"),
        "earbuds" => ("\uF4C0", "入耳式耳机"),
        "gamepad" => ("\uE7FC", "手柄"),
        "pen" => ("\uF67B", "手写笔"),
        "speaker" => ("\uE7F5", "音箱"),
        "touchpad" => ("\uEFA5", "触控板"),
        "remote" => ("\uE8AF", "遥控器"),
        "watch" => ("\uE917", "手表"),
        "tablet" => ("\uE70A", "平板电脑"),
        "microphone" => ("\uE720", "麦克风"),
        _ => ("\uE950", "外设")
    };
}
