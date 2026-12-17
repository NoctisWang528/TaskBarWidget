using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskBarWidgets.UI.Settings;

// The native schema defines the wire keys, defaults, units and bounds. Store
// overrides only, so a restored setting does not keep a private copy of a default.
internal sealed class RingDocument
{
    internal const string Key = "taskbar.status_ring_design";
    internal const string Master = "taskbar.status_ring";
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly JsonObject _root;
    internal JsonArray Items => _root["items"]!.AsArray();
    internal JsonObject this[int index] => Items[index]!.AsObject();
    internal int Count => Items.Count;
    internal int Spacing { get => _root["spacing"]?.GetValue<int>() ?? 2; set => _root["spacing"] = value; }
    internal static string Encode(JsonObject data) => data.ToJsonString(Compact);
    internal string Encode() => Encode(_root);
    internal static JsonObject Field(string key) => RingPreview.Schema["fields"]![key]!.AsObject();
    internal static JsonArray Metrics => RingPreview.Schema["metrics"]!.AsArray();

    internal RingDocument(string json)
    {
        _root = string.IsNullOrEmpty(json) ? new JsonObject { ["v"] = 1, ["items"] = new JsonArray(new JsonObject()) }
            : JsonNode.Parse(json)!.AsObject();
    }
    internal static T Get<T>(JsonObject item, string key) => (item[key] ?? Field(key)["default"])!.GetValue<T>();
    internal static void Set(JsonObject item, string key, JsonNode value)
    {
        if (JsonNode.DeepEquals(value, Field(key)["default"])) item.Remove(key);
        else item[key] = value;
    }
    internal string Name(int index) => Get<string>(this[index], "name").Trim() is { Length: > 0 } name ? name :
        index == 0 ? "主状态环" : $"状态环 {index + 1}";
    internal bool Enabled(int index) => Get<bool>(this[index], "enabled");
    internal int VisibleCount => Enumerable.Range(0, Count).Count(Enabled);
    internal void Move(int from, int to)
    {
        var item = this[from];
        Items.RemoveAt(from);
        Items.Insert(to, item);
    }
    internal static string Single(JsonObject design)
    {
        // The editing canvas also previews a temporarily disabled instance.
        var copy = design.DeepClone().AsObject();
        copy.Remove("enabled");
        return new JsonObject { ["v"] = 1, ["items"] = new JsonArray(copy) }.ToJsonString(Compact);
    }
}
