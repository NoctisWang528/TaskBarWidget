using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private JsonArray? CurrentPeripheralInventory => _peripheralSession is { Revision: >= 0 } session
        ? session.Snapshot["devices"] as JsonArray : null;

    private HashSet<string> DisconnectedPeripherals(JsonObject snapshot) =>
        (snapshot["devices"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(device => Text(device["state"]) == "disconnected")
            .Select(device => _media.PeripheralId(Text(device["id"]))).ToHashSet(StringComparer.Ordinal);

    private List<PeripheralModuleChoice> PeripheralChoices()
    {
        // Only schema items can be edited. A snapshot can arrive before their
        // descriptors, and selected devices may stay in the schema while absent.
        var inventory = CurrentPeripheralInventory?.OfType<JsonObject>()
            .Where(device => !IsPeripheralHistory(device))
            .Select(device => _media.PeripheralId(Text(device["id"]))).ToHashSet(StringComparer.Ordinal);
        return _layout?.PeripheralChoices(inventory, _media.PeripheralId,
            _peripheralSession is { Revision: >= 0 } session ? DisconnectedPeripherals(session.Snapshot) : null) ?? [];
    }

    private void ActivateModule(string? id)
    {
        if (id is not null) OpenModule(id);
        else AddPeripheralModule(null, int.MaxValue);
    }

    private bool AddPeripheralModule(int? row, int gap)
    {
        // Preserve the ability to configure a known offline device, but prefer a connected one.
        if (_layout is null || PeripheralChoices().Where(choice => choice.Available)
            .OrderBy(choice => choice.Local).ThenBy(choice => choice.Disconnected).FirstOrDefault() is not { } next)
            return false;

        // Resolve at drop time, never at pointer-down. Inventory may have changed during capture.
        _layout.Move(next.Id, row ?? _layout.Row(next.Id), gap);
        if (row is null)
        {
            Changed(layoutChanged: true);
            OpenModule(next.Id);
        }
        else CommitModuleChange(next.Id);
        return true;
    }

    private ComboBox PeripheralSelector()
    {
        var selector = new ComboBox {
            Header = "设备", PlaceholderText = "未检测到此设备",
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(selector, "taskbar-peripheral-device");
        AutomationProperties.SetName(selector, "外设电量设备");
        _properties.Children.Add(selector);
        return selector;
    }

    private static void UpdatePeripheralSelector(ComboBox selector, List<PeripheralModuleChoice> choices, string id, bool enabled)
    {
        // Keep the menu stable while SelectionChanged commits a position exchange.
        var ordered = choices.Where(choice => !choice.Local || choice.Detected || choice.InUse)
            .OrderBy(choice => choice.Local).ThenBy(choice => choice.Name, StringComparer.CurrentCulture)
            .ThenBy(choice => choice.Id, StringComparer.Ordinal).ToArray();
        if (!selector.Items.OfType<ComboBoxItem>().Select(item => (string)item.Tag).SequenceEqual(ordered.Select(choice => choice.Id)))
        {
            selector.Items.Clear();
            foreach (var choice in ordered) selector.Items.Add(new ComboBoxItem { Tag = choice.Id });
        }
        for (var index = 0; index < ordered.Length; index++)
        {
            var choice = ordered[index];
            var selected = choice.Id == id;
            var item = (ComboBoxItem)selector.Items[index];
            item.Content = choice.DisplayName + (choice.Detected && !selected && choice.InUse ? "（交换位置）" : "");
            item.IsEnabled = selected || choice.Detected;
            ToolTipService.SetToolTip(item, item.Content);
            if (selected) selector.SelectedItem = item;
        }
        selector.IsEnabled = enabled && selector.SelectedIndex >= 0;
    }
}
