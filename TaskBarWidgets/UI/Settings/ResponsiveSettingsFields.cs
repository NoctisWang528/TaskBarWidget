using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private readonly List<(FrameworkElement Row, Func<bool> Visible)> _conditionalFields = [];

    // Visibility follows the editing draft. A hidden row keeps its binding and value,
    // so turning the parent option back on also restores unfinished edits.
    private FrameworkElement ConditionalField(string key, FrameworkElement row)
    {
        bool Graphs() => _native.Bool("taskbar.show_status_bar") || _native.Bool("taskbar.show_netspeed_figure");
        Func<bool>? visible = key switch
        {
            "taskbar.tbar_wnd_snap" => () => _native.Bool("taskbar.tbar_wnd_on_left"),
            "taskbar.vertical_margin" => () => !_native.Bool("taskbar.horizontal_arrange"),
            "taskbar.back_color" or "taskbar.backgroundOpacity" or "taskbar.auto_set_background_color"
                => () => !_native.Bool("taskbar.transparent"),
            "taskbar.dark_default_style" or "taskbar.light_default_style" or "taskbar.auto_save_taskbar_color_settings_to_preset"
                => () => _native.Bool("taskbar.auto_adapt_light_theme"),
            "taskbar.netspeed_figure_max_value" or "taskbar.netspeed_figure_max_value_unit"
                => () => _native.Bool("taskbar.show_netspeed_figure"),
            "taskbar.cm_graph_type" or "taskbar.show_graph_dashed_box" or "taskbar.graph_color_following_system" => Graphs,
            "taskbar.status_bar_color" => () => Graphs() && !_native.Bool("taskbar.graph_color_following_system"),
            "builtins.battery.dll.config.show_percent" => () => _native.Number("builtins.battery.dll.config.battery_type", 2) != 1,
            "builtins.battery.dll.config.show_charging_animation" => () => _native.Number("builtins.battery.dll.config.battery_type", 2) != 0,
            "foregroundColor" => () => _media.Text("foregroundColorMode") is "Custom" or "2",
            "coverPosition" or "coverSize" or "coverGap" or "coverCornerRadius" => () => _media.Bool("showCover", true),
            "localMusicFolders" => () => _media.Bool("enableLocalLyrics", true),
            _ => null
        };
        if (visible is not null)
        {
            _conditionalFields.Add((row, visible));
            row.Visibility = visible() ? Visibility.Visible : Visibility.Collapsed;
        }
        return row;
    }

    private void RefreshConditionalFields()
    {
        foreach (var (row, visible) in _conditionalFields)
        {
            var next = visible() ? Visibility.Visible : Visibility.Collapsed;
            if (row.Visibility == next) continue;
            row.Visibility = next;
            if (row.Parent is Grid { Tag: "settings-responsive-fields" } grid)
                ArrangeResponsiveFields(grid, grid.ActualWidth);
        }
    }

    // Each column remains a complete labeled editor; narrow drawers always stack it.
    private static FrameworkElement ResponsiveFields(IEnumerable<FrameworkElement> fields)
    {
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "settings-responsive-fields" };
        foreach (var item in fields) grid.Children.Add(item);
        grid.SizeChanged += (_, args) =>
        {
            if ((args.NewSize.Width >= 820) != (grid.ColumnDefinitions.Count == 2))
                ArrangeResponsiveFields(grid, args.NewSize.Width);
        };
        ArrangeResponsiveFields(grid, 0);
        return grid;
    }

    private static void ArrangeResponsiveFields(Grid grid, double width)
    {
        var columns = width >= 820 ? 2 : 1;
        var index = 0;
        while (grid.ColumnDefinitions.Count > columns) grid.ColumnDefinitions.RemoveAt(grid.ColumnDefinitions.Count - 1);
        while (grid.ColumnDefinitions.Count < columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (FrameworkElement item in grid.Children)
        {
            if (item.Visibility != Visibility.Visible) continue;
            Grid.SetRow(item, index / columns);
            Grid.SetColumn(item, index % columns);
            ++index;
        }
        var rows = (index + columns - 1) / columns;
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    }

    private static void ArrangeField(Grid row, FrameworkElement labels, FrameworkElement control, bool alignRight = false)
    {
        row.Children.Add(labels); row.Children.Add(control);
        control.VerticalAlignment = VerticalAlignment.Center;
        var stacked = false;
        var initialized = false;
        void Arrange(double width)
        {
            var next = width < 480;
            if (initialized && next == stacked) return;
            initialized = true; stacked = next; row.ColumnDefinitions.Clear(); row.RowDefinitions.Clear();
            if (stacked) {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(labels, 0); Grid.SetRow(labels, 0); Grid.SetColumn(control, 0); Grid.SetRow(control, 1);
                control.MaxWidth = double.PositiveInfinity; control.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            else {
                row.ColumnDefinitions.Add(alignRight ? new ColumnDefinition() :
                    new ColumnDefinition { Width = GridLength.Auto, MinWidth = 144, MaxWidth = 220 });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(alignRight ? 260 : 220) });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(labels, 0); Grid.SetRow(labels, 0); Grid.SetColumn(control, 1); Grid.SetRow(control, 0);
                control.MaxWidth = alignRight ? 260 : 220; control.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
        }
        row.SizeChanged += (_, args) => Arrange(args.NewSize.Width);
        Arrange(0);
    }
}
