using System.Text.Json;
using TaskBarWidgets.Contracts;
using System.Text.Json.Nodes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using TaskBarWidgets.UI.Cards;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private static (string Label, string Glyph) QuickCardPresentation(string id) => id switch
    {
        "weather" => ("天气", "\uE9CA"),
        "traffic" => ("流量消耗", "\uE9D9"),
        "device" => ("音频设备", "\uE7F5"),
        "media" => ("媒体", "\uE8D6"),
        "peripheralBattery" => ("外设电量", "\uE996"),
        "aiUsage" => ("AI 用量", "\uE9D9"),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    private static readonly (string Id, string Label)[] CardMaterials = [("LiquidGlass", "液态玻璃"), ("Mica", "Mica"), ("Solid", "纯色")];
    private readonly List<(Border Cell, int Column, int Slot)> _cardOrderCells = [];
    private TextBlock? _micaStatus;
    private InfoBar? _quickCardDisabledWarning;
    private void UpdateMicaStatus()
    {
        if (_currentPage != "quickCards" || _micaStatus is null) return;
        var theme = _root.ActualTheme == ElementTheme.Dark ? "深色" : "浅色";
        if (DraftCardMaterial != "Mica")
        {
            _micaStatus.Text = CardHighContrast ? "高对比度使用系统纯色背景，材质参数保留。"
                : $"打开快捷卡片查看{theme}效果。设置窗口仍使用 Mica。";
            return;
        }
        var state = _cardMicaPreviewBackdrop.Diagnostics;
        var detail = CardHighContrast ? "高对比度使用系统纯色背景。"
            : !VividMicaBackdrop.IsSupported ? "当前系统不支持 Mica，使用纯色背景。"
            : _cardMicaPreviewBackdrop.NeedsSolidFallback ? "材质连接失败，暂用纯色背景；调节值仍保留。"
            : !state.Connected ? "正在连接材质；当前尚不能预览。"
            : state.State == "Active" ? "Mica 材质正在显示。"
            : !state.InputActive ? "设置窗口未激活，材质可能回退为纯色；激活后恢复。"
            : "系统当前使用纯色回退（例如关闭了透明效果），调节值保留，材质恢复后生效。";
        _micaStatus.Text = $"当前预览为{theme}模式。{detail}";
    }
    private (List<string> Left, List<string> Right) QuickCardLayout()
    {
        var order = (_media.Get("quickCardOrder") as JsonArray ?? []).OfType<JsonValue>()
            .Select(value => value.TryGetValue<string>(out var id) ? id : "");
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        if (_media.Get("quickCardColumns") is JsonObject values)
            foreach (var item in values)
                if (item.Value is JsonValue column && column.TryGetValue<int>(out var number))
                    columns[item.Key] = number;
        return QuickCards.Layout(order, columns);
    }

    private bool QuickCardEnabled(string id) => _media.Get("quickCardEnabled") is not JsonObject enabled ||
        !enabled.TryGetPropertyValue(id, out var value) || value?.GetValue<bool>() != false;

    private void SetQuickCardLayout(List<string> left, List<string> right)
    {
        _media.SetNode("quickCardOrder", JsonSerializer.SerializeToNode(left.Concat(right)));
        _media.SetNode("quickCardColumns", JsonSerializer.SerializeToNode(QuickCards.Columns(left, right)));
        Changed(layoutChanged: true);
    }

    private void ToggleQuickCard(string id, bool enabled)
    {
        if (_refreshingControls) return;
        var values = _media.Get("quickCardEnabled") as JsonObject ?? new JsonObject();
        foreach (var card in QuickCards.Ids)
            values[card] = card == id ? enabled : QuickCardEnabled(card);
        _media.SetNode("quickCardEnabled", values);
        if (_quickCardDisabledWarning is not null) _quickCardDisabledWarning.IsOpen = !QuickCards.Ids.Any(QuickCardEnabled);
        Changed();
    }

    private void RenderQuickCards()
    {
        if (_currentPage == "quickCardsWeather")
        {
            RenderQuickCardsWeather();
            return;
        }

        RenderQuickCardOrder();
        RenderQuickCardAppearance();
        RenderQuickCardMotion();
        RenderQuickCardResources();
    }

    private static StackPanel CardColumn(string title, params FrameworkElement[] editors)
    {
        var column = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        column.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var editor in editors) column.Children.Add(editor);
        return column;
    }

    private void RenderQuickCardAppearance()
    {
        var material = Section("卡片外观");
        var font = new ComboBox { Header = "卡片字体", IsEditable = true, IsTextSearchEnabled = true, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        AutomationProperties.SetName(font, "卡片字体");
        AutomationProperties.SetAutomationId(font, "setting-cardFontFamily");
        foreach (var option in _fontOptions) font.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Value });
        var current = _media.Text("cardFontFamily", "Microsoft YaHei UI");
        var selectedFont = font.Items.OfType<ComboBoxItem>().FirstOrDefault(item => string.Equals(item.Tag as string, current, StringComparison.OrdinalIgnoreCase));
        if (selectedFont is null) { selectedFont = new ComboBoxItem { Content = current, Tag = current }; font.Items.Add(selectedFont); }
        font.SelectedItem = selectedFont;
        font.Text = selectedFont.Content?.ToString() ?? current;
        var displayedFont = font.Text;
        RegisterSettingReadback(font, _media, "cardFontFamily", () => {
            var value = _media.Text("cardFontFamily", "Microsoft YaHei UI");
            var item = font.Items.OfType<ComboBoxItem>().FirstOrDefault(option => string.Equals(option.Tag as string, value, StringComparison.OrdinalIgnoreCase));
            if (item is null) { item = new ComboBoxItem { Content = value, Tag = value }; font.Items.Add(item); }
            font.SelectedItem = item; font.Text = item.Content?.ToString() ?? value;
            displayedFont = font.Text;
        });
        void CommitCardFont(string value)
        {
            if (_refreshingControls) return;
            value = value.Trim();
            var known = _fontOptions.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.OrdinalIgnoreCase) || string.Equals(option.Label, value, StringComparison.OrdinalIgnoreCase));
            value = known.Value ?? value;
            if (value.Length is 0 or >= 32) { ShowError("请选择字体或输入不超过 31 个字符的字体名称。"); return; }
            displayedFont = known.Label ?? value;
            _media.Set("cardFontFamily", value); Changed();
        }
        font.SelectionChanged += (_, _) => { if (font.SelectedItem is ComboBoxItem item && item.Tag is string name) CommitCardFont(name); };
        font.TextSubmitted += (_, args) => { CommitCardFont(args.Text); args.Handled = true; };
        font.LostFocus += (_, _) => { if (font.Text != displayedFont) CommitCardFont(font.Text); };

        var materialPicker = new ComboBox { Header = "卡片材质", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        foreach (var option in CardMaterials) materialPicker.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Id });
        materialPicker.SelectedItem = materialPicker.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == DraftCardMaterial);
        AutomationProperties.SetName(materialPicker, "卡片材质");
        AutomationProperties.SetAutomationId(materialPicker, "setting-cardMaterial");
        material.Children.Add(ResponsiveFields([font, materialPicker]));
        if (_fontOptions.Count == 0) material.Children.Add(Copy("字体列表不可用，可直接输入已安装的字体名称。"));
        var glass = new StackPanel { Spacing = 10 };
        var blur = new Slider { Header = "透明 — 模糊", Minimum = 0, Maximum = 100, StepFrequency = 1, Value = DraftCardGlassBlur * 100, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(blur, "液态玻璃透明到模糊");
        AutomationProperties.SetAutomationId(blur, "setting-cardGlassBlur");
        blur.ValueChanged += (_, _) => { if (_refreshingControls) return; _media.Set("cardGlassBlur", blur.Value / 100); Changed(); PreviewCardMica(DraftCardMicaTuning); };
        RegisterSettingReadback(blur, _media, "cardGlassBlur", () => blur.Value = DraftCardGlassBlur * 100);
        glass.Children.Add(blur);
        glass.Children.Add(Copy("浅色和深色共用模糊度。若截图或录屏中看不到卡片，可改用 Mica 或纯色。"));
        material.Children.Add(glass);
        AutomationProperties.SetAutomationId(material, "section-cardMica");
        if (CanPreviewCardMaterial) ActivateCardMicaPreview(DraftCardMicaTuning);
        _micaStatus = Copy("");
        AutomationProperties.SetAutomationId(_micaStatus, "cardMicaStatus");
        material.Children.Add(_micaStatus);
        var mica = new StackPanel { Spacing = 10 };
        material.Children.Add(mica);
        mica.Children.Add(Copy("Mica 从壁纸取色，不透出后方窗口。切换界面主题可预览另一组参数。"));
        var vivid = SettingsToggle.Compact(DraftCardMicaVivid, "自定义 Mica", "setting-cardMicaVivid");
        mica.Children.Add(SettingsToggle.WithLabel("自定义 Mica", "关闭后使用系统默认效果，保留以下参数。", vivid));
        Slider MicaSlider(string name, string key)
        {
            var slider = new Slider
            {
                Minimum = 0, Maximum = 100, StepFrequency = 1,
                SnapsTo = SliderSnapsTo.StepValues, IsThumbToolTipEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Value = Math.Round(_media.Number(key, DefaultMicaValue(key)) * 100)
            };
            AutomationProperties.SetName(slider, name);
            AutomationProperties.SetAutomationId(slider, "setting-" + key);
            void UpdateLabel() => slider.Header = $"{(key.Contains("Luminosity") ? "明暗调和" : "中性色遮罩")} · {slider.Value:0}%";
            UpdateLabel();
            slider.ValueChanged += (_, _) => {
                UpdateLabel();
                if (_refreshingControls) return;
                // Preserve the finer precision of every value the user did not edit.
                _media.Set(key, slider.Value / 100); Changed(); PreviewCardMica(DraftCardMicaTuning);
            };
            RegisterSettingReadback(slider, _media, key, () => {
                slider.Value = Math.Round(_media.Number(key, DefaultMicaValue(key)) * 100);
                UpdateLabel();
            });
            return slider;
        }
        var lightTint = MicaSlider("浅色模式卡片 Mica 中性色遮罩", "cardMicaTintOpacity");
        var lightLuminosity = MicaSlider("浅色模式卡片 Mica 明暗调和", "cardMicaLuminosityOpacity");
        var darkTint = MicaSlider("深色模式卡片 Mica 中性色遮罩", "cardMicaDarkTintOpacity");
        var darkLuminosity = MicaSlider("深色模式卡片 Mica 明暗调和", "cardMicaDarkLuminosityOpacity");
        mica.Children.Add(ResponsiveFields([
            CardColumn("浅色模式", lightTint, lightLuminosity),
            CardColumn("深色模式", darkTint, darkLuminosity)
        ]));
        if (CardHighContrast || !VividMicaBackdrop.IsSupported)
            mica.Children.Add(new InfoBar {
                Severity = InfoBarSeverity.Informational, IsOpen = true, IsClosable = false,
                Title = CardHighContrast ? "高对比度模式已启用" : "当前系统不支持 Mica",
                Message = "材质调节暂不可用；卡片会继续使用系统回退色，文字和控件保持可读。"
            });
        void RefreshMaterial()
        {
            glass.Visibility = DraftCardMaterial == "LiquidGlass" ? Visibility.Visible : Visibility.Collapsed;
            mica.Visibility = DraftCardMaterial == "Mica" ? Visibility.Visible : Visibility.Collapsed;
            foreach (var slider in new[] { lightTint, lightLuminosity, darkTint, darkLuminosity })
                slider.IsEnabled = !CardHighContrast && VividMicaBackdrop.IsSupported && DraftCardMicaVivid;
            UpdateCardMicaPreviewSurface();
            UpdateMicaStatus();
        }
        materialPicker.SelectionChanged += (_, _) => {
            if (_refreshingControls || materialPicker.SelectedItem is not ComboBoxItem item) return;
            _media.Set("cardMaterial", (string)item.Tag); Changed(); RefreshMaterial();
        };
        vivid.Toggled += (_, _) => {
            if (_refreshingControls) return;
            _media.Set("cardMicaVivid", vivid.IsOn); Changed(); RefreshMaterial();
        };
        RegisterSettingReadback(materialPicker, _media, "cardMaterial", () => {
            materialPicker.SelectedItem = materialPicker.Items.OfType<ComboBoxItem>().First(item => (string)item.Tag == DraftCardMaterial);
            RefreshMaterial();
        });
        RegisterSettingReadback(vivid, _media, "cardMicaVivid", () => { vivid.IsOn = DraftCardMicaVivid; RefreshMaterial(); });
        RefreshMaterial();
    }

    private void RenderQuickCardOrder()
    {
        var section = Section("显示与排列", "拖动手柄可排序或换列，Alt + ↑ / ↓ 可在本列排序。关闭卡片后保留位置。");
        var list = new Grid { ColumnSpacing = 10, Tag = "quick-card-columns" };
        list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var panels = new[] { new StackPanel { Spacing = 10 }, new StackPanel { Spacing = 10 } };
        var empty = new[] { BuildQuickCardEmptyCell(0), BuildQuickCardEmptyCell(1) };
        var leftColumn = CardColumn("左列", panels[0]);
        var rightColumn = CardColumn("右列", panels[1]);
        for (var column = 0; column < panels.Length; column++) panels[column].Children.Add(empty[column]);
        AddCardRow(list, leftColumn, 0);
        AddCardRow(list, rightColumn, 1);
        // Stack whole columns before the handle, switch and menu crowd out the label.
        list.SizeChanged += (_, args) =>
        {
            const double minimumColumnWidth = 260;
            var stacked = args.NewSize.Width < 2 * minimumColumnWidth + list.ColumnSpacing;
            if (stacked == (Grid.GetRow(rightColumn) == 1)) return;
            list.RowSpacing = stacked ? 10 : 0;
            Grid.SetColumn(rightColumn, stacked ? 0 : 1);
            Grid.SetRow(rightColumn, stacked ? 1 : 0);
            Grid.SetColumnSpan(leftColumn, stacked ? 2 : 1);
            Grid.SetColumnSpan(rightColumn, stacked ? 2 : 1);
        };

        // Keep the original controls alive as cards change columns. Their
        // position labels and menu commands must follow the card's new slot.
        var cells = QuickCards.Ids.ToDictionary(id => id, BuildQuickCardCell);
        void RefreshOrder()
        {
            var focused = _root.XamlRoot is null ? null : FocusManager.GetFocusedElement(_root.XamlRoot) as Control;
            var restoreFocus = focused is not null && _cardOrderCells.Any(cell => cell.Cell.Child is Grid row && row.Children.Contains(focused));
            _cardOrderCells.Clear();
            var (left, right) = QuickCardLayout();
            foreach (var (columnIds, column) in new[] { (left, 0), (right, 1) })
            {
                var panel = panels[column];
                for (var slot = 0; slot < columnIds.Count; slot++)
                {
                    var cell = cells[columnIds[slot]];
                    cell.UpdatePosition(column, slot, columnIds.Count);
                    if (panel.Children.IndexOf(cell.Surface) != slot)
                    {
                        if (cell.Surface.Parent is Panel old) old.Children.Remove(cell.Surface);
                        panel.Children.Insert(slot, cell.Surface);
                    }
                    _cardOrderCells.Add((cell.Surface, column, slot));
                }
                _cardOrderCells.Add((empty[column], column, columnIds.Count));
            }
            if (restoreFocus)
                DispatcherQueue.TryEnqueue(() => { if (!_closed && focused!.IsLoaded) focused.Focus(FocusState.Programmatic); });
        }
        RefreshOrder();
        RegisterReadback(list, () => new JsonArray(_media.Get("quickCardOrder"), _media.Get("quickCardColumns")).ToJsonString(), RefreshOrder);
        RegisterSettingReadback(list, _media, "quickCardEnabled", () => {
            foreach (var (id, cell) in cells) cell.Enabled.IsOn = QuickCardEnabled(id);
        });
        section.Children.Add(list);
        section.Children.Add(Copy("更新提示卡固定在最右侧，不参与排序。"));

        var warning = new InfoBar {
            Severity = InfoBarSeverity.Warning, IsClosable = false,
            IsOpen = !QuickCards.Ids.Any(QuickCardEnabled),
            Title = "所有普通卡片均已关闭",
            Message = "可随时打开上方开关，重新显示卡片。"
        };
        _quickCardDisabledWarning = warning;
        section.Children.Add(warning);
        RegisterSettingReadback(warning, _media, "quickCardEnabled", () => warning.IsOpen = !QuickCards.Ids.Any(QuickCardEnabled));
    }

    private void RenderQuickCardMotion()
    {
        var motion = Section("进出动画");
        double ReadAnimationSpeed() => Math.Clamp(_media.Number("quickCardAnimationSpeedPercent", QuickCards.DefaultSpeed),
            QuickCards.MinimumSpeed, QuickCards.MaximumSpeed);
        var speed = new Slider
        {
            Minimum = QuickCards.MinimumSpeed, Maximum = QuickCards.MaximumSpeed, StepFrequency = 10, SmallChange = 10, LargeChange = 50,
            Value = ReadAnimationSpeed(),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(speed, "卡片动画速度百分比");
        AutomationProperties.SetAutomationId(speed, "setting-quickCardAnimationSpeedPercent");
        void UpdateSpeedLabel() => speed.Header = $"动画速度 · {speed.Value / 100:0.0}×";
        UpdateSpeedLabel();
        speed.ValueChanged += (_, _) =>
        {
            UpdateSpeedLabel();
            if (_refreshingControls) return;
            _media.Set("quickCardAnimationSpeedPercent", (int)Math.Round(speed.Value));
            Changed();
        };
        RegisterSettingReadback(speed, _media, "quickCardAnimationSpeedPercent", () => {
            speed.Value = ReadAnimationSpeed();
            UpdateSpeedLabel();
        });

        var frameRates = QuickCards.FrameRates;
        var frameRate = new ComboBox { Header = "目标帧率", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
        foreach (var fps in frameRates) frameRate.Items.Add(fps == 0 ? "跟随屏幕（最高 240 FPS）" : $"{fps} FPS");
        var selectedFps = frameRates.IndexOf((int)_media.Number("quickCardAnimationFps"));
        frameRate.SelectedIndex = selectedFps >= 0 ? selectedFps : 0;
        AutomationProperties.SetName(frameRate, "卡片动画目标帧率");
        AutomationProperties.SetAutomationId(frameRate, "setting-quickCardAnimationFps");
        frameRate.SelectionChanged += (_, _) =>
        {
            if (_refreshingControls || frameRate.SelectedIndex < 0) return;
            _media.Set("quickCardAnimationFps", frameRates[frameRate.SelectedIndex]);
            Changed();
        };
        RegisterSettingReadback(frameRate, _media, "quickCardAnimationFps", () => {
            var index = frameRates.IndexOf((int)_media.Number("quickCardAnimationFps"));
            frameRate.SelectedIndex = index >= 0 ? index : 0;
        });
        var speedField = new StackPanel { Spacing = 6 };
        speedField.Children.Add(speed);
        speedField.Children.Add(Copy("0.5× 至 3×，默认 1.5×。系统关闭动画时，卡片立即显示或隐藏。", 13));
        var frameRateField = new StackPanel { Spacing = 6 };
        frameRateField.Children.Add(frameRate);
        frameRateField.Children.Add(Copy("目标帧率也控制实时液态玻璃的背景采样频率。高帧率更流畅，也更耗资源。实际帧率受屏幕和系统负载影响。", 13));
        motion.Children.Add(ResponsiveFields([speedField, frameRateField]));
    }

    private void RenderQuickCardResources()
    {
        var performance = Section("后台资源", "两种模式都会在启动时静默预加载一次卡片。");
        var modes = new[] { "Resident", "OnDemand" };
        var mode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0, VerticalAlignment = VerticalAlignment.Top };
        mode.Items.Add("常驻（优先速度）");
        mode.Items.Add("按需（优先内存）");
        mode.SelectedIndex = Array.IndexOf(modes, _media.Text("quickCardResourceMode", "Resident")) is var selected && selected >= 0 ? selected : 0;
        AutomationProperties.SetName(mode, "后台资源模式");
        AutomationProperties.SetAutomationId(mode, "setting-quickCardResourceMode");
        mode.SelectionChanged += (_, _) =>
        {
            if (_refreshingControls || mode.SelectedIndex < 0) return;
            _media.Set("quickCardResourceMode", modes[mode.SelectedIndex]);
            Changed();
        };
        RegisterSettingReadback(mode, _media, "quickCardResourceMode", () => {
            var index = Array.IndexOf(modes, _media.Text("quickCardResourceMode", "Resident"));
            mode.SelectedIndex = index >= 0 ? index : 0;
        });
        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(Copy("常驻模式在卡片隐藏时继续更新画面，不播放动画。", 13));
        details.Children.Add(Copy("按需模式在隐藏时停止绘制，闲置 10 分钟后释放窗口和绘图缓存，再次打开时重新加载。", 13));
        performance.Children.Add(ResponsiveFields([mode, details]));
    }

    private void RenderQuickCardsWeather()
    {
        var enabled = QuickCardEnabled("weather");
        var status = Section("天气卡状态");
        var enabledStatus = new TextBlock { Text = enabled ? "已启用" : "未启用", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        status.Children.Add(enabledStatus);
        RegisterSettingReadback(enabledStatus, _media, "quickCardEnabled", () => enabledStatus.Text = QuickCardEnabled("weather") ? "已启用" : "未启用");
        status.Children.Add(Copy("天气卡的启停开关位于“快捷卡片 → 卡片与顺序”的天气行。此处配置来源、城市和连接。"));

        RenderWeatherSettings();
    }

    private sealed record QuickCardRow(Border Surface, ToggleSwitch Enabled, Action<int, int, int> UpdatePosition);

    private QuickCardRow BuildQuickCardCell(string id)
    {
        var column = 0;
        var definition = QuickCardPresentation(id);
        Border? surface = null;
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 10, 8, 10), MinHeight = 64, Tag = "CardPriorityRowContent" };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var handle = new PointerDragButton
        {
            Content = ReorderDots(),
            DragLabel = definition.Label,
            Width = 32,
            Height = 36,
            Padding = new Thickness(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Tag = "card:" + id
        };
        AutomationProperties.SetAutomationId(handle, "quick-card-handle-" + id);
        ToolTipService.SetToolTip(handle, "拖动调整卡片顺序；Alt + ↑ / ↓ 在本列内调整");
        handle.StartPointerDrag = (source, args) => StartQuickCardPointerDrag(source, id, args, surface);
        AddCardRow(row, handle, 0);

        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var heading = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.Children.Add(new FontIcon { Glyph = definition.Glyph, FontSize = 16, Width = 18, VerticalAlignment = VerticalAlignment.Center });
        var title = new TextBlock { Text = definition.Label, FontSize = 14, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 1);
        heading.Children.Add(title);
        labels.Children.Add(heading);
        var position = new TextBlock
        {
            FontSize = 12,
            Opacity = .72,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        labels.Children.Add(position);
        AddCardRow(row, labels, 1);

        var enabled = SettingsToggle.Compact(QuickCardEnabled(id), "启用" + definition.Label,
            "quick-card-enabled-" + id, changed: value => ToggleQuickCard(id, value));
        void MoveWithKeyboard(object sender, KeyRoutedEventArgs args)
        {
            if ((InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
                return;
            var direction = args.Key switch { Windows.System.VirtualKey.Up => -1, Windows.System.VirtualKey.Down => 1, _ => 0 };
            if (direction == 0) return;
            MoveQuickCardWithinColumn(id, column, direction);
            args.Handled = true;
        }
        handle.KeyDown += MoveWithKeyboard;
        enabled.KeyDown += MoveWithKeyboard;
        AddCardRow(row, enabled, 2);

        var menu = ThemeFlyout(new MenuFlyout());
        var up = new MenuFlyoutItem { Text = "提高优先级" };
        var down = new MenuFlyoutItem { Text = "降低优先级" };
        up.Click += (_, _) => MoveQuickCardWithinColumn(id, column, -1);
        down.Click += (_, _) => MoveQuickCardWithinColumn(id, column, 1);
        menu.Items.Add(up);
        menu.Items.Add(down);
        var more = new Button
        {
            Content = new FontIcon { Glyph = "\uE712", FontSize = 16 },
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Flyout = menu,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(more, "quick-card-more-" + id);
        AutomationProperties.SetName(more, definition.Label + "的更多操作");
        AddCardRow(row, more, 3);

        surface = UiThemeStyles.Apply(new Border
        {
            Child = row,
            MinHeight = 64,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = id
        }, "SettingsSourceSurface");
        AutomationProperties.SetAutomationId(surface, "quick-card-row-" + id);
        surface.ContextFlyout = menu;
        return new QuickCardRow(surface, enabled, (lane, slot, count) =>
        {
            column = lane;
            position.Text = $"{(lane == 0 ? "左列" : "右列")} · 第 {slot + 1} 位";
            AutomationProperties.SetName(handle, $"{definition.Label}，{position.Text}，拖动排序，Alt 加上下方向键调整");
            up.IsEnabled = slot > 0;
            down.IsEnabled = slot + 1 < count;
        });
    }

    private Border BuildQuickCardEmptyCell(int column) => UiThemeStyles.Apply(new Border
    {
        Child = new TextBlock
        {
            Text = "拖到这里",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = .55,
            FontSize = 12
        },
        MinHeight = 64,
        CornerRadius = new CornerRadius(6),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        Tag = "quick-card-empty:" + column
    }, "SettingsDropPlaceholder");

    private void MoveQuickCardWithinColumn(string id, int column, int direction)
    {
        CancelReorder();
        var (left, right) = QuickCardLayout();
        var list = column == 0 ? left : right;
        var index = list.IndexOf(id);
        var target = index + direction;
        if (index < 0 || target < 0 || target >= list.Count) return;
        list.RemoveAt(index);
        list.Insert(target, id);
        SetQuickCardLayout(left, right);
    }

    private bool StartQuickCardPointerDrag(PointerDragButton source, string id, PointerRoutedEventArgs args, Border? surface)
    {
        if (_busy) return false;
        return _pointerReorder?.Begin(source, args, null, point => MoveQuickCardDrag(id, point),
            point => FinishQuickCardDrag(id, point), surface,
            () => PointerReorder.CreateDragGhost(
                QuickCardPresentation(id).Glyph,
                QuickCardPresentation(id).Label,
                "快捷卡片")) == true;
    }

    private (Border Cell, int Column, int Gap)? FindQuickCardDropTarget(Windows.Foundation.Point point)
    {
        if (_pageScroll is null || !ContainsPoint(_pageScroll, point)) return null;
        foreach (var (cell, column, slot) in _cardOrderCells)
        {
            var bounds = PointerReorder.LayoutBounds(cell, _navigation);
            // Half of the 10-DIP gutter belongs to each adjacent item.
            if (point.X >= bounds.X - 5 && point.X < bounds.Right + 5 &&
                point.Y >= bounds.Y - 5 && point.Y < bounds.Bottom + 5)
            {
                var count = _cardOrderCells.Count(item => item.Column == column) - 1;
                return (cell, column, CardTargetGap(slot, count, point.Y > bounds.Y + bounds.Height / 2));
            }
        }
        return null;
    }

    private void MoveQuickCardDrag(string id, Windows.Foundation.Point point)
    {
        if (_busy) { CancelReorder(); return; }
        var target = FindQuickCardDropTarget(point);
        foreach (var (cell, _, _) in _cardOrderCells)
        {
            if (cell.Tag is string tag && tag.StartsWith("quick-card-empty:", StringComparison.Ordinal)) cell.Opacity = 1;
        }
        _pointerReorder?.HideInsertion();
        if (target is { Column: var targetColumn, Gap: var targetGap })
        {
            var (origin, sourceColumn, sourceIndex) = _cardOrderCells.FirstOrDefault(item => Equals(item.Cell.Tag, id));
            if (origin is not null)
            {
                FrameworkElement[] Lane(int column) => _cardOrderCells
                    .Where(item => item.Column == column).Select(item => (FrameworkElement)item.Cell).SkipLast(1).ToArray();
                var sourceRows = Lane(sourceColumn);
                var targetRows = sourceColumn == targetColumn ? sourceRows : Lane(targetColumn);
                var extent = origin.ActualHeight + 10;
                _pointerReorder?.PreviewGap(sourceRows[sourceIndex], sourceRows, sourceIndex,
                    targetGap, extent, sourceColumn == targetColumn ? null : targetRows);
                // A shifted last row occupies the old empty tile. Hide that tile
                // so its text/background cannot show through the moving card.
                if (sourceColumn != targetColumn && targetGap < targetRows.Length)
                    _cardOrderCells.Single(cell => cell.Column == targetColumn && cell.Slot == targetRows.Length).Cell.Opacity = 0;
                // The highlighted vacancy is the final slot after removing the
                // dragged item, while pointer hits retain pre-removal gap semantics.
                var finalSlot = ReorderSequence.InsertionIndex(sourceColumn == targetColumn ? sourceIndex : -1, targetGap, targetRows.Length);
                var anchor = _cardOrderCells.Single(cell => cell.Column == targetColumn && cell.Slot == finalSlot).Cell;
                _pointerReorder?.ShowDropZone(PointerReorder.LayoutBounds(anchor, _navigation));
            }
        }
        else _pointerReorder?.ClearRowPreview();
        SetHeaderStatus(target is null ? "拖到任一列 · Esc 取消" : "松开放到高亮位置");
    }

    private void FinishQuickCardDrag(string id, Windows.Foundation.Point point)
    {
        if (_busy || FindQuickCardDropTarget(point) is not { Column: var column, Gap: var gap }) return;
        var (left, right) = QuickCardLayout();
        var moved = MoveQuickCardToGap(left, right, id, column, gap);
        if (moved.Left.SequenceEqual(left) && moved.Right.SequenceEqual(right)) return;
        SetQuickCardLayout(moved.Left, moved.Right);
    }

    private static int CardTargetGap(int slot, int columnCount, bool lowerHalf) =>
        slot >= columnCount ? columnCount : Math.Clamp(slot + (lowerHalf ? 1 : 0), 0, columnCount);

    private static (List<string> Left, List<string> Right) MoveQuickCardToGap(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right,
        string id,
        int targetColumn,
        int targetGap)
    {
        var resultLeft = left.ToList();
        var resultRight = right.ToList();
        var sourceColumn = resultLeft.Contains(id) ? 0 : resultRight.Contains(id) ? 1 : -1;
        if (sourceColumn < 0 || targetColumn is not (0 or 1)) return (resultLeft, resultRight);
        var source = sourceColumn == 0 ? resultLeft : resultRight;
        var target = targetColumn == 0 ? resultLeft : resultRight;
        var sourceIndex = source.IndexOf(id);
        var insertion = ReorderSequence.InsertionIndex(sourceColumn == targetColumn ? sourceIndex : -1, targetGap, target.Count);
        source.RemoveAt(sourceIndex);
        target.Insert(insertion, id);
        return (resultLeft, resultRight);
    }

    internal static (string[] Left, string[] Right) ProbeQuickCardMove(
        string[] left,
        string[] right,
        string id,
        int targetColumn,
        int targetGap)
    {
        var moved = MoveQuickCardToGap(left, right, id, targetColumn, targetGap);
        return (moved.Left.ToArray(), moved.Right.ToArray());
    }

    private static void AddCardRow(Grid row, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        row.Children.Add(element);
    }
}
