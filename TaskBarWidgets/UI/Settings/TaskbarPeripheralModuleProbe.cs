using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TaskBarWidgets.UI.Settings;
using Windows.System;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    // Run from UiLayoutProbe after the ordinary layout checks, on its disconnected fixture only.
    internal async Task<object> ProbePeripheralModulesAsync()
    {
        if (_settingsSyncEnabled || _connection.IsConnected || ProbeRequestHandler is not null)
            throw new InvalidOperationException("The peripheral layout probe requires the disconnected layout fixture.");

        const string first = DisplayModule.PeripheralPrefix + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string second = DisplayModule.PeripheralPrefix + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string third = DisplayModule.PeripheralPrefix + "cccccccccccccccccccccccccccccccc";
        const string battery = "builtin_b5R30ITQ", power = "builtin_BatteryPowerMon";
        const string percent = "builtin_BatteryPercentageMon", capacity = "builtin_BatteryCapacityMon";
        var original = _schema;
        var pending = _native.Pending.ToArray();
        var mediaPending = _media.Pending.ToArray();
        var page = _currentPage;
        var schema = new JsonObject { ["groups"] = new JsonArray(), ["fields"] = new JsonArray() };
        var fields = schema["fields"]!.AsArray();
        const string colorsKey = "taskbar.specify_each_item_color";
        fields.Add(new JsonObject { ["key"] = colorsKey, ["type"] = "boolean", ["value"] = true });
        var order = 0;
        void Module(string id, string name, string label, bool show = false)
        {
            foreach (var (property, type, value) in new (string, string, JsonNode?)[] {
                ("show", "boolean", show), ("row", "number", id == first ? 1 : 0), ("order", "number", ++order),
                ("label", "text", label), ("labelColor", "color", id == second ? "#654321" : "#123456"), ("valueColor", "color", "#abcdef")
            })
                fields.Add(new JsonObject { ["key"] = $"items.{id}.{property}", ["itemId"] = id, ["itemName"] = name,
                    ["type"] = type, ["group"] = "items", ["value"] = value, ["sampleValue"] = "80%" });
        }
        void LocalBattery(string id, string name, string label, string source)
        {
            Module(id, name, label);
            var field = fields.OfType<JsonObject>().Single(item => Text(item["key"]) == $"items.{id}.label");
            field["batterySource"] = source;
            field["batteryPresent"] = false;
        }
        void SupplyDevices(params string[] ids)
        {
            var session = _peripheralSession ?? throw new InvalidOperationException("Missing taskbar device session.");
            session.Revision = 0;
            session.Snapshot = new JsonObject {
                ["devices"] = new JsonArray(ids.Select(id => new JsonObject {
                    ["id"] = id[DisplayModule.PeripheralPrefix.Length..] }).ToArray())
            };
        }
        void ReadInventory()
        {
            SetNativeReadback((JsonObject)schema.DeepClone(), _native.Capture(), preservePending: true);
            RefreshSettingControls();
            _root.UpdateLayout();
        }
        PointerDragButton[] Pool() => _moduleDropTargets.Single(target => target.Row is null).Buttons.ToArray();
        PointerDragButton AddButton() => Pool().Single(button => button.Tag is null && button.DragLabel == "外设电量");
        TextBox Label(string id) => VisualTree.Walk(_properties, includeRoot: false).OfType<TextBox>()
            .Single(control => AutomationProperties.GetAutomationId(control) == $"setting-items.{id}.label");
        ComboBox Selector() => _properties.Children.OfType<ComboBox>().Single(control =>
            AutomationProperties.GetAutomationId(control) == "taskbar-peripheral-device");
        ComboBoxItem Choice(string id) => Selector().Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));

        try
        {
            _media.Pending.Clear();
            Module("native_0", "上传", "↑", true);
            LocalBattery(battery, "电池电量", "", "本机电池 · 系统样式");
            LocalBattery(percent, "电池百分比", "电池", "本机电池 · 百分比");
            LocalBattery(capacity, "电池电量", "电量", "本机电池 · 剩余容量");
            Module(power, "电池功率", "功率");
            SetNativeReadback((JsonObject)schema.DeepClone());
            ShowPage("taskbar");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Task.Delay(120);
            _root.UpdateLayout();
            var renders = PageRenderCount;
            if (Pool().Length != 2 || !Pool().Any(item => Equals(item.Tag, power)) ||
                AddButton().IsEnabled || AddPeripheralModule(0, 0) || _native.Pending.Count != 0)
                throw new InvalidOperationException("Battery readings must share the empty action while power stays independent.");

            Module(first, "耳机", "左侧");
            Module(second, "耳机", "");
            ReadInventory();
            if (AddButton().IsEnabled || AddPeripheralModule(0, 0))
                throw new InvalidOperationException("An unconfirmed inventory cannot enable a saved device.");
            SupplyDevices(first, second);
            ReadInventory();
            if (!AddButton().IsEnabled || Pool().Length != 2 || PageRenderCount != renders)
                throw new InvalidOperationException("Inventory did not enable a single shared peripheral action in place.");
            ActivateModule(null);
            await Task.Delay(100);
            _root.UpdateLayout();
            if (!_split.IsPaneOpen || Selector().ActualWidth <= 0 || Label(first).ActualWidth <= 0 ||
                Equals(Choice(first).Content, Choice(second).Content) || _layout!.InRow(1).Single().Id != first)
                throw new InvalidOperationException("Click did not open a realized, device-specific drawer.");
            var moves = VisualTree.Walk(_properties).OfType<Button>()
                .Where(button => button.Content is "前移" or "后移").ToList();
            if (moves.Count != 2 || moves.Any(button => button.IsEnabled))
                throw new InvalidOperationException("A one-item lane must not advertise ineffective moves.");
            Label(first).Text = "我的耳机";
            await WaitPeripheralProbeAsync(() => _native.Text($"items.{first}.label") == "我的耳机");
            await UiLayoutProbe.CaptureAsync(_properties,
                Path.Combine(AppContext.BaseDirectory, "..", "ui-layout-check", "settings-peripheral-module.png"));
            _native.Set(colorsKey, false);
            Changed(layoutChanged: true);
            _root.UpdateLayout();
            var colors = VisualTree.Walk(_properties).OfType<Grid>().Select(AutomationProperties.GetAutomationId)
                .Where(key => key.EndsWith("Color", StringComparison.Ordinal)).ToArray();
            if (colors.Length != 1 || colors[0] != "setting-items.native_0.labelColor" ||
                _layout.SharedColorKey != "items.native_0.labelColor" || Label(first).Text != "我的耳机")
                throw new InvalidOperationException("Shared colors must edit the same first label color as native rendering.");
            _native.Set(colorsKey, true);
            Changed(layoutChanged: true);
            _root.UpdateLayout();
            Selector().SelectedItem = Choice(second);
            _root.UpdateLayout();
            if (_layout!.InRow(1).Single().Id != second || _layout.Enabled(first) || Label(second).Text != "" ||
                _native.Text($"items.{first}.label") != "我的耳机" ||
                !new[] { "labelColor", "valueColor" }.All(property => VisualTree.Walk(_properties, includeRoot: false)
                    .OfType<Grid>().Any(control => AutomationProperties.GetAutomationId(control) == $"setting-items.{second}.{property}")))
                throw new InvalidOperationException("Switching devices lost the row, empty/custom labels or color editors.");

            _split.IsPaneOpen = false;
            var lower = _moduleDropTargets.Single(target => target.Row == 1).Surface;
            var origin = lower.TransformToVisual(_navigation).TransformPoint(default);
            FinishModulePointerDrag(null, new Windows.Foundation.Point(origin.X + 4, origin.Y + lower.ActualHeight / 2));
            if (!_layout.InRow(1).Select(item => item.Id).SequenceEqual(new[] { first, second }) ||
                AddButton().IsEnabled || AddPeripheralModule(0, 0))
                throw new InvalidOperationException("Drop did not consume exactly one free device in the requested gap.");
            OpenModule(first);
            _root.UpdateLayout();
            Selector().SelectedItem = Choice(second);
            _root.UpdateLayout();
            if (!_layout.InRow(1).Select(item => item.Id).SequenceEqual(new[] { second, first }) || Label(second).Text != "")
                throw new InvalidOperationException("Selecting an occupied device must exchange positions and preserve labels.");
            Selector().SelectedItem = Choice(first);
            _root.UpdateLayout();
            if (Label(first).Text != "我的耳机" ||
                !HandleModuleKey(first, VirtualKey.Right, true) || _layout.InRow(1).Last().Id != first ||
                !HandleModuleKey(first, VirtualKey.Delete, false) || !AddButton().IsEnabled ||
                !HandleModuleKey(null, VirtualKey.Up, true) || _layout.InRow(0).Last().Id != first)
                throw new InvalidOperationException("Occupied device selection, key reorder or delete/re-add failed.");

            Module(third, "鼠标", "指针");
            SupplyDevices(first, second, third);
            var editor = Label(first);
            ReadInventory();
            if (!ReferenceEquals(editor, Label(first)) || !Choice(third).IsEnabled || !AddButton().IsEnabled)
                throw new InvalidOperationException("Hot-plug replaced the live label editor or failed to refresh choices.");
            var devices = _peripheralSession!.Snapshot["devices"]!.AsArray();
            devices[2]!["state"] = "disconnected";
            RefreshSettingControls();
            if (!ReferenceEquals(editor, Label(first)) || !Choice(third).Content.ToString()!.Contains("已断开"))
                throw new InvalidOperationException("An offline choice lost its label or replaced the active editor.");
            devices[2]!["state"] = "online";
            RefreshSettingControls();
            if (Choice(third).Content.ToString()!.Contains("已断开"))
                throw new InvalidOperationException("A reconnected device retained the disconnected label.");
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writes = 0;
            ProbeRequestHandler = async (action, payload) => {
                if (action != "applyNativeSettings" || payload is not JsonObject patch)
                    throw new InvalidOperationException("Unexpected peripheral layout request.");
                writes++;
                if (writes == 1 && !patch.Where(pair => pair.Key.EndsWith(".order", StringComparison.Ordinal))
                    .Select(pair => (int)pair.Value!).Order().SequenceEqual(Enumerable.Range(1, order)))
                    throw new InvalidOperationException("Full layout did not contain contiguous ranks for all real modules.");
                foreach (var pair in patch)
                    fields.OfType<JsonObject>().Single(field => Text(field["key"]) == pair.Key)["value"] = pair.Value?.DeepClone();
                await release.Task;
                return (JsonObject)schema.DeepClone();
            };
            var save = SaveAsync();
            try
            {
                editor.Text = "新标签";
                await WaitPeripheralProbeAsync(() => _native.Text($"items.{first}.label") == "新标签");
            }
            finally
            {
                release.TrySetResult(true);
                await save;
            }
            if (!_native.Pending.ContainsKey($"items.{first}.label") || Label(first).Text != "新标签" ||
                _native.Text($"items.{second}.label") != "" || _layout!.InRow(1).Single().Id != second)
                throw new InvalidOperationException("Save acknowledgment overwrote a later device edit.");
            await SaveAsync();
            if (writes != 2 || _native.Pending.Count != 0 || _native.Text($"items.{first}.label") != "新标签" ||
                _native.Text($"items.{first}.labelColor") != "#123456" || _native.Text($"items.{second}.labelColor") != "#654321")
                throw new InvalidOperationException("The next save did not retire the device draft.");

            var offlineKey = "items." + DisplayModule.PeripheralPrefix + new string('f', 32) + ".label";
            _native.Set(offlineKey, "未提交的名称");
            UpdateSaveStatus();
            if (_native.HasSavableEdits || !_saveStatus.Text.Contains("等待外设重新连接"))
                throw new InvalidOperationException("Offline-only drafts must not claim automatic saving is underway.");
            _native.Pending.Remove(offlineKey);
            PeripheralConnectionChanged(false);
            _root.UpdateLayout();
            if (AddButton().IsEnabled || AddPeripheralModule(0, 0))
                throw new InvalidOperationException("A stale inventory cannot enable new bindings during disconnect.");
            foreach (var field in fields.OfType<JsonObject>().Where(item => item.ContainsKey("batteryPresent")))
                field["batteryPresent"] = true;
            ReadInventory();
            if (!AddButton().IsEnabled || Pool().Length != 2)
                throw new InvalidOperationException("System battery options must be independent of peripheral discovery.");
            ActivateModule(null);
            _root.UpdateLayout();
            if (!_layout.Enabled(battery) || !Choice(percent).IsEnabled || !Choice(capacity).IsEnabled ||
                !Choice(battery).Content.ToString()!.Contains("系统样式") || !Choice(capacity).Content.ToString()!.Contains("剩余容量"))
                throw new InvalidOperationException("Distinct built-in battery sources were lost in the shared selector.");
            Label(battery).Text = "电脑";
            await WaitPeripheralProbeAsync(() => _native.Text($"items.{battery}.label") == "电脑");
            SupplyDevices(first, second, third);
            ReadInventory();
            Selector().SelectedItem = Choice(second);
            _root.UpdateLayout();
            if (_layout.InRow(1).Single().Id != battery || Label(second).Text != "")
                throw new InvalidOperationException("Exchanging a built-in source and a device must preserve labels and rows.");
            Selector().SelectedItem = Choice(capacity);
            _root.UpdateLayout();
            if (_layout.Enabled(second) || !_layout.Enabled(capacity) || Label(capacity).Text != "电量")
                throw new InvalidOperationException("Selecting local capacity did not release the remote slot.");
            ActivateModule(null);
            if (!_layout.Enabled(second) && !_layout.Enabled(third))
                throw new InvalidOperationException("The next free connected device must precede local formats.");
            await SaveAsync();
            if (_native.Pending.Count != 0 || _native.Text($"items.{battery}.label") != "电脑" ||
                _layout!.InRow(1).Single().Id != battery || !_layout.Enabled(capacity))
                throw new InvalidOperationException("Saving a mixed local and peripheral layout did not round-trip existing keys.");
            ProbePeripheralModuleDraft(first, second);
            return new { kind = "taskbarPeripheralModules", sharedPool = true, localBatterySources = true, distinctDeviceTitles = true,
                keyboard = true, dropGap = true, liveInventory = true, draftReadback = true, aliases = true };
        }
        finally
        {
            ProbeRequestHandler = null;
            SetNativeReadback(original);
            foreach (var pair in pending) _native.SetNode(pair.Key, pair.Value);
            foreach (var pair in mediaPending) _media.SetNode(pair.Key, pair.Value);
            ShowPage(page);
            UpdateSaveStatus();
        }
    }

    private static void ProbePeripheralModuleDraft(string first, string second)
    {
        var single = new SettingsDraft();
        single.Readback(new JsonObject {
            ["taskbar.horizontal_arrange"] = true, [$"items.{first}.show"] = true, [$"items.{first}.row"] = 1,
            [$"items.{first}.order"] = 2, [$"items.{second}.show"] = false, [$"items.{second}.order"] = 1
        });
        var lane = new ModuleLayout(single, [new(first, "耳机", ""), new(second, "鼠标", "")]);
        lane.Move(first, 0, 0);
        var replacement = lane.PeripheralChoices(new HashSet<string> { second[DisplayModule.PeripheralPrefix.Length..] }, id => id).Single(item => item.Available);
        if (!lane.ReplacePeripheral(first, replacement) || lane.ReplacePeripheral(second, replacement))
            throw new InvalidOperationException("Single-row replacement did not reject a reused device.");
        single.Set("taskbar.horizontal_arrange", false);
        if (lane.InRow(1).Single().Id != second || lane.InRow(0).Count != 0)
            throw new InvalidOperationException("Single-row edits lost the saved lower lane.");

        var draft = new SettingsDraft();
        var oldKey = $"items.{first}.label";
        var key = $"items.{second}.label";
        draft.Readback(new JsonObject { [oldKey] = "原标签", ["items.native_0.show"] = true });
        draft.Set(oldKey, "自定义");
        draft.Readback(new JsonObject { ["items.native_0.show"] = true }, draft.Capture(), preservePending: true);
        if (!draft.HasMissingModuleEdits || draft.HasSavableEdits || draft.Capture().Values.Count != 0)
            throw new InvalidOperationException("A missing device leaked an unknown key into the patch.");
        draft.Set("items.native_0.show", false);
        draft.Readback(new JsonObject { ["items.native_0.show"] = false }, draft.Capture());
        if (draft.Text(oldKey) != "自定义") throw new InvalidOperationException("Unrelated save discarded an offline edit.");

        var oldId = first[DisplayModule.PeripheralPrefix.Length..];
        var retained = second[DisplayModule.PeripheralPrefix.Length..];
        var aliases = new SettingsDraft();
        aliases.SetPeripheralAliases(new JsonObject { ["version"] = 2, ["aliases"] = new JsonObject { [oldId] = retained } });
        draft.TaskbarPeripheralId = aliases.PeripheralId;
        var restored = false;
        draft.ModuleEditsRestored = () => restored = true;
        draft.Readback(new JsonObject { [key] = "原标签" }, draft.Capture(), preservePending: true);
        var layout = new ModuleLayout(draft, [new(first, "旧设备", ""), new(second, "设备", "")]);
        var choice = layout.PeripheralChoices(new HashSet<string> { retained }, aliases.PeripheralId).Single();
        if (!restored || !choice.Available || choice.Id != second || draft.Pending.ContainsKey(oldKey) || draft.Text(key) != "自定义" ||
            layout.PeripheralChoices(new HashSet<string>(), aliases.PeripheralId).Single().Available)
            throw new InvalidOperationException("Alias migration duplicated or lost an offline draft.");
    }
}
