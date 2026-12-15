using System.Collections.ObjectModel;

namespace TaskBarWidgets.Contracts;

// IDs, their order and enable keys are persisted and shared with the settings UI.
// Browser is a configurable category, not a music app discovered by SMTC.
internal static class BuiltInPlayers
{
    internal sealed record Player(string Id, string Label)
    {
        internal string Key { get; } = "enable" + Id;
    }

    internal static ReadOnlyCollection<Player> All { get; } = Array.AsReadOnly<Player>(
    [
        new("QQMusic", "QQ 音乐"),
        new("Netease", "网易云音乐"),
        new("Kugou", "酷狗音乐"),
        new("Spotify", "Spotify"),
        new("AppleMusic", "Apple Music"),
        new("Browser", "浏览器"),
    ]);

    internal static ReadOnlyCollection<string> Ids { get; } = Array.AsReadOnly(All.Select(item => item.Id).ToArray());
    internal static ReadOnlyCollection<string> AppIds { get; } = Array.AsReadOnly(Ids.Where(id => id != "Browser").ToArray());
}
