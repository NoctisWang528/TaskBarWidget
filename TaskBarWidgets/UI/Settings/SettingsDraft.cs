using System.Text.Json;
using System.Text.Json.Nodes;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.UI.Settings;

// Save acknowledgements only retire the submitted revision, never later edits.
internal sealed class SettingsDraft
{
    private readonly Dictionary<string, JsonNode?> _base = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _revisions = new(StringComparer.Ordinal);
    private long _revision;
    private readonly Dictionary<string, string> _peripheralAliases = new(StringComparer.Ordinal);
    // A null value is an explicit return to automatic, even if Pending is now empty.
    private readonly record struct PeripheralEdit(long Revision, JsonValue? Value, long Migrated = 0);
    private readonly Dictionary<(string Map, string Id), PeripheralEdit> _peripheralEdits = new();
    private long _lastPeripheralSave;

    internal string PeripheralId(string id)
    {
        if (!_peripheralAliases.ContainsKey(id)) return id;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = id;
        while (_peripheralAliases.TryGetValue(current, out var canonical))
        {
            if (!visited.Add(current)) return id;
            current = canonical;
        }
        return current;
    }

    internal void SetPeripheralAliases(JsonObject snapshot)
    {
        if (snapshot["version"]?.ToString() != "2" || snapshot["aliases"] is not JsonObject aliases) return;
        if (snapshot["forgottenIds"] is JsonArray forgotten && _peripheralAliases.Count != 0)
        {
            var released = forgotten.OfType<JsonValue>().Select(value => value.ToString())
                .Where(ValidPeripheralId).ToHashSet(StringComparer.Ordinal);
            foreach (var (from, to) in _peripheralAliases.ToArray())
                if ((released.Contains(from) || released.Contains(to)) && aliases[from]?.ToString() != to)
                    _peripheralAliases.Remove(from);
        }
        List<string>? targets = null;
        foreach (var pair in aliases)
            if (ValidPeripheralId(pair.Key) && pair.Value is JsonValue value && value.TryGetValue<string>(out var id) &&
                ValidPeripheralId(id) && pair.Key != id && _peripheralAliases.GetValueOrDefault(pair.Key) != id)
            {
                _peripheralAliases[pair.Key] = id;
                (targets ??= []).Add(id);
            }
        if (targets is null) return;
        if (_base.TryGetValue("peripheralBattery", out var saved))
            _base["peripheralBattery"] = NormalizePeripheral(saved);
        if (!Pending.ContainsKey("peripheralBattery") && _peripheralEdits.Count == 0) return;

        // Preserve edit order across successive merges. Even a clear on the retained ID
        // must survive a pre-merge acknowledgement that still contains an old icon.
        var merged = targets.Select(PeripheralId).ToHashSet(StringComparer.Ordinal);
        var edits = _peripheralEdits.OrderBy(pair => pair.Value.Revision).ToArray();
        _peripheralEdits.Clear();
        foreach (var (key, edit) in edits)
        {
            var id = PeripheralId(key.Id);
            _peripheralEdits[(key.Map, id)] = merged.Contains(id) ? edit with { Migrated = _revision + 1 } : edit;
        }
        // Collapse legacy keys before replaying removals on their retained IDs.
        SetNode("peripheralBattery", NormalizePeripheral(Current("peripheralBattery")));
    }

    internal static bool ValidPeripheralId(string? id) => PeripheralPreferences.IsValidId(id);

    private JsonNode? NormalizePeripheral(JsonNode? node, bool includeEdits = false)
    {
        if (node is not JsonObject values) return node?.DeepClone();
        var result = (JsonObject)values.DeepClone();
        if (includeEdits)
        {
            foreach (var (key, edit) in _peripheralEdits)
            {
                var map = result[key.Map] as JsonObject ?? new JsonObject();
                if (edit.Value is null) map.Remove(key.Id);
                else map[key.Id] = edit.Value.DeepClone();
                if (map.Parent is null) result[key.Map] = map;
            }
        }
        PeripheralSettingsDraft.NormalizeInPlace(result, PeripheralId);
        // Clearing the first override must restore a legacy draft's original shape.
        if (includeEdits && result["iconOverrides"] is JsonObject { Count: 0 } &&
            (_base.GetValueOrDefault("peripheralBattery") as JsonObject)?["iconOverrides"] is null)
        {
            result.Remove("iconOverrides");
            if (result.Count == 0 && !_base.ContainsKey("peripheralBattery")) return null;
        }
        return result;
    }

    internal void SetPeripheralEdit(string map, string id, JsonValue? value)
    {
        if (UpdatingControls) return;
        _peripheralEdits[(map, PeripheralId(id))] = new(_revision + 1, value);
        SetNode("peripheralBattery", Current("peripheralBattery") as JsonObject ?? new JsonObject());
    }

    internal IEnumerable<string> PeripheralOrder =>
        ((Current("peripheralBattery") as JsonObject)?["order"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var id) ? id : "").Where(id => id.Length > 0);

    internal T PeripheralValue<T>(string key, T fallback, string? id = null)
    {
        var node = (Current("peripheralBattery") as JsonObject)?[key];
        if (id is not null) node = (node as JsonObject)?[PeripheralId(id)];
        return node is JsonValue value && value.TryGetValue<T>(out var result) ? result : fallback;
    }

    public Dictionary<string, JsonNode?> Pending { get; } = new(StringComparer.Ordinal);
    internal bool UpdatingControls { get; set; }
    public IEnumerable<string> Keys => _base.Keys;
    private JsonNode? Current(string key) => Pending.TryGetValue(key, out var draft) ? draft : _base.GetValueOrDefault(key);
    public JsonNode? Get(string key) => Current(key)?.DeepClone();
    public JsonNode? GetSaved(string key) => _base.GetValueOrDefault(key)?.DeepClone();
    public bool Bool(string key, bool fallback = false) => Get(key) is JsonValue value && value.TryGetValue<bool>(out var result) ? result : fallback;
    public double Number(string key, double fallback = 0) => double.TryParse(Get(key)?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
    public double SavedNumber(string key, double fallback = 0) => double.TryParse(GetSaved(key)?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
    public string Text(string key, string fallback = "") => Get(key)?.ToString() ?? fallback;
    public void Set(string key, object? value) => SetNode(key, JsonSerializer.SerializeToNode(value));
    public void SetNode(string key, JsonNode? value)
    {
        if (UpdatingControls) return;
        if (key == "peripheralBattery") value = NormalizePeripheral(value, includeEdits: true);
        _revisions[key] = ++_revision;
        if (JsonNode.DeepEquals(_base.GetValueOrDefault(key), value)) Pending.Remove(key);
        else Pending[key] = key == "peripheralBattery" ? value : value?.DeepClone();
    }
    // A native schema can temporarily omit an unplugged device. Keep its edits
    // pending for close confirmation and reconnection, outside the native patch.
    internal Func<string, string>? TaskbarPeripheralId { get; set; }
    private bool MissingModuleKey(string key) => key.StartsWith("items." + DisplayModule.PeripheralPrefix, StringComparison.Ordinal) && !_base.ContainsKey(key);
    internal bool HasMissingModuleEdits => Pending.Keys.Any(MissingModuleKey);
    internal bool HasSavableEdits => Pending.Keys.Any(key => !MissingModuleKey(key));
    internal Action? ModuleEditsRestored { get; set; }
    public SaveSnapshot Capture()
    {
        var patch = Pending.Where(pair => !MissingModuleKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone(), StringComparer.Ordinal);
        // Selecting the original mode removes it from Pending. Send it with a pending
        // color anyway so that a quick switch back to System is not read as Custom.
        if (patch.ContainsKey("foregroundColor") && Get("foregroundColorMode") is { } mode)
            patch["foregroundColorMode"] = mode;
        return new(_revision, patch);
    }

    private void RebindModuleEdits(Dictionary<string, JsonNode?> edits)
    {
        if (TaskbarPeripheralId is null) return;
        const string prefix = "items." + DisplayModule.PeripheralPrefix;
        foreach (var key in edits.Keys.Where(MissingModuleKey).ToArray())
        {
            var end = key.IndexOf('.', prefix.Length);
            if (end < 0 || !ValidPeripheralId(key[prefix.Length..end])) continue;
            var retained = prefix + TaskbarPeripheralId(key[prefix.Length..end]) + key[end..];
            if (!_base.ContainsKey(retained)) continue;
            // Match native alias merging. In particular an explicit empty label is significant.
            var value = edits[key];
            edits.Remove(key);
            if (edits.TryAdd(retained, value)) continue;
            if (key.EndsWith(".show", StringComparison.Ordinal) && value?.GetValue<bool>() == true)
                edits[retained] = value;
            if (key.EndsWith(".order", StringComparison.Ordinal) && (int)value! < (int)edits[retained]!)
                edits[retained] = value;
        }
    }

    // A missing override may have lost to a retained ID. Clearing an old ID
    // can even leave the submitted and returned maps identical (only the survivor).
    internal bool NeedsPeripheralAliasCheck(SaveSnapshot saved, JsonObject reply) =>
        saved.Values.ContainsKey("peripheralBattery") && reply["peripheralBattery"] is JsonObject peripheral &&
        peripheral["iconOverrides"] is JsonObject { Count: > 0 } icons &&
        _peripheralEdits.Any(pair => pair.Key.Map == "iconOverrides" &&
            (pair.Value.Value is null || !icons.ContainsKey(pair.Key.Id)));

    private void RetirePeripheralEdits(SaveSnapshot? saved, Dictionary<string, JsonNode?> newer)
    {
        if (saved is null) { _peripheralEdits.Clear(); return; }
        var submitted = saved.Values.GetValueOrDefault("peripheralBattery") as JsonObject;
        var confirmed = _base.GetValueOrDefault("peripheralBattery") as JsonObject;
        foreach (var (key, edit) in _peripheralEdits.ToArray())
        {
            if (Math.Max(edit.Revision, edit.Migrated) > saved.Revision) continue;
            // Media may resolve an old ID before WinUI receives the next alias snapshot.
            // An inherited icon on a cleared ID is not confirmation of automatic mode.
            // Replay the clear against the canonical map, without resending the old key.
            if (edit.Value is null && submitted?[key.Map] is JsonObject sent && !sent.ContainsKey(key.Id) &&
                confirmed?[key.Map] is JsonObject accepted && accepted[key.Id] is { } inherited &&
                sent.Any(pair => !accepted.ContainsKey(pair.Key) && JsonNode.DeepEquals(pair.Value, inherited)))
            {
                newer.TryAdd("peripheralBattery", confirmed.DeepClone());
                continue;
            }
            _peripheralEdits.Remove(key);
        }
    }

    private void RebasePeripheralEdits(Dictionary<string, JsonNode?> newer)
    {
        if (!newer.TryGetValue("peripheralBattery", out var current) ||
            _base.GetValueOrDefault("peripheralBattery") is not JsonObject confirmed) return;
        if (current is not JsonObject pending)
        {
            // The first override was reverted before an older save created this section.
            if (_peripheralEdits.Count > 0) newer["peripheralBattery"] = confirmed;
            return;
        }
        // Start both maps from the acknowledgement, then replay only surviving device edits.
        foreach (var map in new[] { "cardVisibility", "iconOverrides" })
            if (confirmed.TryGetPropertyValue(map, out var entries)) pending[map] = entries?.DeepClone();
            else pending.Remove(map);
    }

    public void Readback(IEnumerable<KeyValuePair<string, JsonNode?>> values, SaveSnapshot? saved = null, bool preservePending = false)
    {
        var newer = saved is null ? new Dictionary<string, JsonNode?>() : _revisions
            .Where(pair => pair.Value > saved.Revision).ToDictionary(pair => pair.Key, pair => Get(pair.Key), StringComparer.Ordinal);
        foreach (var pair in Pending)
            if (preservePending || (saved is not null && MissingModuleKey(pair.Key) && !saved.Values.ContainsKey(pair.Key)))
                newer.TryAdd(pair.Key, pair.Value?.DeepClone());
        // An older reply must not restore a device preference already cleared by a later save.
        var keepPeripheral = saved is not null && saved.Revision < _lastPeripheralSave
            ? _base.GetValueOrDefault("peripheralBattery") : null;
        if (saved is null) _lastPeripheralSave = 0;
        else if (!preservePending && saved.Values.ContainsKey("peripheralBattery"))
            _lastPeripheralSave = Math.Max(_lastPeripheralSave, saved.Revision);
        var hadMissingEdits = HasMissingModuleEdits;
        _base.Clear();
        foreach (var pair in values) _base[pair.Key] = pair.Key == "peripheralBattery" ? NormalizePeripheral(pair.Value) : pair.Value?.DeepClone();
        if (keepPeripheral is not null) _base["peripheralBattery"] = keepPeripheral;
        if (!(preservePending && Pending.ContainsKey("peripheralBattery")))
            RetirePeripheralEdits(saved, newer);
        RebasePeripheralEdits(newer);
        RebindModuleEdits(newer);
        Pending.Clear();
        foreach (var pair in newer) SetNode(pair.Key, pair.Value);
        if (hadMissingEdits && HasSavableEdits) ModuleEditsRestored?.Invoke();
    }
    internal sealed record SaveSnapshot(long Revision, Dictionary<string, JsonNode?> Values);
}

internal sealed record DisplayModule(string Id, string Name, string Sample, bool DoubleLineExclusive = false,
    string? LocalBatterySource = null, bool BatteryPresent = false)
{
    internal const string PeripheralPrefix = "builtin_peripheral_";
    internal bool IsBattery => LocalBatterySource is not null || DeviceId is not null;
    internal string? DeviceId => Id.StartsWith(PeripheralPrefix, StringComparison.Ordinal) && SettingsDraft.ValidPeripheralId(Id[PeripheralPrefix.Length..])
        ? Id[PeripheralPrefix.Length..] : null;
}

internal sealed record PeripheralModuleChoice(string Id, string Name, bool Detected, bool InUse, bool Disconnected, bool Local = false)
{
    public bool Available => Detected && !InUse;
    public string DisplayName => Name + (!Detected ? "（未检测到）" : Disconnected ? "（已断开）" : "");
    public string Title => "外设电量 · " + DisplayName;
}

// All peripheral edits use the existing revisioned, global Apply draft.
internal sealed class PeripheralSettingsDraft(SettingsDraft draft)
{
    internal static void NormalizeInPlace(JsonObject values, Func<string, string> canonicalId)
    {
        if (values["order"] is JsonArray order)
            values["order"] = JsonSerializer.SerializeToNode(order.OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var id) ? id : "")
                .Where(id => id.Length > 0).Select(canonicalId).Distinct(StringComparer.Ordinal).ToArray());
        if (values["cardVisibility"] is JsonObject visibility)
        {
            var merged = new JsonObject();
            foreach (var group in visibility.Where(pair => pair.Value is JsonValue value && value.TryGetValue<bool>(out _))
                .GroupBy(pair => canonicalId(pair.Key), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                // Explicit canonical wins; otherwise any explicit false wins.
                merged[group.Key] = visibility[group.Key] is JsonValue value && value.TryGetValue<bool>(out var enabled)
                    ? enabled : group.All(pair => pair.Value!.GetValue<bool>());
            }
            values["cardVisibility"] = merged;
        }
        if (!values.ContainsKey("iconOverrides")) return;
        var icons = (values["iconOverrides"] as JsonObject)?.Select(pair =>
            KeyValuePair.Create(pair.Key, pair.Value is JsonValue value && value.TryGetValue<string>(out var kind) ? kind : ""));
        values["iconOverrides"] = JsonSerializer.SerializeToNode(PeripheralPreferences.NormalizeIcons(icons, canonicalId));
    }

    // Polling charge/state changes must not reload the taskbar editor's schema.
    public static string InventoryKey(JsonObject snapshot) => JsonSerializer.Serialize(new
    {
        Aliases = (snapshot["aliases"] as JsonObject ?? new JsonObject())
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new { pair.Key, Value = pair.Value?.ToString() }).ToArray(),
        Devices = (snapshot["devices"] as JsonArray ?? []).OfType<JsonObject>()
            .OrderBy(device => device["id"]?.ToString(), StringComparer.Ordinal)
            .Select(device => new
            {
                Id = device["id"]?.ToString(), Name = device["name"]?.ToString(), Kind = device["kind"]?.ToString(),
                History = device["isHistory"]?.ToString() == "true",
                Roles = (device["batteries"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(battery => battery["role"]?.ToString()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            }).ToArray()
    });
    public JsonObject Values => draft.Get("peripheralBattery") as JsonObject ?? new JsonObject();
    public bool Bool(string key) => draft.PeripheralValue(key, false);
    public string Mode => draft.PeripheralValue("mode", "compact") == "detailed" ? "detailed" : "compact";
    public void Set(string key, object value)
    {
        var values = Values;
        values[key] = JsonSerializer.SerializeToNode(value);
        draft.SetNode("peripheralBattery", values);
    }
    public bool Visible(string id, bool fallback) => draft.PeripheralValue("cardVisibility", fallback, id);
    public void SetVisible(string id, bool visible) => draft.SetPeripheralEdit("cardVisibility", id, JsonValue.Create(visible));
    public string? Icon(string id) => draft.PeripheralValue<string?>("iconOverrides", null, id);
    public void SetIcon(string id, string? kind)
    {
        if (!SettingsDraft.ValidPeripheralId(id)) return;
        if (string.IsNullOrEmpty(kind)) kind = null;
        else if (!PeripheralKinds.IsSelectable(kind)) return;
        draft.SetPeripheralEdit("iconOverrides", id, JsonValue.Create(kind));
    }
    public string[] Order(IEnumerable<string> inventory) =>
        draft.PeripheralOrder.Concat(inventory).Select(draft.PeripheralId).Distinct(StringComparer.Ordinal).ToArray();
    public void Reorder(IReadOnlyList<string> visibleOrder, string id, int gap)
    {
        visibleOrder = visibleOrder.Select(draft.PeripheralId).Distinct(StringComparer.Ordinal).ToArray();
        var moved = ReorderSequence.MoveToGap(visibleOrder, draft.PeripheralId(id), gap);
        // Keep remembered positions for devices missing from the current inventory.
        var full = Order(visibleOrder);
        var visible = visibleOrder.ToHashSet(StringComparer.Ordinal);
        var index = 0;
        Set("order", full.Select(item => visible.Contains(item) ? moved[index++] : item).ToArray());
    }
}
internal sealed record DisplayColumn(DisplayModule? Upper, DisplayModule? Lower, DisplayModule? FullHeight = null);

internal sealed class ModuleLayout(SettingsDraft draft, IReadOnlyList<DisplayModule> modules)
{
    public IReadOnlyList<DisplayModule> Modules => modules;
    public bool SingleRow => draft.Bool("taskbar.horizontal_arrange");
    // Native descriptors are in item-key order. This first label supplies the
    // shared color even when its own module is hidden or reordered.
    public string? SharedColorKey => modules.Count == 0 || draft.Bool("taskbar.specify_each_item_color")
        ? null : Key(modules[0].Id, "labelColor");
    public string Key(string id, string property) => $"items.{id}.{property}";
    public bool Enabled(string id) => draft.Bool(Key(id, "show"));
    public int Row(string id) => SingleRow ? 0 : (int)draft.Number(Key(id, "row"));
    public List<DisplayModule> Ordered() => modules.OrderBy(item => draft.Number(Key(item.Id, "order"))).ToList();
    public List<DisplayModule> InRow(int row) => Ordered().Where(item => Enabled(item.Id) && Row(item.Id) == row).ToList();
    // The pool is an action, never an item in Modules or a key in the native layout.
    public List<PeripheralModuleChoice> PeripheralChoices(IReadOnlySet<string>? inventory, Func<string, string> canonical,
        IReadOnlySet<string>? disconnected = null)
    {
        var devices = Ordered().Where(item => item.DeviceId is not null).ToList();
        var used = devices.Where(item => Enabled(item.Id)).Select(item => canonical(item.DeviceId!)).ToHashSet(StringComparer.Ordinal);
        var choices = devices.GroupBy(item => canonical(item.DeviceId!), StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(item => item.DeviceId == group.Key) ?? group.First()).ToList();
        var names = choices.GroupBy(item => item.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Id).Order(StringComparer.Ordinal).ToList());
        var remote = choices.Select(item => {
            var device = canonical(item.DeviceId!);
            var matches = names[item.Name];
            var name = string.IsNullOrWhiteSpace(item.Name) ? "未命名设备" : item.Name;
            if (matches.Count > 1) name += $" ({matches.IndexOf(item.Id) + 1})";
            return new PeripheralModuleChoice(item.Id, name, inventory?.Contains(device) == true, used.Contains(device),
                disconnected?.Contains(device) == true);
        });
        // The native schema owns system formats. They have no device ID or discovery lifecycle.
        var local = modules.Where(item => item.LocalBatterySource is not null)
            .Select(item => new PeripheralModuleChoice(item.Id, item.LocalBatterySource!, item.BatteryPresent,
                Enabled(item.Id), false, Local: true));
        return remote.Concat(local).ToList();
    }

    public bool ReplacePeripheral(string id, PeripheralModuleChoice replacement)
    {
        if (!replacement.Detected || replacement.Id == id || !Enabled(id) ||
            Enabled(replacement.Id) != replacement.InUse ||
            !modules.Any(item => item.Id == id && item.IsBattery) ||
            !modules.Any(item => item.Id == replacement.Id && item.IsBattery)) return false;

        // Exchange positions only. Keep the saved two-row assignment even in single-row mode.
        var next = replacement.Id;
        var order = Ordered();
        var source = order.FindIndex(item => item.Id == id);
        var target = order.FindIndex(item => item.Id == next);
        (order[source], order[target]) = (order[target], order[source]);
        var row = (int)draft.Number(Key(id, "row"));
        if (replacement.InUse) draft.Set(Key(id, "row"), (int)draft.Number(Key(next, "row")));
        else
        {
            Remove(id);
            draft.Set(Key(next, "show"), true);
        }
        draft.Set(Key(next, "row"), row);
        SetOrder(order);
        return true;
    }

    public IReadOnlyList<DisplayColumn> Columns()
    {
        if (SingleRow) return InRow(0).Select(item => new DisplayColumn(item, null)).ToList();
        var upper = InRow(0); var lower = InRow(1);
        var columns = new List<DisplayColumn>();
        var top = 0; var bottom = 0;
        while (top < upper.Count || bottom < lower.Count)
        {
            if (top < upper.Count && upper[top].DoubleLineExclusive) columns.Add(new(null, null, upper[top++]));
            else if (bottom < lower.Count && lower[bottom].DoubleLineExclusive) columns.Add(new(null, null, lower[bottom++]));
            else columns.Add(new(top < upper.Count ? upper[top++] : null, bottom < lower.Count ? lower[bottom++] : null));
        }
        return columns;
    }
    public void Remove(string id) => draft.Set(Key(id, "show"), false);
    public void Move(string id, int row, int insertionIndex)
    {
        var item = modules.First(module => module.Id == id);
        row = SingleRow ? 0 : Math.Clamp(row, 0, 1);
        var rows = new[] { InRow(0), InRow(1) };
        foreach (var list in rows) list.RemoveAll(module => module.Id == id);
        rows[row].Insert(Math.Clamp(insertionIndex, 0, rows[row].Count), item);
        draft.Set(Key(id, "show"), true);
        if (!SingleRow || !item.IsBattery) draft.Set(Key(id, "row"), row);
        var active = rows.SelectMany(list => list).ToList();
        var full = active.Concat(Ordered().Where(module => active.All(shown => shown.Id != module.Id))).ToList();
        SetOrder(full);
    }
    private void SetOrder(List<DisplayModule> full)
    {
        for (var index = 0; index < full.Count; index++) draft.Set(Key(full[index].Id, "order"), index + 1);
    }
    public void IncludeWholeLayout(Dictionary<string, JsonNode?> patch)
    {
        // Close gaps left by retired IDs or hot-unplugged devices before validation.
        var ordered = Ordered();
        for (var index = 0; index < ordered.Count; index++)
        {
            var id = ordered[index].Id;
            patch[Key(id, "show")] = JsonValue.Create(Enabled(id));
            patch[Key(id, "row")] = JsonValue.Create((int)draft.Number(Key(id, "row")));
            patch[Key(id, "order")] = JsonValue.Create(index + 1);
        }
    }
}
