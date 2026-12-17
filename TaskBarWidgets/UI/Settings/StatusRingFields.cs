using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private sealed partial class RingDesigner
    {
        private int Int(string key) => RingDocument.Get<int>(Item, key);
        private bool Flag(string key) => RingDocument.Get<bool>(Item, key);
        private string Str(string key) => RingDocument.Get<string>(Item, key);

        private void Change(string key, JsonNode value)
        {
            if (_refreshing || owner._refreshingControls || !Current) return;
            RingDocument.Set(Item, key, value);
            if (!Save()) return;
            if (key is "name" or "enabled")
            {
                var chip = (ToggleButton)_instances.Children[Index];
                chip.Content = ChipLabel(Index);
                AutomationProperties.SetName(chip, _doc.Name(Index));
            }
            if (key is "outer" or "inputStyle" or "layout" or "top" or "colorMode" or "left" or "right" or "topMetric" or
                "batteryColors" or "onCharge" or "chargeEffect" or "deviceFallback" or "center" or "centerMetric" or
                "fallback" or "audioOverride" or "footer" or "footerMetric" or "bitmap" or "deviceLayout" or "deviceTop" or "audioVolumeColor" or "footerStyle" or "enabled") Fields();
        }

        private void Fields()
        {
            var focused = owner._root.XamlRoot is { } root && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) is Control control &&
                control.FocusState == FocusState.Keyboard ? AutomationProperties.GetAutomationId(control) : "";
            _devices.Clear();
            _controls.Children.Clear();
            void Group(params string[] keys)
            {
                if (keys.Length != 0) _controls.Children.Add(ResponsiveFields(keys.Select(Editor)));
            }
            void Heading(string title)
            {
                var label = new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
                _controls.Children.Add(label);
            }
            void Hint(string text) => _controls.Children.Add(Copy(text));
            void BatteryColors()
            {
                Group("batteryColors");
                if (Flag("batteryColors"))
                    Group("low", "dischargeColor", "chargingColor", "plugColor", "saverColor", "performanceColor", "lowColor");
            }
            void Hardware()
            {
                Group("layout", "left");
                if (Int("layout") == 1) Group("right");
                Group("top");
                if (Int("top") is 2 or 3) Group("topMetric");
                if (Int("top") != 0) Group("topScale", "topColor");
                if (Int("top") == 3) Group("showUnit");
                Heading("颜色与量程");
                Group("colorMode");
                if (Int("colorMode") != 2)
                {
                    Group("leftColor");
                    if (Int("layout") == 1) Group("rightColor");
                    if (Int("colorMode") == 1) Group("warningColor", "criticalColor");
                    if (Int("left") == 16 || Int("layout") == 1 && Int("right") == 16 || Int("top") == 6)
                        Group("normalPressure", "warnPressure", "highPressure");
                }
                var ids = new HashSet<int> { Int("left") };
                if (Int("layout") == 1) ids.Add(Int("right"));
                if (Int("top") == 3) ids.Add(Int("topMetric"));
                if (Int("top") == 6) ids.Add(16);
                if (ids.Contains(19)) Group("device");
                foreach (var id in ids) _controls.Children.Add(RangeEditor(id));
                Hint("开启状态环后会按所选指标启用相应传感器。内存压力按 Windows 物理内存负载分级。");
            }
            void Battery()
            {
                Group("onBattery", "onCharge", "onAC", "noBattery", "topScale", "topColor", "full", "split");
                Group("chargeEffect");
                if (Flag("chargeEffect") && Int("onCharge") == 2) Group("heartbeat");
                Group("chargeMono");
                BatteryColors();
            }
            switch (owner._ringSegment)
            {
                case 0:
                    if (_doc.Count == 1) Group("name");
                    else Group("name", "enabled");
                    Group("shape", "stroke", "size", "track", "tempUnit");
                    _controls.Children.Add(Row("环间距", SliderEditor("spacing", "环间距", _doc.Spacing, 0, 16, " DIP",
                        value => { _doc.Spacing = value; Save(); })));
                    Hint("大小相对于任务栏高度。间距应用到整排，其他外观仅影响所选环。最多添加 20 个环。");
                    break;
                case 1:
                    Group("outer");
                    switch (Int("outer"))
                    {
                        case 0: Hardware(); break;
                        case 1: Battery(); break;
                        case 2:
                            Group("deviceLayout", "device");
                            if (Int("deviceLayout") == 1) Group("deviceRight", "deviceLeftColor", "deviceRightColor");
                            else Group("deviceSingleColor");
                            Group("deviceTop", "deviceFallback");
                            if (Flag("deviceTop")) Group("topScale", "topColor");
                            Hint("可分别选择耳机的左耳、右耳或充电盒，也可组合两台设备。自动模式使用可用读数。");
                            if (Int("deviceFallback") == 1 || Int("deviceFallback") == 0)
                                Hint("切换到对应的外圈来源即可编辑回退样式，已设置的值会保留。");
                            break;
                    }
                    break;
                case 2:
                    Group("center");
                    if (Int("center") == 10) break;
                    Group("fallback", "centerScale", "centerColor");
                    var sources = new HashSet<int> { Int("center"), Int("fallback") };
                    var needsDevice = sources.Contains(7);
                    if (sources.Contains(0) || sources.Contains(9))
                    {
                        Group("centerMetric");
                        needsDevice |= sources.Contains(0) && Int("centerMetric") == 19;
                        if (sources.Contains(0)) Group("showUnit");
                        if (sources.Contains(0) && Int("centerMetric") == 16) Group("normalPressure", "warnPressure", "highPressure");
                    }
                    if (needsDevice) Group("device");
                    if (sources.Contains(8))
                    {
                        Group("symbol");
                        var file = Named(owner.ActionButton("选择本地图片…", async () =>
                        {
                            var selected = Item;
                            var png = await RingImagePicker.PickAsync(owner);
                            if (png is not null && Current && ReferenceEquals(selected, Item)) Change("bitmap", png);
                        }), "pick-image", "选择本地图片");
                        var clear = Named(new Button { Content = "移除图片", IsEnabled = Str("bitmap").Length > 0 }, "clear-image", "移除图片");
                        clear.Click += (_, _) => Change("bitmap", "");
                        _controls.Children.Add(HorizontalScroll(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { file, clear } }));
                        if (Str("bitmap").Length > 0) Group("tint");
                        Hint("图片优先于文字，按比例缩放到 32 × 32。方案只保存缩略图，导出时也会包含它。");
                    }
                    if (sources.Contains(3))
                    {
                        Group("inputStyle");
                        if (Int("inputStyle") == 1) Group("inputCase");
                    }
                    if (Int("center") != 1) Group("networkPriority");
                    if (sources.Contains(1))
                    {
                        Heading("网络图标");
                        Group("wifiScale", "audioOverride", "wiredWifi", "hotspotWifi", "adhocWifi", "sharingWifi");
                    }
                    if (sources.Contains(2) || sources.Contains(1) && Flag("audioOverride"))
                    {
                        Heading("音频输出");
                        Group("audioIcon", "audioScale", "audioColor");
                    }
                    break;
                case 3:
                    Group("footer");
                    if (Int("footer") == 5) break;
                    if (Int("footer") == 4)
                    {
                        Group("footerMetric");
                        if (Int("footerMetric") == 19) Group("device");
                        _controls.Children.Add(RangeEditor(Int("footerMetric")));
                    }
                    var style = Int("footer") switch
                    {
                        1 => "volumeStyle", 2 => "wifiStyle", 3 => "batteryStyle", 4 => "metricStyle", _ => "footerStyle"
                    };
                    Group(style, "footerStroke", "footerColor");
                    if (Int("footer") == 0 && Int("footerStyle") == 0) Hint("四个圆点依次对应合计网速 1 KiB/s、100 KiB/s、1 MiB/s 和 10 MiB/s。");
                    if (Int("footer") == 0 && Int("footerStyle") == 1) _controls.Children.Add(RangeEditor(10));
                    if (Int("footer") == 1 || Int("footer") == 4 && Int("footerMetric") == 11)
                    {
                        Group("audioVolumeColor");
                        if (Flag("audioVolumeColor")) Group("audioColor");
                    }
                    if (Int("footer") == 3) BatteryColors();
                    break;
                case 4:
                    Group("click", "rightClick");
                    Hint("动作仅在点击这个环时触发。双击沿用任务栏设置，按住 Ctrl 右键仍可打开原菜单。");
                    break;
            }
            RefreshDevices();
            if (focused.StartsWith("ring-", StringComparison.Ordinal))
                VisualTree.Walk(_controls).OfType<Control>().FirstOrDefault(c =>
                    AutomationProperties.GetAutomationId(c) == focused && c.IsEnabled)?.Focus(FocusState.Keyboard);
        }

        private static Grid Row(string label, FrameworkElement control)
        {
            var row = new Grid { ColumnSpacing = 12, RowSpacing = 4, MinHeight = 38 };
            ArrangeField(row, new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, control, alignRight: true);
            return row;
        }

        private FrameworkElement Editor(string key)
        {
            var field = RingDocument.Field(key);
            var label = Text(field["label"]);
            switch (Text(field["type"]))
            {
                case "flag":
                    var toggle = SettingsToggle.Compact(Flag(key), label, "ring-" + key, changed: value => Change(key, value));
                    if (key == "enabled" && Flag(key) && _doc.VisibleCount == 1)
                    {
                        toggle.IsEnabled = false;
                        return SettingsToggle.WithLabel(label, "可用顶部开关隐藏整排。", toggle);
                    }
                    return SettingsToggle.WithLabel(label, null, toggle);
                case "number":
                    if (field["options"] is JsonArray { Count: > 0 } options)
                    {
                        var select = Named(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }, key, label);
                        foreach (var option in options) select.Items.Add(Text(option));
                        select.SelectedIndex = Int(key);
                        select.SelectionChanged += (_, _) =>
                        {
                            if (select.SelectedIndex >= 0) Change(key, select.SelectedIndex);
                        };
                        return Row(label, select);
                    }
                    var min = (int)Number(field["min"]);
                    var max = (int)Number(field["max"]);
                    return Row(label, SliderEditor(key, label, Int(key), min, max, "%", value =>
                    {
                        if (key == "low" && value >= Int("full")) RingDocument.Set(Item, "full", value + 1);
                        if (key == "full" && value <= Int("low")) RingDocument.Set(Item, "low", value - 1);
                        Change(key, value);
                        if (key is "low" or "full")
                            foreach (var control in VisualTree.Walk(_controls).OfType<Slider>())
                                if (AutomationProperties.GetAutomationId(control) is "ring-low" or "ring-full")
                                    control.Value = Int(AutomationProperties.GetAutomationId(control)[5..]);
                    }));
                case "color": return Row(label, Swatch(key, label));
                default:
                    if (key is "device" or "deviceRight")
                    {
                        var devices = Named(new ComboBox(), key, label);
                        _devices.Add((devices, key));
                        devices.SelectionChanged += (_, _) =>
                        {
                            if (!_refreshing && devices.SelectedItem is ComboBoxItem { Tag: string id }) Change(key, id);
                        };
                        return Row(label, devices);
                    }
                    var text = Named(new TextBox { Text = Str(key), MaxLength = (int)Number(field["max"]),
                        PlaceholderText = key == "name" ? _doc.Name(Index) : "如 A、★、心" }, key, label);
                    var editing = Item;
                    text.TextChanged += (_, _) =>
                    {
                        if (ReferenceEquals(editing, Item) && text.Text != Text(editing[key])) Change(key, text.Text);
                    };
                    return Row(label, text);
            }
        }

        private static Grid SliderEditor(string key, string label, int value, int min, int max, string unit, Action<int> update)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var slider = Named(new Slider { Maximum = max, Minimum = min, Value = value, StepFrequency = 1,
                IsEnabled = min < max, VerticalAlignment = VerticalAlignment.Center }, key, label);
            var current = new TextBlock { Text = value + unit, MinWidth = 48, TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center };
            slider.ValueChanged += (_, args) =>
            {
                int next = (int)Math.Round(args.NewValue);
                current.Text = next + unit;
                update(next);
            };
            row.Children.Add(slider); row.Children.Add(current); Grid.SetColumn(current, 1);
            return row;
        }

        private FrameworkElement Swatch(string key, string label)
        {
            var button = Named(new Button { HorizontalContentAlignment = HorizontalAlignment.Left }, key, label);
            void Refresh()
            {
                var value = Str(key);
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
                line.Children.Add(new Border { Width = 17, Height = 17, CornerRadius = new CornerRadius(9),
                    Background = value.Length > 0 ? new SolidColorBrush(ParseColor(value)) : null,
                    BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Colors.Gray) });
                line.Children.Add(new TextBlock { Text = value.Length == 0 ? "自动" : value.ToUpperInvariant() });
                button.Content = line;
            }
            Refresh();
            button.Click += (_, _) =>
            {
                var picker = new ColorPicker { IsAlphaEnabled = false, IsAlphaSliderVisible = false,
                    IsAlphaTextInputVisible = false, Color = ParseColor(Str(key).Length > 0 ? Str(key) : "#389adb") };
                var reset = new Button { Content = "跟随主题" };
                var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var popup = owner.ThemeFlyout(new Flyout { Content = new StackPanel { Spacing = 8, Children = { colors, picker, reset } } });
                foreach (var entry in RingPresets.Palette)
                {
                    var preset = new Button { Width = 32, Height = 32, Padding = new Thickness(4),
                        Content = new Border { Width = 20, Height = 20, Background = new SolidColorBrush(ParseColor(entry.Hex)),
                            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Colors.Gray) } };
                    AutomationProperties.SetName(preset, entry.Name);
                    ToolTipService.SetToolTip(preset, entry.Name);
                    preset.Click += (_, _) => { Change(key, entry.Hex); Refresh(); popup.Hide(); };
                    colors.Children.Add(preset);
                }
                picker.ColorChanged += (_, args) =>
                {
                    var c = args.NewColor;
                    Change(key, $"#{c.R:x2}{c.G:x2}{c.B:x2}");
                    Refresh();
                };
                reset.Click += (_, _) => { Change(key, ""); Refresh(); popup.Hide(); };
                popup.ShowAt(button);
            };
            return button;
        }

        internal void RefreshDevices()
        {
            if (_devices.Count == 0) return;
            var choices = new Dictionary<string, string> { [""] = "自动选择" };
            if (owner._peripheralSession is { } session)
            {
                foreach (var device in owner.PeripheralDevices(session.Snapshot))
                {
                    var id = Text(device["id"]);
                    var name = Text(device["name"], "外设");
                    var roles = (device["batteries"] as JsonArray ?? []).OfType<JsonObject>().Select(cell => Text(cell["role"])).ToList();
                    if (roles.Count == 0) roles.Add("");
                    foreach (var role in roles)
                    {
                        var suffix = role switch { "left" => "左耳", "right" => "右耳", "case" => "充电盒",
                            "main" or "" or "primary" => "", _ => role };
                        if (suffix.Length > 0) choices[id + ":" + role] = name + " · " + suffix;
                        else choices[id] = name;
                    }
                }
            }
            _refreshing = true;
            try
            {
                foreach (var (combo, key) in _devices)
                {
                    string current = Str(key);
                    var id = current.Split(':', 2)[0];
                    if (id.Length > 0) current = owner._media.PeripheralId(id) + current[id.Length..];
                    var list = new Dictionary<string, string>(choices);
                    list.TryAdd(current, "上次选择的设备 · 未连接");
                    if (combo.IsDropDownOpen || combo.Items.OfType<ComboBoxItem>().Select(c => (c.Tag, c.Content))
                        .SequenceEqual(list.Select(pair => ((object)pair.Key, (object)pair.Value)))) continue;
                    combo.Items.Clear();
                    foreach (var (value, name) in list)
                    {
                        var option = new ComboBoxItem { Tag = value, Content = name };
                        combo.Items.Add(option);
                        if (value == current) combo.SelectedItem = option;
                    }
                }
            }
            finally { _refreshing = false; }
        }

        private FrameworkElement RangeEditor(int metric)
        {
            string key = metric.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var defaults = RingPreview.Schema["ranges"]![metric]!.AsArray();
            var values = (Item["ranges"]?[key] ?? defaults).AsArray().Select(x => (int)Number(x)).ToArray();
            string[] names = ["起点", "满刻度", "警告", "危险"];
            var boxes = new NumberBox[4];
            var content = new StackPanel { Spacing = 10 };
            void Edit(int field, double input)
            {
                if (_refreshing || !double.IsFinite(input)) return;
                _refreshing = true;
                try
                {
                    int n = (int)Math.Round(input);
                    values[field] = field switch
                    {
                        0 => Math.Min(n, values[1] - 1),
                        1 => Math.Max(n, values[0] + 1),
                        2 => Math.Clamp(n, values[0], values[3]),
                        _ => Math.Clamp(n, values[2], values[1])
                    };
                    values[2] = Math.Clamp(values[2], values[0], values[1]);
                    values[3] = Math.Clamp(values[3], values[2], values[1]);
                    for (int i = 0; i < 4; i++) boxes[i].Value = values[i];
                    var ranges = Item["ranges"] as JsonObject ?? new JsonObject();
                    Item["ranges"] ??= ranges;
                    var next = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
                    if (JsonNode.DeepEquals(next, defaults)) ranges.Remove(key);
                    else ranges[key] = next;
                    if (ranges.Count == 0) Item.Remove("ranges");
                    Save();
                }
                finally { _refreshing = false; }
            }
            for (int i = 0; i < boxes.Length; i++)
            {
                int field = i;
                var box = boxes[i] = Named(new NumberBox { Minimum = 0, Maximum = 10000000, Value = values[i],
                    SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact },
                    "range-" + metric + "-" + i, names[i]);
                box.ValueChanged += (_, e) => Edit(field, e.NewValue);
            }
            content.Children.Add(ResponsiveFields(boxes.Select((box, i) => Row(names[i], box))));
            var reset = new Button { Content = "恢复此指标默认值" };
            reset.Click += (_, _) =>
            {
                if (Item["ranges"] is JsonObject ranges)
                {
                    ranges.Remove(key);
                    if (ranges.Count == 0) Item.Remove("ranges");
                    if (Save()) Fields();
                }
            };
            content.Children.Add(reset);
            return new Expander { Header = Text(RingDocument.Metrics[metric]) + " · 量程与阈值", Content = content,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        }
    }
}
