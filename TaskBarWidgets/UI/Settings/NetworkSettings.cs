using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private const string NetworkAutoSelectKey = "network.autoSelect";
    private const string NetworkSelectAllKey = "network.selectAll";
    private const string NetworkSelectedKey = "network.selected";
    private const string NetworkShowAllKey = "general.show_all_interface";
    private const string NetworkAdapterPrefix = "network.adapter.";

    // Both the tray menu and the native settings bridge use this pair of flags.
    // Opening the page or receiving a readback must never write either flag.
    private void RenderNetworkGroup(List<JsonObject> fields)
    {
        var syncing = false;
        long schemaVersion = -1;
        var section = Section("网络连接");
        var showAll = fields.FirstOrDefault(field => Text(field["key"]) == NetworkShowAllKey);
        var adapters = fields.Where(field => Text(field["key"]).StartsWith(NetworkAdapterPrefix, StringComparison.Ordinal)).ToList();
        var strategy = new ComboBox { Header = "统计方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(strategy, "网络统计方式");
        AutomationProperties.SetAutomationId(strategy, "setting-network.strategy");
        var auto = new ComboBoxItem { Content = "自动选择活动网卡", Tag = "auto" };
        var all = new ComboBoxItem { Content = "合计已列出的网卡", Tag = "selectAll" };
        var one = new ComboBoxItem { Content = "指定网卡", Tag = "specific" };
        strategy.Items.Add(auto);
        strategy.Items.Add(all);
        strategy.Items.Add(one);
        section.Children.Add(strategy);

        var picker = new StackPanel();
        AutomationProperties.SetAutomationId(picker, "network-adapter-host");
        var adapter = new ComboBox { Header = "选定网卡", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(adapter, "setting-" + NetworkSelectedKey);
        picker.Children.Add(adapter);
        adapter.SelectionChanged += (_, _) =>
        {
            if (syncing || _refreshingControls || adapter.SelectedItem is not ComboBoxItem { Tag: JsonNode value }) return;
            _native.SetNode(NetworkSelectedKey, value);
            Changed();
        };
        section.Children.Add(picker);
        var hint = Copy("");
        var switches = new StackPanel { Spacing = 6 };
        AutomationProperties.SetAutomationId(switches, "network-included-adapters");
        if (showAll is not null)
            section.Children.Add(FieldEditor(showAll, _native, () =>
            {
                if (_native.Bool(NetworkShowAllKey) && _native.Bool(NetworkSelectAllKey)) ChangeStrategy(auto);
                else Refresh();
            }));
        section.Children.Add(hint);
        foreach (var field in adapters) switches.Children.Add(FieldEditor(field, _native));
        section.Children.Add(switches);
        foreach (var field in fields.Except(adapters))
            if (Text(field["key"]) is not (NetworkAutoSelectKey or NetworkSelectAllKey or NetworkSelectedKey or NetworkShowAllKey))
                section.Children.Add(FieldEditor(field, _native));

        // Changing the filters can change the available counters on the next readback.
        // Keep the picker alive so the keyboard focus and the enclosing page stay put.
        void Refresh()
        {
            var listAll = _native.Bool(NetworkShowAllKey);
            var sum = _native.Bool(NetworkSelectAllKey);
            syncing = true;
            try
            {
                if (schemaVersion != _nativeSchemaVersion)
                {
                    schemaVersion = _nativeSchemaVersion;
                    var selected = NativeFields().FirstOrDefault(field => Text(field["key"]) == NetworkSelectedKey);
                    var choices = (selected?["options"] as JsonArray)?.OfType<JsonObject>()
                        .Where(option => Text(option["value"]).Length > 0).ToArray() ?? [];
                    adapter.Items.Clear();
                    foreach (var choice in choices)
                        adapter.Items.Add(new ComboBoxItem { Content = Text(choice["label"]), Tag = choice["value"]?.DeepClone() });
                    one.IsEnabled = adapter.Items.Count > 0;
                }
                adapter.SelectedItem = adapter.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => Text(item.Tag as JsonNode) == _native.Text(NetworkSelectedKey));
                all.IsEnabled = !listAll;
                var automatic = sum || _native.Bool(NetworkAutoSelectKey) || !one.IsEnabled;
                strategy.SelectedItem = sum && !listAll ? all : automatic ? auto : one;
                picker.Visibility = ReferenceEquals(strategy.SelectedItem, one) ? Visibility.Visible : Visibility.Collapsed;
                switches.Visibility = listAll ? Visibility.Collapsed : Visibility.Visible;
                var saved = _native.Text(NetworkSelectedKey);
                var missing = ReferenceEquals(strategy.SelectedItem, one) && saved.Length > 0 && adapter.SelectedIndex < 0;
                adapter.PlaceholderText = missing ? saved + "（暂不可用）" : "选择网卡";
                hint.Text = missing && adapter.Items[0] is ComboBoxItem fallback
                    ? $"暂用「{fallback.Content}」统计，保留原来的网卡选择。" :
                    listAll ? "包含虚拟接口时无法合计流量，避免重复统计。" :
                    !one.IsEnabled ? "当前没有可指定的网卡。" : "只列出需要监测的网卡。";
            }
            finally { syncing = false; }
        }

        void ChangeStrategy(ComboBoxItem item)
        {
            _native.Set(NetworkAutoSelectKey, item == auto);
            _native.Set(NetworkSelectAllKey, item == all);
            if (item == one && adapter.SelectedItem is null && adapter.Items.FirstOrDefault() is ComboBoxItem first)
                _native.SetNode(NetworkSelectedKey, first.Tag as JsonNode);
            Refresh();
            Changed();
        }

        Refresh();
        strategy.SelectionChanged += (_, _) =>
        {
            if (!syncing && !_refreshingControls && strategy.SelectedItem is ComboBoxItem { IsEnabled: true } item)
                ChangeStrategy(item);
        };
        RegisterReadback(strategy,
            () => $"{_nativeSchemaVersion}|{_native.Bool(NetworkAutoSelectKey)}|{_native.Bool(NetworkSelectAllKey)}|{_native.Bool(NetworkShowAllKey)}|{_native.Text(NetworkSelectedKey)}",
            Refresh);
    }
}
