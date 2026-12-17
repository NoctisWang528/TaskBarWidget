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
    private int _ringIndex, _ringSegment, _ringScenario;
    private int RingPreviewHeight => _layout?.SingleRow == true ? 21 : 32;
    private Action? _ringDevicesChanged;

    private void RenderStatusRing()
    {
        var master = NativeFields().FirstOrDefault(f => Text(f["key"]) == RingDocument.Master);
        if (master is null || !_native.Keys.Contains(RingDocument.Key))
        {
            _page.Children.Add(Copy("当前主程序没有提供状态环配置。请确认主程序和设置版本一致。"));
            return;
        }
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var preview = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Spacing = 12 };
        var details = new StackPanel { Spacing = 12 };
        grid.Children.Add(preview);
        grid.Children.Add(details);
        Grid.SetRow(details, 1);
        _page.Children.Add(grid);
        var section = Section("预览", host: preview);
        var descriptor = master.DeepClone().AsObject();
        descriptor["label"] = "左侧状态环";
        descriptor["description"] = "可在关闭时编辑。开启后放在监测区最左侧，双行布局时跨两行。";
        section.Children.Add(FieldEditor(descriptor, _native));
        var editor = new RingDesigner(this);
        editor.Attach(section, details);
        var pinned = new TranslateTransform();
        preview.RenderTransform = pinned;
        // On desktop widths keep the sample in sight as long advanced editors
        // scroll. A narrow or short window retains a single natural scroll axis.
        bool wide = false;
        void Follow()
        {
            var scroll = _pageScroll;
            pinned.Y = wide && scroll is not null && preview.ActualHeight + 16 < scroll.ViewportHeight
                ? Math.Clamp(scroll.VerticalOffset, 0, Math.Max(0, details.ActualHeight - preview.ActualHeight)) : 0;
        }
        void ViewChanged(object? sender, ScrollViewerViewChangedEventArgs args) => Follow();
        grid.SizeChanged += (_, args) =>
        {
            var next = args.NewSize.Width >= 858;
            if (wide != next)
            {
                wide = next;
                grid.ColumnDefinitions[0].Width = wide ? new GridLength(314) : new GridLength(1, GridUnitType.Star);
                grid.ColumnDefinitions[1].Width = wide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                Grid.SetColumn(details, wide ? 1 : 0);
                Grid.SetRow(details, wide ? 0 : 1);
            }
            Follow();
        };
        if (_pageScroll is { } scroll)
        {
            scroll.ViewChanged += ViewChanged;
            grid.Unloaded += (_, _) => scroll.ViewChanged -= ViewChanged;
        }
        _ringDevicesChanged = editor.RefreshDevices;
    }

    private StackPanel RingStrip(RingDocument rings, int height, bool light, int example)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = rings.Spacing,
            Tag = "TaskbarRingStrip", Height = height, VerticalAlignment = VerticalAlignment.Center };
        var scale = _root.XamlRoot?.RasterizationScale ?? 1;
        for (var i = 0; i < rings.Count; i++)
        {
            if (!rings.Enabled(i)) continue;
            var side = Math.Max(1, (height * RingDocument.Get<int>(rings[i], "size") + 50) / 100);
            var image = new Image
            {
                Tag = "TaskbarStatusRing", Width = side, Height = side, VerticalAlignment = VerticalAlignment.Center,
                Source = RingPreview.Paint(RingDocument.Single(rings[i]), 0, (int)Math.Round(side * scale), light, example, CardHighContrast)
            };
            AutomationProperties.SetName(image, rings.Name(i) + "示例");
            strip.Children.Add(image);
        }
        return strip;
    }

    // The sidebar and the taskbar shortcut share the same native master switch
    // and draft revision. Only editor selection and preview samples live locally.
    private sealed partial class RingDesigner(SettingsWindow owner)
    {
        private RingDocument _doc = new(owner._native.Text(RingDocument.Key));
        private int Index { get => owner._ringIndex; set => owner._ringIndex = value; }
        private JsonObject Item => _doc[Index];
        private readonly StackPanel _controls = new() { Spacing = 12 };
        private readonly StackPanel _instances = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        private readonly StackPanel _tools = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        private readonly Image _dark = new(), _light = new();
        private readonly TextBlock _legend = Copy("");
        private readonly ScrollViewer _strip = HorizontalScroll();
        private readonly List<(ComboBox Control, string Key)> _devices = [];
        private bool _painting, _refreshing;
        private string _wire = owner._native.Text(RingDocument.Key);
        private bool Current => !owner._closed && owner._currentPage == "statusRing" && owner._page.Children.Count > 0 &&
            owner._ringDevicesChanged == (Action)RefreshDevices;

        private static ScrollViewer HorizontalScroll(UIElement? content = null) => new()
        {
            Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 40
        };

        private static T Named<T>(T element, string key, string label) where T : FrameworkElement
        {
            AutomationProperties.SetName(element, label);
            AutomationProperties.SetAutomationId(element, "ring-" + key);
            return element;
        }

        internal void Attach(StackPanel top, StackPanel details)
        {
            Index = Math.Clamp(Index, 0, _doc.Count - 1);
            var stage = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            stage.ColumnDefinitions.Add(new ColumnDefinition());
            var examples = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            examples.Children.Add(Copy("预览情景 · 示例数据"));
            var scenarios = Named(new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch }, "scenario", "预览情景");
            foreach (var name in new[] { "日常", "正在充电", "低电量与离线", "暂无读数", "耳机已连接", "有线网络" }) scenarios.Items.Add(name);
            scenarios.SelectedIndex = owner._ringScenario;
            scenarios.SelectionChanged += (_, _) =>
            {
                if (scenarios.SelectedIndex < 0) return;
                owner._ringScenario = scenarios.SelectedIndex;
                Paint();
            };
            examples.Children.Add(scenarios);
            FrameworkElement Tile(Image image, bool light)
            {
                Named(image, light ? "light" : "dark", light ? "浅色示例" : "深色示例");
                return new Border { Child = image, Width = 108, Height = 108, CornerRadius = new CornerRadius(16),
                    BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(25, 120, 126, 136)),
                    Background = new SolidColorBrush(light ? Windows.UI.Color.FromArgb(255, 244, 246, 249) :
                        Windows.UI.Color.FromArgb(255, 27, 30, 36)) };
            }
            var first = Tile(_dark, false);
            var second = Tile(_light, true);
            stage.Children.Add(first);
            stage.Children.Add(second); Grid.SetColumn(second, 1);
            stage.Children.Add(examples); Grid.SetColumn(examples, 2);
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stage.SizeChanged += (_, args) =>
            {
                var narrow = args.NewSize.Width < 440;
                Grid.SetColumn(examples, narrow ? 0 : 2);
                Grid.SetRow(examples, narrow ? 1 : 0);
                Grid.SetColumnSpan(examples, narrow ? 3 : 1);
                stage.ColumnDefinitions[0].Width = stage.ColumnDefinitions[1].Width = narrow ?
                    new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                stage.ColumnDefinitions[2].Width = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
                first.Width = second.Width = narrow ? double.NaN : 108;
                first.Height = second.Height = 108;
            };
            top.Children.Add(stage);
            top.Children.Add(_legend);
            _strip.HorizontalContentAlignment = HorizontalAlignment.Center;
            _strip.MinHeight = 44;
            var bar = UiThemeStyles.Apply(new Border { Child = _strip, CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1), Padding = new Thickness(10, 2, 10, 2) }, "SettingsStroke");
            bar.ActualThemeChanged += (_, _) => QueuePaint();
            top.Children.Add(Copy("任务栏比例"));
            top.Children.Add(bar);
            var designer = owner.Section("自定义状态环", host: details);
            var commands = new Grid { RowSpacing = 6, ColumnSpacing = 10 };
            var collection = HorizontalScroll(_instances);
            var tools = HorizontalScroll(_tools);
            commands.ColumnDefinitions.Add(new ColumnDefinition());
            commands.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            commands.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            commands.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            commands.Children.Add(collection);
            commands.Children.Add(tools);
            commands.SizeChanged += (_, args) =>
            {
                bool narrow = args.NewSize.Width < 480;
                Grid.SetColumn(tools, narrow ? 0 : 1);
                Grid.SetRow(tools, narrow ? 1 : 0);
            };
            designer.Children.Add(commands);
            designer.Children.Add(HorizontalScroll(_tabs));
            designer.Children.Add(_controls);
            owner.RegisterReadback(designer, () => owner._native.Text(RingDocument.Key), () =>
            {
                var value = owner._native.Text(RingDocument.Key);
                if (value == _wire) return;
                _wire = value;
                _doc = new(value);
                Index = Math.Clamp(Index, 0, _doc.Count - 1);
                Rebuild();
            });
            Rebuild();
        }

        private void Paint()
        {
            string Option(string key) => Text(RingDocument.Field(key)["options"]![Int(key)]);
            var arc = Int("outer") == 0 ? Option("left") + (Int("layout") == 1 ? " / " + Option("right") : "") : Option("outer");
            var center = Int("center") is 0 or 9 ? Option("centerMetric") : Option("center");
            var bottom = Int("footer") == 4 ? Option("footerMetric") : Option("footer");
            _legend.Text = $"外圈　{arc}\n中心　{center}\n底部　{bottom}";
            var json = RingDocument.Single(Item);
            var side = 76 * Int("size") / 100;
            var scale = owner._root.XamlRoot?.RasterizationScale ?? 1;
            foreach (var image in new[] { _dark, _light })
            {
                image.Width = image.Height = side;
                image.Source = RingPreview.Paint(json, 0, (int)Math.Round(side * scale),
                    image == _light, owner._ringScenario, owner.CardHighContrast);
            }
            var preview = owner.RingStrip(_doc, owner.RingPreviewHeight,
                owner._root.ActualTheme == ElementTheme.Light, owner._ringScenario);
            preview.HorizontalAlignment = HorizontalAlignment.Center;
            _strip.Content = preview;
        }

        private void QueuePaint()
        {
            if (_painting) return;
            _painting = owner.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                _painting = false;
                if (Current) Paint();
            });
        }

        private bool Save()
        {
            var wire = _doc.Encode();
            if (wire == _wire) return true;
            if (!RingPreview.IsValid(wire))
            {
                _doc = new(_wire);
                Index = Math.Clamp(Index, 0, _doc.Count - 1);
                owner.ShowError("不能保存此组合。请保留至少一项可见内容，并检查阈值或图片总大小。");
                Rebuild();
                return false;
            }
            _wire = wire;
            owner._native.Set(RingDocument.Key, wire);
            owner.Changed();
            QueuePaint();
            return true;
        }

        private void Select(int index)
        {
            Index = index;
            Rebuild();
        }

        private void Rebuild()
        {
            _instances.Children.Clear();
            for (var i = 0; i < _doc.Count; i++)
            {
                int target = i;
                var chip = Named(new ToggleButton { Content = ChipLabel(i), IsChecked = i == Index,
                    MaxWidth = 185, MinHeight = 34 }, "item-" + i, _doc.Name(i));
                chip.Click += (_, _) =>
                {
                    if (Index != target) Select(target);
                    else chip.IsChecked = true;
                };
                _instances.Children.Add(chip);
            }
            var selected = (FrameworkElement)_instances.Children[Index];
            if (Index > 0) selected.Loaded += (_, _) => selected.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            Tools();
            Tabs();
            Fields();
            Paint();
        }

        private string ChipLabel(int index) => _doc.Name(index) + (_doc.Enabled(index) ? "" : " · 已停用");

        private void Tools()
        {
            _tools.Children.Clear();
            Button Command(string key, string label, Action? action = null, bool enabled = true)
            {
                var glyph = key switch { "duplicate" => "\uE8C8", "earlier" => "\uE76B",
                    "later" => "\uE76C", "more" => "\uE712", _ => "" };
                var button = Named(new Button { Content = glyph.Length > 0 ? new FontIcon { Glyph = glyph, FontSize = 14 } : label,
                    Padding = new Thickness(10, 6, 10, 6), IsEnabled = enabled, MinHeight = 32 }, key, label);
                ToolTipService.SetToolTip(button, label);
                if (action is not null) button.Click += (_, _) => action();
                _tools.Children.Add(button);
                return button;
            }
            void Add(JsonObject source)
            {
                if (_doc.Count >= 20) return;
                var item = source.DeepClone().AsObject();
                item.Remove("enabled");
                _doc.Items.Insert(++Index, item);
                if (Save()) Rebuild();
            }
            var presets = owner.ThemeFlyout(new MenuFlyout());
            foreach (var preset in RingPresets.All)
            {
                var option = new MenuFlyoutItem { Text = preset.Name };
                if (RingPreview.Paint(RingDocument.Single(preset.Design), 0, 32,
                    owner._root.ActualTheme == ElementTheme.Light, 0, owner.CardHighContrast) is { } icon)
                    option.Icon = new ImageIcon { Source = icon };
                option.Click += (_, _) => Add(preset.Design);
                presets.Items.Add(option);
            }
            var add = Command("add", "＋ 添加", enabled: _doc.Count < 20);
            add.Flyout = presets;
            Command("duplicate", "复制", () =>
            {
                var copy = Item.DeepClone().AsObject();
                var name = _doc.Name(Index);
                if (name.Length > 28) name = name[..(char.IsHighSurrogate(name[27]) ? 27 : 28)];
                copy["name"] = name.TrimEnd() + " 副本";
                Add(copy);
            }, _doc.Count < 20);
            void Move(int delta)
            {
                _doc.Move(Index, Index + delta);
                Index += delta;
                if (Save()) Rebuild();
            }
            if (_doc.Count > 1)
            {
                Command("earlier", "左移", () => Move(-1), Index > 0);
                Command("later", "右移", () => Move(1), Index + 1 < _doc.Count);
            }
            var menu = owner.ThemeFlyout(new MenuFlyout());
            void More(string title, Func<Task> action, bool enabled = true)
            {
                var entry = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
                entry.Click += async (_, _) => await owner.GuardAsync(action);
                menu.Items.Add(entry);
            }
            More("导入方案…", async () =>
            {
                var text = await RingImagePicker.ImportAsync(owner);
                if (text is null || !Current) return;
                var next = RingPresets.Import(text);
                var count = next["items"]!.AsArray().Count;
                if (!await owner.ConfirmAsync("导入状态环方案", $"用导入的 {count} 个环替换当前方案？任务栏开关保持不变。") || !Current) return;
                _doc = new(next.ToJsonString()); Index = 0;
                if (Save()) Rebuild();
            });
            More("导出当前方案…", () => RingImagePicker.ExportAsync(owner, _doc.Encode()));
            More("将外观应用到其他环", async () =>
            {
                if (!await owner.ConfirmAsync("统一外观", "将当前轮廓、大小、线宽和底轨透明度应用到其他环，保留各自的内容和配色。") || !Current) return;
                foreach (var item in _doc.Items.OfType<JsonObject>().Where(item => !ReferenceEquals(item, Item)))
                    foreach (var key in new[] { "shape", "size", "stroke", "track" })
                        RingDocument.Set(item, key, Int(key));
                if (Save()) Rebuild();
            }, _doc.Count > 1);
            menu.Items.Add(new MenuFlyoutSeparator());
            More("恢复默认样式", async () =>
            {
                if (!await owner.ConfirmAsync("恢复默认样式", "将当前环的轮廓、大小和配色恢复为默认值，保留内容、设备、图片和操作。") || !Current) return;
                foreach (var key in Item.Select(pair => pair.Key).ToArray())
                    if (key is "shape" or "size" or "stroke" or "track" or "topScale" or "centerScale" or "audioScale" or
                        "wifiScale" or "footerStroke" or "colorMode" or "tint" or "batteryColors" or "chargeMono" or "audioVolumeColor" ||
                        key != "ranges" && Text(RingDocument.Field(key)["type"]) == "color") Item.Remove(key);
                if (Save()) Rebuild();
            });
            More("删除这个环", async () =>
            {
                if (!await owner.ConfirmAsync("删除状态环", $"删除“{_doc.Name(Index)}”？") || !Current) return;
                _doc.Items.RemoveAt(Index);
                Index = Math.Min(Index, _doc.Count - 1);
                if (_doc.VisibleCount == 0) _doc[Index].Remove("enabled");
                if (Save()) Rebuild();
            }, _doc.Count > 1);
            Command("more", "更多").Flyout = menu;
        }

        private void Tabs()
        {
            _tabs.Children.Clear();
            string[] titles = ["外观", "外圈", "中心", "底部", "交互"];
            for (int i = 0; i < titles.Length; i++)
            {
                var tab = i;
                var button = Named(new ToggleButton { Content = titles[i], IsChecked = owner._ringSegment == i,
                    MinWidth = 58, MinHeight = 34 }, "tab-" + i, titles[i]);
                button.Checked += (_, _) =>
                {
                    if (owner._ringSegment == tab) return;
                    var previous = owner._ringSegment;
                    owner._ringSegment = tab;
                    ((ToggleButton)_tabs.Children[previous]).IsChecked = false;
                    Fields();
                };
                button.Click += (_, _) => { if (owner._ringSegment == tab) button.IsChecked = true; };
                _tabs.Children.Add(button);
            }
        }
    }
}
