using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private static Geometry PeripheralIconGeometry(string kind) =>
        (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "F0 " + PeripheralIconPaths.For(kind));

    private void ShowPeripheralIcons(PeripheralBatteryPage page, string id, Button anchor)
    {
        if (!CanReorderPeripheral(page) || !page.Rows.TryGetValue(id, out var row) || row.More != anchor) return;
        // Keep the picker out of the row template. The glyphs are only realized for an open menu.
        var popup = ThemeFlyout(new Flyout());
        popup.Content = PeripheralIconPicker(row, PeripheralDraft.Icon(id), kind =>
        {
            popup.Hide();
            SetPeripheralIcon(page, id, kind);
        });
        popup.ShowAt(anchor);
    }

    private void SetPeripheralIcon(PeripheralBatteryPage page, string id, string? choice)
    {
        if (!CanReorderPeripheral(page)) return;
        var current = _media.PeripheralId(id);
        if (!page.Rows.ContainsKey(current) || choice == PeripheralDraft.Icon(current)) return;
        PeripheralDraft.SetIcon(current, choice);
        UpdatePeripheralRows(page);
        Changed();
    }

    private StackPanel PeripheralIconPicker(PeripheralBatteryRow row, string? selected, Action<string?> apply)
    {
        var width = Math.Clamp(_root.ActualWidth - 48, 238, 316);
        var panel = new StackPanel { Spacing = 10, Width = width };
        AutomationProperties.SetName(panel, "设备图标");
        panel.Children.Add(new TextBlock
        {
            Text = row.Name.Text, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        });

        ToggleButton Choice(string? kind)
        {
            var icon = kind ?? row.DetectedKind;
            var label = PeripheralKinds.Label(icon);
            var automatic = kind is null;
            var text = automatic ? "自动识别 · " + label : label;
            var content = new StackPanel
            {
                Orientation = automatic ? Orientation.Horizontal : Orientation.Vertical,
                Spacing = automatic ? 9 : 5,
                Children =
                {
                    new PathIcon { Data = PeripheralIconGeometry(icon), Width = 24, Height = 20 },
                    new TextBlock { Text = text, FontSize = automatic ? 13 : 12, TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                }
            };
            var choice = new ToggleButton
            {
                Content = content, MinHeight = automatic ? 40 : 62, Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Stretch, IsChecked = selected == kind,
                CornerRadius = new CornerRadius(8)
            };
            AutomationProperties.SetName(choice, text);
            AutomationProperties.SetAutomationId(choice, "peripheral-icon-" + (kind ?? "auto"));
            // Both pointer clicks and the accessibility Toggle action reach this path.
            // Selecting the current option simply closes the flyout.
            choice.Checked += (_, _) => apply(kind);
            choice.Unchecked += (_, _) => apply(kind);
            return choice;
        }

        panel.Children.Add(Choice(null));
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        var columns = width >= 296 ? 4 : 3;
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var kind in PeripheralKinds.Selectable)
        {
            var tile = Choice(kind);
            var index = grid.Children.Count;
            if (index % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(tile, index % columns);
            Grid.SetRow(tile, index / columns);
            grid.Children.Add(tile);
        }
        panel.Children.Add(grid);
        return panel;
    }
}
