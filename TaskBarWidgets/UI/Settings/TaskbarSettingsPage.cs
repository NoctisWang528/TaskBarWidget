using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Text.Json.Nodes;
using Windows.System;
using Windows.UI;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private PointerReorder? _pointerReorder;
    private readonly Canvas _dragOverlay = new() { IsHitTestVisible = false };
    private Border? _previewFrame;
    private readonly List<ModuleDropTarget> _moduleDropTargets = [];
    private sealed record ModuleDropTarget(Border Surface, int? Row, StackPanel? Chips)
    {
        // Drag previews only translate chips. The order stays fixed until the next layout readback.
        public PointerDragButton[] Items { get; set; } = [];
        public IEnumerable<PointerDragButton> Buttons => Surface.Child is GridView pool ? pool.Items.OfType<PointerDragButton>() : Items;
    }
    private void InitializeModuleGestures()
    {
        if (!_root.Children.Contains(_titleBar)) _root.Children.Add(_titleBar);
        _root.Children.Add(_navigation); Grid.SetRow(_navigation, 1);
        Grid.SetRow(_dragOverlay, 1); // Pointer coordinates are relative to navigation, below the title bar.
        _root.Children.Add(_dragOverlay);
        _pointerReorder = new PointerReorder(_navigation, _dragOverlay, ResetReorderFeedback, scroll: AutoScrollDrag);
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) _pointerReorder.Cancel("deactivated"); };
    }
    private void RenderTaskbar()
    {
        var preview = Section("任务栏预览", "示例数值随布局更新。透明背景用对比色示意。");
        _preview = new StackPanel { Tag = "TaskbarPreview", Spacing = 2, Padding = new Thickness(12), MinWidth = 48, MinHeight = 48, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var previewScroll = new ScrollViewer { Content = _preview, MinHeight = 64, HorizontalContentAlignment = HorizontalAlignment.Center, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        _previewFrame = UiThemeStyles.Apply(new Border { Tag = "TaskbarPreviewFrame", Child = previewScroll, MinHeight = 68, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Background = new SolidColorBrush(PreviewBackdrop()) }, "SettingsStroke");
        preview.Children.Add(_previewFrame);
        RenderPreview();
        var combinations = Section("显示组合", "拖动模块调整位置，点按模块编辑标签和颜色。");
        if (NativeFields().FirstOrDefault(field => Text(field["key"]) == "taskbar.horizontal_arrange") is { } mode)
        {
            var descriptor = (JsonObject)mode.DeepClone();
            descriptor["label"] = "单行显示";
            descriptor["description"] = "关闭后分两行显示，上下按列对齐。";
            combinations.Children.Add(FieldEditor(descriptor, _native));
        }
        if (NativeFields().FirstOrDefault(field => Text(field["key"]) == "taskbar.status_ring") is { } ring)
        {
            var descriptor = (JsonObject)ring.DeepClone();
            descriptor["label"] = "左侧状态环";
            descriptor["description"] = "双行布局时跨两行显示。";
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(FieldEditor(descriptor, _native));
            var edit = ActionButton("自定义状态环", () => { ShowPage("statusRing"); return Task.CompletedTask; });
            AutomationProperties.SetAutomationId(edit, "open-status-ring");
            Grid.SetColumn(edit, 1);
            row.Children.Add(edit);
            combinations.Children.Add(row);
        }
        var lanes = new StackPanel { Spacing = 10 };
        combinations.Children.Add(lanes);
        _native.TaskbarPeripheralId = _media.PeripheralId;
        _native.ModuleEditsRestored = () => QueueSettingsSync();
        var pool = Section("可用模块", "拖入上方组合即可显示。拖回这里会保留标签和颜色。");
        var available = new GridView { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };
        var peripheralHint = Copy("");
        pool.Children.Add(peripheralHint);
        var peripheral = ModuleChip(null, "外设电量");
        available.Items.Add(peripheral);
        var poolSurface = UiThemeStyles.Apply(new Border { Child = available, MinHeight = 52, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9) }, "SettingsStroke");
        pool.Children.Add(poolSurface);
        void RefreshLayout()
        {
            var focused = _root.XamlRoot is null ? null : FocusManager.GetFocusedElement(_root.XamlRoot) as PointerDragButton;
            var restoreFocus = _pendingModuleFocus is null && focused is not null &&
                _moduleDropTargets.Any(target => target.Buttons.Contains(focused));
            var rowCount = _layout is null ? 0 : _layout.SingleRow ? 1 : 2;
            if (_moduleDropTargets.Count != rowCount + 1)
            {
                _moduleDropTargets.Clear();
                lanes.Children.Clear();
                for (var row = 0; row < rowCount; row++)
                {
                    var lane = new Grid { ColumnSpacing = 12 };
                    lane.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    lane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var label = Copy(rowCount == 1 ? "单行" : row == 0 ? "上行" : "下行", 13);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    lane.Children.Add(label);
                    var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, MinHeight = 38 };
                    var viewer = new ScrollViewer { Content = chips, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
                    var drop = UiThemeStyles.Apply(new Border { Tag = "ModuleLane:" + row, Child = viewer, MinHeight = 52, Padding = new Thickness(7, 6, 7, 6), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1) }, "SettingsSourceSurface");
                    AutomationProperties.SetName(viewer, label.Text + "组合");
                    _moduleDropTargets.Add(new ModuleDropTarget(drop, row, chips));
                    Grid.SetColumn(drop, 1);
                    lane.Children.Add(drop);
                    lanes.Children.Add(lane);
                }
                _moduleDropTargets.Add(new ModuleDropTarget(poolSurface, null, null));
            }

            var modules = _layout?.Ordered().ToLookup(module => _layout.Enabled(module.Id) ? _layout.Row(module.Id) : -1);
            var choices = PeripheralChoices();
            var titles = choices.ToDictionary(choice => choice.Id, choice => choice.Title, StringComparer.Ordinal);
            var existing = _moduleDropTargets.SelectMany(target => target.Items)
                .ToDictionary(button => ((string)button.Tag, button.DragLabel));
            for (var row = 0; row < rowCount; row++)
            {
                var buttons = modules![row].Select(module => {
                    var title = titles.GetValueOrDefault(module.Id, module.Name);
                    return existing.GetValueOrDefault((module.Id, title)) ?? ModuleChip(module.Id, title);
                });
                UpdateModuleLane(_moduleDropTargets[row], buttons.ToArray());
            }
            var unused = modules?[-1].Where(module => !module.IsBattery).ToList() ?? [];
            if (available.Items.Count != unused.Count + 1 ||
                !available.Items.OfType<PointerDragButton>().Skip(1).Select(button => ((string)button.Tag, button.DragLabel))
                    .SequenceEqual(unused.Select(module => (module.Id, module.Name))))
            {
                while (available.Items.Count > 1) available.Items.RemoveAt(available.Items.Count - 1);
                foreach (var module in unused) available.Items.Add(ModuleChip(module.Id, module.Name));
            }
            peripheral.IsEnabled = choices.Any(choice => choice.Available);
            peripheralHint.Text = _native.HasMissingModuleEdits ? "部分外设已离线，重新检测到设备后将继续保存更改。" :
                peripheral.IsEnabled ? "可重复添加「外设电量」，点按已添加的模块选择设备和文字。" :
                choices.Any(choice => choice.Detected) ? "可用的电量模块已全部添加。移除后可重新添加。" :
                CurrentPeripheralInventory is null ? "等待外设列表…" :
                "未检测到可用外设。接入设备后即可添加外设电量。";
            if (restoreFocus && focused!.FocusState == FocusState.Unfocused) FocusModule(focused.Tag as string);
        }
        RefreshLayout();
        RegisterReadback(lanes, TaskbarLayoutSignature, RefreshLayout);
        RenderNativeGroups("taskbar");
    }
    private static void UpdateModuleLane(ModuleDropTarget lane, PointerDragButton[] buttons)
    {
        var children = lane.Chips!.Children;
        if (children.Count > 0 && lane.Items.SequenceEqual(buttons)) return;
        if (lane.Items.Length == 0) children.Clear(); // Empty lane hint.
        lane.Items = buttons;
        for (var i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            if (i < children.Count && ReferenceEquals(children[i], button)) continue;
            // A removal or forward move shifts the suffix left. Leave those neighbors attached.
            if (i + 1 < children.Count && ReferenceEquals(children[i + 1], button))
            {
                children.RemoveAt(i);
                continue;
            }
            if (button.Parent is Panel previous) previous.Children.Remove(button);
            children.Insert(i, button);
        }
        while (children.Count > buttons.Length) children.RemoveAt(children.Count - 1);
        if (buttons.Length == 0) children.Add(Copy("拖入模块或从属性中添加"));
    }
    private string TaskbarLayoutSignature() => System.Text.Json.JsonSerializer.Serialize(new {
        SingleRow = _layout?.SingleRow,
        SharedColor = _layout?.SharedColorKey,
        InventoryReady = CurrentPeripheralInventory is not null,
        Peripherals = PeripheralChoices(),
        _native.HasMissingModuleEdits,
        Modules = _layout?.Ordered().Select(module => new { module.Id, module.Name, Enabled = _layout.Enabled(module.Id), Row = _layout.Row(module.Id) }).ToArray()
    });
    private long? _moduleDragSchema;
    private bool StartModulePointerDrag(PointerDragButton source, string? id, PointerRoutedEventArgs args)
    {
        if (_busy || _pointerReorder?.Begin(source, args, () => ActivateModule(id),
            point => MoveModulePointerDrag(source, point), point => FinishModulePointerDrag(id, point)) != true) return false;
        _moduleDragSchema = _nativeSchemaVersion;
        return true;
    }
    private static FrameworkElement[] LaneItems(ModuleDropTarget? target) =>
        target?.Items ?? [];

    private (int Gap, double X) ModuleGap(ModuleDropTarget target, FrameworkElement[] chips, double pointerX)
    {
        var x = target.Surface.TransformToVisual(_navigation).TransformPoint(default).X + 10;
        for (var i = 0; i < chips.Length; i++)
        {
            var chip = chips[i];
            var slot = PointerReorder.LayoutBounds(chip, _navigation);
            var start = slot.X + chip.Margin.Left;
            if (pointerX <= start + chip.ActualWidth / 2) return (i, start);
            x = start + chip.ActualWidth + chip.Margin.Right + target.Chips!.Spacing + chip.Margin.Left;
        }
        return (chips.Length, x);
    }

    private void MoveModulePointerDrag(Button source, Windows.Foundation.Point point)
    {
        if (_busy || _pointerReorder is null) { CancelReorder(); return; }
        _split.IsPaneOpen = false;
        var destination = FindModuleDropTarget(point);
        var parent = source.Parent;
        var from = _moduleDropTargets.FirstOrDefault(item => item.Chips is not null && item.Chips == parent);
        var sourceItems = LaneItems(from);
        var index = Array.IndexOf(sourceItems, source);
        if (destination?.Chips is { } lane)
        {
            var sameRow = from == destination;
            var items = sameRow ? sourceItems : LaneItems(destination);
            var (gap, left) = ModuleGap(destination, items, point.X);
            var extent = source.ActualWidth + source.Margin.Left + source.Margin.Right + lane.Spacing;
            _pointerReorder.PreviewGap(source, sourceItems, index, gap, extent, sameRow ? null : items, vertical: false);
            if (sameRow && index < gap) left -= extent;
            var bounds = destination.Surface.TransformToVisual(_navigation).TransformPoint(default);
            var min = bounds.X + 6;
            var max = Math.Max(min, bounds.X + destination.Surface.ActualWidth - 6);
            var x = Math.Clamp(left, min, Math.Max(min, max - 4));
            _pointerReorder.ShowDropZone(new Windows.Foundation.Rect(x,
                bounds.Y + (destination.Surface.ActualHeight - source.ActualHeight) / 2,
                Math.Min(source.ActualWidth, max - x), source.ActualHeight));
        }
        else if (destination is not null && from?.Chips is { } original)
        {
            var extent = source.ActualWidth + source.Margin.Left + source.Margin.Right + original.Spacing;
            _pointerReorder.PreviewGap(source, sourceItems, index, 0, extent, [], vertical: false);
            _pointerReorder.HideInsertion();
            destination.Surface.BorderBrush = new SolidColorBrush(AccentColor());
        }
        else
        {
            _pointerReorder.ClearRowPreview();
            _pointerReorder.HideInsertion();
        }
        foreach (var target in _moduleDropTargets)
            if (target != destination && target.Row is null) target.Surface.ClearValue(Border.BorderBrushProperty);
        SetHeaderStatus(destination is null ? "拖到组合或可用模块 · Esc 取消" :
            destination.Row is null ? "移回可用模块，保留设置" : $"移至第 {destination.Row + 1} 行 · Esc 取消");
    }
    private bool ContainsPoint(FrameworkElement element, Windows.Foundation.Point point)
    {
        var origin = element.TransformToVisual(_navigation).TransformPoint(new Windows.Foundation.Point(0, 0));
        return element.ActualWidth > 0 && element.ActualHeight > 0 && point.X >= origin.X && point.X <= origin.X + element.ActualWidth && point.Y >= origin.Y && point.Y <= origin.Y + element.ActualHeight;
    }
    private ModuleDropTarget? FindModuleDropTarget(Windows.Foundation.Point point)
    {
        if (_pageScroll is null || !ContainsPoint(_pageScroll, point)) return null;
        if (_split.IsPaneOpen && _split.Pane is FrameworkElement pane && ContainsPoint(pane, point)) return null;
        return _moduleDropTargets.FirstOrDefault(target => ContainsPoint(target.Surface, point));
    }
    private void FinishModulePointerDrag(string? id, Windows.Foundation.Point point)
    {
        if (_busy || _layout is null || FindModuleDropTarget(point) is not { } target) { _pointerReorder?.Record("module-drop-rejected", "busy-or-no-target"); return; }
        if (id is null)
        {
            if (target.Row is int row)
            {
                var (gap, _) = ModuleGap(target, LaneItems(target), point.X);
                AddPeripheralModule(row, gap);
            }
            return;
        }
        if (!_layout.Modules.Any(module => module.Id == id)) return;
        if (target.Row is null)
        {
            if (!_layout.Enabled(id)) return;
            _layout.Remove(id);
            _pointerReorder?.Record("module-applied", "target=pool");
        }
        else {
            var chips = LaneItems(target);
            var (gap, _) = ModuleGap(target, chips, point.X);
            var source = Array.FindIndex(chips, chip => Equals(chip.Tag, id));
            var insertion = ReorderSequence.InsertionIndex(source, gap, chips.Length);
            if (source == insertion) return;
            _layout.Move(id, target.Row.Value, insertion);
            _pointerReorder?.Record("module-applied", $"target=row{target.Row.Value} index={insertion}");
        }
        CommitModuleChange(id);
    }
    private void CancelReorder()
    {
        if (_pointerReorder is { IsActive: true } or { GhostVisible: true } or { InsertionVisibility: Visibility.Visible })
            _pointerReorder.Cancel();
    }
    private bool AutoScrollDrag(Windows.Foundation.Point point, double seconds)
    {
        if (_pageScroll is null || !ContainsPoint(_pageScroll, point)) return false;
        var origin = _pageScroll.TransformToVisual(_navigation).TransformPoint(default);
        var dy = ReorderSequence.EdgeDelta(point.Y - origin.Y, _pageScroll.ActualHeight, 48, seconds);
        var y = Math.Clamp(_pageScroll.VerticalOffset + dy, 0, _pageScroll.ScrollableHeight);
        var moved = y != _pageScroll.VerticalOffset && _pageScroll.ChangeView(null, y, null, true);
        if (_currentPage != "taskbar") return moved;
        if (FindModuleDropTarget(point)?.Surface.Child is ScrollViewer viewer)
        {
            var left = viewer.TransformToVisual(_navigation).TransformPoint(default).X;
            var dx = ReorderSequence.EdgeDelta(point.X - left, viewer.ActualWidth, 40, seconds);
            var x = Math.Clamp(viewer.HorizontalOffset + dx, 0, viewer.ScrollableWidth);
            moved |= x != viewer.HorizontalOffset && viewer.ChangeView(x, null, null, true);
        }
        return moved;
    }
    internal string[] PointerGestureEntries => _pointerReorder?.Entries ?? [];
    internal JsonObject PointerProbeLayout => new(_native.Keys.Where(key => key.StartsWith("items.") && (key.EndsWith(".show") || key.EndsWith(".row") || key.EndsWith(".order"))).Select(key => new KeyValuePair<string, JsonNode?>(key, _native.Get(key))));
    internal PointerReorder ProbePointerReorder => _pointerReorder ?? throw new InvalidOperationException("Pointer reorder was not initialized.");
    internal void CancelPointerProbe() => _pointerReorder?.Cancel("probe-cleanup");
    private void ResetReorderFeedback()
    {
        foreach (var target in _moduleDropTargets) { target.Surface.ClearValue(Border.BorderBrushProperty); target.Surface.BorderThickness = new Thickness(1); }
        foreach (var (cell, _, _) in _cardOrderCells) {
            cell.ClearValue(Border.BorderBrushProperty); cell.BorderThickness = new Thickness(1);
            if (cell.Tag is string tag && tag.StartsWith("quick-card-empty:", StringComparison.Ordinal)) cell.Opacity = 1;
        }
        // Reset runs before a drop callback. Let the callback rebase its gap
        // first. A canceled gesture also needs to release deferred inventory.
        if (_moduleDragSchema is long schema && schema != _nativeSchemaVersion)
            DispatcherQueue.TryEnqueue(RefreshSettingControls);
        _moduleDragSchema = null;
        if (_peripheralPage is { RowsPending: true } pending)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (pending.RowsPending && CanReorderPeripheral(pending)) UpdatePeripheralRows(pending);
            });
        UpdateSaveStatus();
    }
    private static Color AccentColor() => Application.Current.Resources.TryGetValue("SystemAccentColor", out var accent) && accent is Color color ? color : Color.FromArgb(255, 0, 120, 212);
    private PointerDragButton ModuleChip(string? id, string title)
    {
        var button = new PointerDragButton { Content = title, DragLabel = title, CornerRadius = new CornerRadius(8), Height = 32, MinHeight = 32, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(2), Tag = id };
        AutomationProperties.SetName(button, id is null ? "外设电量，点按或拖入添加设备，Alt 加上下键选择组合行" :
            title + "，单击编辑属性；Alt 加方向键移动，Delete 移除，Enter 打开属性");
        ToolTipService.SetToolTip(button, id is null ? "点按或拖入添加一台外设" : title + " · 拖动排序，单击编辑属性");
        button.Click += (_, _) => ActivateModule(id);
        // Elevated WinUI processes cannot safely use OLE/DataPackage drag/drop. Keep the gesture inside this HWND.
        button.StartPointerDrag = (source, args) => StartModulePointerDrag(source, id, args);
        button.KeyDown += (_, args) => {
            var alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
            if (HandleModuleKey(id, args.Key, alt)) args.Handled = true;
        };
        return button;
    }
    private bool HandleModuleKey(string? id, VirtualKey key, bool alt)
    {
        if (_layout is null) return false;
        var remove = key == VirtualKey.Delete && id is not null && _layout.Enabled(id);
        if (!remove && (!alt || key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down))) return false;

        // Release capture before changing the draft so readback runs and a late release cannot commit again.
        CancelReorder();
        if (id is null)
            return AddPeripheralModule(key == VirtualKey.Down && !_layout.SingleRow ? 1 : 0, key == VirtualKey.Left ? 0 : int.MaxValue);
        if (!_layout.Modules.Any(module => module.Id == id)) return false;
        if (remove) _layout.Remove(id);
        else
        {
            var row = _layout.Row(id);
            var position = _layout.InRow(row).FindIndex(item => item.Id == id);
            if (key is VirtualKey.Up or VirtualKey.Down) row = _layout.SingleRow || key == VirtualKey.Up ? 0 : 1;
            else position += key == VirtualKey.Left ? -1 : 1;
            _layout.Move(id, row, Math.Max(0, position));
        }
        CommitModuleChange(id);
        return true;
    }
    private void CommitModuleChange(string id)
    {
        // Reserve the keyboard/drop target before readback can request restoration of the old focus.
        FocusModule(id);
        Changed(layoutChanged: true);
    }
    private (int Page, string? Id)? _pendingModuleFocus;
    private void FocusModule(string? id)
    {
        var queued = _pendingModuleFocus.HasValue;
        _pendingModuleFocus = (PageRenderCount, id);
        if (queued) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            var request = _pendingModuleFocus;
            _pendingModuleFocus = null;
            if (_closed || request is not { } target || target.Page != PageRenderCount || _pointerReorder?.IsActive == true) return;
            var focusId = target.Id;
            if (focusId?.StartsWith(DisplayModule.PeripheralPrefix, StringComparison.Ordinal) == true && _layout?.Enabled(focusId) != true)
            {
                var canonical = DisplayModule.PeripheralPrefix + _media.PeripheralId(focusId[DisplayModule.PeripheralPrefix.Length..]);
                focusId = _layout?.Enabled(canonical) == true ? canonical : null;
            }
            var button = _moduleDropTargets.SelectMany(lane => lane.Buttons).FirstOrDefault(chip => Equals(chip.Tag, focusId));
            if (button is { IsEnabled: false } && focusId is null)
                button = _moduleDropTargets.SelectMany(lane => lane.Buttons).FirstOrDefault(chip => chip.IsEnabled);
            if (button is not null && button.FocusState != FocusState.Keyboard) button.Focus(FocusState.Keyboard);
        })) _pendingModuleFocus = null;
    }
    private void OpenModule(string id)
    {
        if (_layout is null) return;
        var module = _layout.Modules.FirstOrDefault(item => item.Id == id);
        if (module is null) return;
        var title = BeginProperties(module.Name, () => FocusModule(id));
        if (module.IsBattery) _properties.Children.Add(Copy("标签跟随设备。选择已添加的设备可交换位置。"));
        var device = module.IsBattery ? PeripheralSelector() : null;
        var fields = new StackPanel { Spacing = _properties.Spacing };
        _properties.Children.Add(fields);
        _properties.Children.Add(UiThemeStyles.Apply(new Border { Height = 1, Margin = new Thickness(0, 6, 0, 0) }, "SettingsRule"));
        var rowChoice = new ComboBox { Header = "所在行", HorizontalAlignment = HorizontalAlignment.Stretch };
        _properties.Children.Add(rowChoice);

        var actions = new Grid { ColumnSpacing = 8 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Button MoveButton(string label, int column, int delta)
        {
            var move = new Button { Content = label };
            move.Click += (_, _) =>
            {
                if (_layout is null || !_layout.Enabled(id)) return;
                var row = _layout.Row(id);
                var index = _layout.InRow(row).FindIndex(item => item.Id == id);
                _layout.Move(id, row, index + delta);
                Changed(layoutChanged: true);
            };
            Grid.SetColumn(move, column);
            actions.Children.Add(move);
            return move;
        }
        var earlier = MoveButton("前移", 0, -1);
        var later = MoveButton("后移", 1, 1);
        var add = new Button { HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(add, 2);
        actions.Children.Add(add);
        _properties.Children.Add(actions);
        string? boundId = null, boundColor = null;
        void RefreshDrawerLayout()
        {
            var choices = device is null ? null : PeripheralChoices();
            if (choices is not null && id.StartsWith(DisplayModule.PeripheralPrefix, StringComparison.Ordinal))
            {
                var canonical = DisplayModule.PeripheralPrefix + _media.PeripheralId(id[DisplayModule.PeripheralPrefix.Length..]);
                if (choices.Any(item => item.Id == canonical)) id = canonical;
            }
            var current = _layout?.Modules.FirstOrDefault(item => item.Id == id);
            var choice = choices?.FirstOrDefault(item => item.Id == id);
            title.Text = device is null ? (current?.Name ?? module.Name) : (choice?.Title ?? "外设电量 · 设备暂不可用");
            var enabled = current is not null && _layout!.Enabled(id);
            if (device is not null) UpdatePeripheralSelector(device, choices!, id, enabled);
            rowChoice.IsEnabled = add.IsEnabled = current is not null && (device is null || enabled || choice?.Available == true);
            var count = _layout?.SingleRow == true ? 1 : 2;
            if (rowChoice.Items.Count != count) {
                rowChoice.Items.Clear(); rowChoice.Items.Add(count == 1 ? "单行" : "上行"); if (count == 2) rowChoice.Items.Add("下行");
            }
            rowChoice.SelectedIndex = Math.Clamp(_layout?.Row(id) ?? 0, 0, count - 1);
            rowChoice.Visibility = count == 1 ? Visibility.Collapsed : Visibility.Visible;
            add.Content = enabled ? "移回可用模块" : "添加到组合";
            earlier.Visibility = later.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            var lane = enabled ? _layout!.InRow(_layout.Row(id)) : [];
            var index = lane.FindIndex(item => item.Id == id);
            earlier.IsEnabled = index > 0;
            later.IsEnabled = index >= 0 && index + 1 < lane.Count;

            // Keep the live label editor (including selection and IME) through inventory and save readbacks.
            var shared = _layout?.SharedColorKey;
            if (boundId == current?.Id && boundColor == shared) return;
            fields.Children.Clear();
            boundId = current?.Id;
            boundColor = shared;
            if (current is null) return;
            void AddEditor(string key, string label, string? description = null)
            {
                var field = NativeFields().FirstOrDefault(field => Text(field["key"]) == key);
                if (field is null) return;
                var descriptor = (JsonObject)field.DeepClone();
                descriptor["label"] = label;
                if (description is not null) descriptor["description"] = description;
                fields.Children.Add(FieldEditor(descriptor, _native));
            }
            AddEditor($"items.{id}.label", "标签文本");
            if (shared is null)
            {
                AddEditor($"items.{id}.labelColor", "标签颜色");
                AddEditor($"items.{id}.valueColor", "数值颜色");
            }
            else AddEditor(shared, "统一文字颜色", "应用到所有监测模块。开启「每项使用独立颜色」后可分别设置标签和数值。");
        }
        RegisterReadback(rowChoice, TaskbarLayoutSignature, RefreshDrawerLayout);
        RefreshDrawerLayout();
        if (device is not null) device.SelectionChanged += (_, _) => {
            if (_refreshingControls || _layout is null || device.SelectedItem is not ComboBoxItem { Tag: string next } || next == id) return;
            var replacement = PeripheralChoices().FirstOrDefault(choice => choice.Id == next);
            if (replacement is null || !_layout.ReplacePeripheral(id, replacement))
            {
                device.SelectedItem = device.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, id));
                return;
            }
            id = next;
            Changed(layoutChanged: true);
        };
        rowChoice.SelectionChanged += (_, _) => {
            if (_refreshingControls || _layout is null || rowChoice.SelectedIndex < 0 || !_layout.Enabled(id)) return;
            _layout.Move(id, rowChoice.SelectedIndex, _layout.InRow(rowChoice.SelectedIndex).Count); Changed(layoutChanged: true);
        };
        add.Click += (_, _) => {
            if (_layout is null || !_layout.Modules.Any(item => item.Id == id)) return;
            if (_layout.Enabled(id)) _layout.Remove(id);
            else
            {
                if (device is not null && !PeripheralChoices().Any(choice => choice.Id == id && choice.Available)) return;
                var row = Math.Max(0, rowChoice.SelectedIndex);
                _layout.Move(id, row, _layout.InRow(row).Count);
            }
            Changed(layoutChanged: true);
        };
        _split.IsPaneOpen = true;
    }
    private void RenderPreview()
    {
        if (_preview is null || _layout is null) return;
        _preview.Children.Clear();
        var background = ParseColor(_native.Text("taskbar.back_color", "#202020"));
        background.A = _native.Bool("taskbar.transparent") ? (byte)0 : (byte)Math.Clamp(Math.Round(_native.Number("taskbar.backgroundOpacity", 100) * 255 / 100), 0, 255);
        _preview.Background = new SolidColorBrush(background);
        if (_previewFrame is not null) _previewFrame.Background = new SolidColorBrush(PreviewBackdrop());
        var gap = Math.Max(0, _native.Number("taskbar.item_space", 8));
        var columns = new Grid { Tag = "TaskbarPreviewColumns", ColumnSpacing = gap, Padding = new Thickness(gap, 0, gap, 0), HorizontalAlignment = HorizontalAlignment.Left };
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 20 });
        if (!_layout.SingleRow) columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 20 });
        var decorations = Windows.UI.Text.TextDecorations.None;
        if (_native.Bool("taskbar.fontUnderline")) decorations |= Windows.UI.Text.TextDecorations.Underline;
        if (_native.Bool("taskbar.fontStrikeOut")) decorations |= Windows.UI.Text.TextDecorations.Strikethrough;
        TextBlock Text(string value, string tag, Color color) => new() {
            Tag = tag, Text = value, Foreground = new SolidColorBrush(color), IsTextScaleFactorEnabled = false,
            FontFamily = new FontFamily(_native.Text("taskbar.fontName", "Segoe UI")), FontSize = _native.Number("taskbar.fontSize", 10) * 96 / 72,
            FontWeight = _native.Bool("taskbar.fontBold") ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal,
            FontStyle = _native.Bool("taskbar.fontItalic") ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            TextDecorations = decorations, VerticalAlignment = VerticalAlignment.Center
        };
        void AddCell(DisplayModule module, int column, int row, bool fullHeight)
        {
            var labelColor = ParseColor(_native.Text(_layout.SharedColorKey ?? _layout.Key(module.Id, "labelColor"), "#ffffff"));
            var valueColor = ParseColor(_native.Text(_layout.SharedColorKey ?? _layout.Key(module.Id, "valueColor"), "#ffffff"));
            var label = Text(_native.Text(_layout.Key(module.Id, "label")), "preview-label:" + module.Id, labelColor);
            var value = Text(module.Sample, "preview-value:" + module.Id, valueColor);
            var cell = new Grid { Tag = "preview:" + module.Id, HorizontalAlignment = HorizontalAlignment.Stretch };
            if (fullHeight) {
                // Native exclusive items center label/value in the upper/lower
                // halves; their natural column width is max(label, value).
                cell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                cell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                label.TextAlignment = value.TextAlignment = TextAlignment.Center;
                if (label.Text.Length == 0) { label.Visibility = Visibility.Collapsed; Grid.SetRowSpan(value, 2); }
                else Grid.SetRow(value, 1);
                Grid.SetRowSpan(cell, 2);
            }
            else {
                // Auto columns are measured once across both row children. The
                // value then fills the remaining width of this shared column.
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(value, 1);
                value.TextAlignment = _native.Bool("taskbar.value_right_align") ? TextAlignment.Right : TextAlignment.Left;
                if (!_layout.SingleRow) {
                    var margin = _native.Number("taskbar.vertical_margin");
                    var upper = -Math.Truncate(margin / 2);
                    cell.RenderTransform = new TranslateTransform { Y = row == 0 ? upper : upper + margin };
                }
            }
            cell.Children.Add(label); cell.Children.Add(value);
            Grid.SetColumn(cell, column); Grid.SetRow(cell, row); columns.Children.Add(cell);
        }
        if (_native.Bool("taskbar.status_ring"))
        {
            var surface = background.A < 128 ? PreviewBackdrop() : background;
            var light = surface.R * 299 + surface.G * 587 + surface.B * 114 > 145000;
            var rings = new RingDocument(_native.Text(RingDocument.Key));
            var strip = RingStrip(rings, RingPreviewHeight, light, 0);
            Grid.SetRowSpan(strip, columns.RowDefinitions.Count);
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            columns.Children.Add(strip);
        }
        var layoutColumns = _layout.Columns();
        foreach (var items in layoutColumns) {
            var column = columns.ColumnDefinitions.Count;
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (items.FullHeight is { } exclusive) AddCell(exclusive, column, 0, true);
            else {
                if (items.Upper is { } upper) AddCell(upper, column, 0, false);
                if (items.Lower is { } lower) AddCell(lower, column, 1, false);
            }
        }
        if (columns.Children.Count == 0) columns.Children.Add(new TextBlock { Text = "未启用显示模块", Foreground = new SolidColorBrush(PreviewBackdrop().R > 128 ? Colors.Black : Colors.White) });
        _preview.Children.Add(columns);
    }
    private Color PreviewBackdrop()
    {
        // Transparent taskbar content needs a representative surface; otherwise
        // white labels disappear into the light settings page.
        var module = _layout?.Ordered().FirstOrDefault(item => _layout.Enabled(item.Id));
        var key = module is null ? "" : _layout!.SharedColorKey ?? _layout.Key(module.Id, "valueColor");
        var foreground = ParseColor(_native.Text(key, "#ffffff"));
        return foreground.R * .299 + foreground.G * .587 + foreground.B * .114 > 128
            ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 240, 240, 240);
    }
    private static Color ParseColor(string value)
    {
        var hex = value.TrimStart('#');
        if (hex.Length is not (6 or 8) || !uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var color)) return Colors.White;
        return Color.FromArgb(hex.Length == 8 ? (byte)(color >> 24) : (byte)255, (byte)(color >> 16), (byte)(color >> 8), (byte)color);
    }
}
