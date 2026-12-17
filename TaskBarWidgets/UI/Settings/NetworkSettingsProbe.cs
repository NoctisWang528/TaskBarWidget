using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    // Runs on the disconnected offscreen fixture, after the ordinary layout checks.
    // It exercises the real SettingsWindow controls and requires RenderNativeGroups
    // to dispatch the "network" group to RenderNetworkGroup.
    internal async Task<object> ProbeNetworkGroupAsync()
    {
        if (_settingsSyncEnabled || _connection.IsConnected || ProbeRequestHandler is not null)
            throw new InvalidOperationException("The network settings probe requires the disconnected layout fixture.");

        var original = _schema;
        var pending = _native.Pending.ToArray();
        var page = _currentPage;

        JsonObject Schema(bool autoSelect, bool selectAll, bool showAll, string selected, string[] adapters, bool includeUnknown)
        {
            var schema = new JsonObject { ["groups"] = new JsonArray(), ["fields"] = new JsonArray() };
            schema["groups"]!.AsArray().Add(new JsonObject { ["id"] = "network", ["label"] = "网络连接", ["page"] = "hardware" });
            var fields = schema["fields"]!.AsArray();
            void Bool(string key, string label, bool value) =>
                fields.Add(new JsonObject { ["key"] = key, ["label"] = label, ["type"] = "boolean", ["group"] = "network", ["value"] = value });
            Bool(NetworkAutoSelectKey, "自动选择活动网卡", autoSelect);
            Bool(NetworkSelectAllKey, "统计全部网卡", selectAll);
            Bool(NetworkShowAllKey, "列出全部网络接口", showAll);
            var options = new JsonArray();
            // The native bridge exposes present counters only, independently of the saved name.
            foreach (var name in adapters.Distinct(StringComparer.Ordinal).DefaultIfEmpty(""))
                options.Add(new JsonObject { ["value"] = name, ["label"] = name.Length == 0 ? "自动 / 平均" : name });
            fields.Add(new JsonObject { ["key"] = NetworkSelectedKey, ["label"] = "选定网卡", ["type"] = "select", ["group"] = "network", ["value"] = selected, ["options"] = options });
            for (var index = 0; index < adapters.Length; index++)
                Bool(NetworkAdapterPrefix + index, adapters[index] + " · 列出", true);
            if (includeUnknown)
                fields.Add(new JsonObject { ["key"] = "network.extra", ["label"] = "保留的未知字段", ["type"] = "boolean", ["group"] = "network", ["value"] = true });
            return schema;
        }

        ComboBox StrategyCombo() => VisualTree.Walk(_page).OfType<ComboBox>()
            .Single(control => AutomationProperties.GetAutomationId(control) == "setting-network.strategy");
        ComboBoxItem StrategyItem(string tag) => StrategyCombo().Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, tag));
        ToggleSwitch ShowAllToggle() => VisualTree.Walk(_page).OfType<ToggleSwitch>()
            .Single(toggle => AutomationProperties.GetAutomationId(toggle) == "setting-" + NetworkShowAllKey);
        ComboBox AdapterCombo() => VisualTree.Walk(_page).OfType<ComboBox>()
            .Single(control => AutomationProperties.GetAutomationId(control) == "setting-" + NetworkSelectedKey);
        StackPanel AdapterHost() => VisualTree.Walk(_page).OfType<StackPanel>()
            .Single(panel => AutomationProperties.GetAutomationId(panel) == "network-adapter-host");
        ToggleSwitch[] AdapterToggles() => VisualTree.Walk(_page).OfType<ToggleSwitch>()
            .Where(toggle => AutomationProperties.GetAutomationId(toggle).StartsWith("setting-" + NetworkAdapterPrefix, StringComparison.Ordinal)).ToArray();

        async Task Settle()
        {
            await Task.Delay(120);
            _root.UpdateLayout();
        }

        try
        {
            // Three mutually exclusive strategies, remembered adapter, and constraints.
            SetNativeReadback(Schema(true, false, false, "以太网", new[] { "以太网", "Wi-Fi" }, false));
            ShowPage("hardware");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Settle();

            var strategy = StrategyCombo();
            if (strategy.Items.Count != 3 || strategy.ActualWidth <= 0 || !ReferenceEquals(strategy.SelectedItem, StrategyItem("auto")))
                throw new InvalidOperationException("Network strategy selector did not realize three options with auto selected.");
            if (!StrategyItem("selectAll").IsEnabled || AdapterToggles().Length != 2 || AdapterHost().Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Auto strategy did not hide the adapter drawer or keep select-all available.");

            strategy.SelectedItem = StrategyItem("specific");
            _root.UpdateLayout();
            if (_native.Bool(NetworkAutoSelectKey) || _native.Bool(NetworkSelectAllKey) || AdapterHost().Visibility != Visibility.Visible)
                throw new InvalidOperationException("Specific strategy did not write the booleans or reveal the adapter selector.");

            var adapter = AdapterCombo();
            adapter.SelectedItem = adapter.Items.OfType<ComboBoxItem>().Single(item => Text(item.Tag as JsonNode) == "Wi-Fi");
            _root.UpdateLayout();
            if (_native.Text(NetworkSelectedKey) != "Wi-Fi")
                throw new InvalidOperationException("Adapter selection did not write network.selected.");

            strategy.SelectedItem = StrategyItem("auto");
            _root.UpdateLayout();
            if (!_native.Bool(NetworkAutoSelectKey) || _native.Text(NetworkSelectedKey) != "Wi-Fi" || AdapterHost().Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Switching back to auto lost the remembered specific adapter.");

            strategy.SelectedItem = StrategyItem("selectAll");
            if (_native.Bool(NetworkAutoSelectKey) || !_native.Bool(NetworkSelectAllKey))
                throw new InvalidOperationException("Aggregate selection did not set exactly one flag.");
            ShowAllToggle().IsOn = true;
            if (!_native.Bool(NetworkAutoSelectKey) || _native.Bool(NetworkSelectAllKey))
                throw new InvalidOperationException("Listing all interfaces did not switch aggregation to auto.");
            _root.UpdateLayout();
            if (StrategyItem("selectAll").IsEnabled || VisualTree.Walk(_page).OfType<StackPanel>().Single(panel => AutomationProperties.GetAutomationId(panel) == "network-included-adapters").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Listing all interfaces did not disable select-all and per-adapter switches.");

            // One batched apply for a strategy plus adapter change.
            var saveSchema = Schema(true, false, false, "以太网", new[] { "以太网", "Wi-Fi" }, false);
            SetNativeReadback(saveSchema);
            ShowPage("hardware");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Settle();
            var savedCount = 0;
            JsonObject? lastPatch = null;
            ProbeRequestHandler = (action, payload) =>
            {
                if (action != "applyNativeSettings" || payload is not JsonObject patch)
                    throw new InvalidOperationException("Unexpected network save request.");
                savedCount++;
                lastPatch = (JsonObject)patch.DeepClone();
                foreach (var pair in patch)
                    saveSchema["fields"]!.AsArray().OfType<JsonObject>().Single(field => Text(field["key"]) == pair.Key)["value"] = pair.Value?.DeepClone();
                return Task.FromResult((JsonObject)saveSchema.DeepClone());
            };
            StrategyCombo().SelectedItem = StrategyItem("specific");
            var saveAdapter = AdapterCombo();
            saveAdapter.SelectedItem = saveAdapter.Items.OfType<ComboBoxItem>().Single(item => Text(item.Tag as JsonNode) == "Wi-Fi");
            await SaveAsync();
            ProbeRequestHandler = null;
            if (savedCount != 1 || lastPatch is null || ProbeBool(lastPatch, NetworkAutoSelectKey) || ProbeBool(lastPatch, NetworkSelectAllKey) || Text(lastPatch[NetworkSelectedKey]) != "Wi-Fi")
                throw new InvalidOperationException("Strategy and adapter did not save as one batched apply.");

            // Readback must refresh the realized controls in place, without a full re-render.
            SetNativeReadback(Schema(true, false, false, "Wi-Fi", new[] { "以太网", "Wi-Fi" }, false));
            RefreshSettingControls();
            _root.UpdateLayout();
            if (!ReferenceEquals(StrategyCombo().SelectedItem, StrategyItem("auto")) || AdapterHost().Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Readback did not refresh the strategy selector in place.");

            var originalPicker = AdapterCombo();
            SetNativeReadback(Schema(false, false, true, "虚拟网络", new[] { "虚拟网络" }, false));
            RefreshSettingControls();
            if (!ReferenceEquals(originalPicker, AdapterCombo()) || originalPicker.Items.Count != 1 ||
                originalPicker.SelectedItem is not ComboBoxItem counter || Text(counter.Tag as JsonNode) != "虚拟网络" ||
                AdapterHost().Visibility != Visibility.Visible || _native.Pending.Count != 0)
                throw new InvalidOperationException("Changing interface filters did not refresh the actual counter list in place.");

            SetNativeReadback(Schema(false, false, false, "暂离网卡", new[] { "以太网" }, false));
            RefreshSettingControls();
            _root.UpdateLayout();
            if (originalPicker.SelectedIndex != -1 || !originalPicker.PlaceholderText.Contains("暂离网卡") ||
                !VisualTree.Walk(_page).OfType<TextBlock>().Any(text => text.Text.Contains("暂用「以太网」")) ||
                _native.Text(NetworkSelectedKey) != "暂离网卡" || _native.Pending.Count != 0)
                throw new InvalidOperationException("A temporary fallback must not silently replace the saved adapter.");
            SetNativeReadback(Schema(false, false, false, "暂离网卡", new[] { "以太网", "暂离网卡" }, false));
            RefreshSettingControls();
            if (originalPicker.SelectedIndex != 1 || _native.Pending.Count != 0)
                throw new InvalidOperationException("Reconnected adapter did not resume its original slot.");

            // Legacy schema: select-all had been saved while all interfaces were listed.
            SetNativeReadback(Schema(false, true, true, "", new[] { "以太网" }, false));
            ShowPage("hardware");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Settle();
            if (_native.Pending.Count != 0 || !ReferenceEquals(StrategyCombo().SelectedItem, StrategyItem("auto")) || StrategyItem("selectAll").IsEnabled)
                throw new InvalidOperationException("Legacy select-all under show-all was not presented as auto with select-all disabled.");

            // Empty adapter inventory.
            SetNativeReadback(Schema(true, false, false, "", Array.Empty<string>(), false));
            ShowPage("hardware");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Settle();
            if (StrategyItem("specific").IsEnabled || AdapterToggles().Length != 0)
                throw new InvalidOperationException("Empty adapter list did not disable the specific strategy.");

            // Unknown fields stay rendered.
            SetNativeReadback(Schema(true, false, false, "以太网", new[] { "以太网" }, true));
            ShowPage("hardware");
            _pageScroll!.ChangeView(null, 0, null, true);
            await Settle();
            var unknown = VisualTree.Walk(_page).OfType<ToggleSwitch>()
                .SingleOrDefault(toggle => AutomationProperties.GetAutomationId(toggle) == "setting-network.extra");
            if (unknown is null || unknown.ActualWidth <= 0)
                throw new InvalidOperationException("Unknown network field was not preserved as a rendered editor.");

            return new
            {
                kind = "networkSettings",
                strategyOptions = 3,
                mutualExclusion = true,
                rememberedSelection = true,
                singleBatchedSave = true,
                showAllDisablesSelectAll = true,
                showAllDisablesPerAdapter = true,
                inPlaceReadback = true,
                counterOptionsRefreshed = true,
                legacySelectAllCoerced = true,
                emptyAdaptersHandled = true,
                unknownFieldsPreserved = true
            };
        }
        finally
        {
            ProbeRequestHandler = null;
            SetNativeReadback(original);
            foreach (var pair in pending) _native.SetNode(pair.Key, pair.Value);
            ShowPage(page);
            UpdateSaveStatus();
        }
    }

    private static bool ProbeBool(JsonObject patch, string key) =>
        patch[key] is JsonValue value && value.TryGetValue<bool>(out var result) && result;
}
