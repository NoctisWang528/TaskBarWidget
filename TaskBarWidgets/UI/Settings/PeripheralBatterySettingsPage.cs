using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TaskBarWidgets.UI.Settings;
using TaskBarWidgets.Contracts;
using Windows.Foundation;
using Windows.System;
using Microsoft.Windows.Storage.Pickers;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private PeripheralBatteryPage? _peripheralPage;
    private PeripheralBatterySession? _peripheralSession;
    private int _peripheralConnectionVersion;
    private long _nativeSchemaVersion;
    private bool _peripheralSchemaReading;
    private string? _peripheralInventory;
    private bool _peripheralDiagnosticsExporting;
    private PeripheralSettingsDraft PeripheralDraft => new(_media);

    private sealed class PeripheralBatterySession(DispatcherQueueTimer timer)
    {
        public DispatcherQueueTimer Timer { get; } = timer;
        public JsonObject Snapshot { get; set; } = new();
        public bool Reading, Subscribed, SubscriptionConfirmed;
        public bool RefreshRequested, ReadFailed, Disconnected, Managing;
        public int Generation;
        public long Revision = -1;
    }

    private sealed class PeripheralBatteryPage
    {
        public StackPanel Devices { get; } = new() { Spacing = 8 };
        public Expander History { get; } = new() { HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        public StackPanel HistoryDevices { get; } = new() { Spacing = 8 };
        public Dictionary<string, PeripheralDeviceRow> HistoryRows { get; } = new(StringComparer.Ordinal);
        public JsonObject[] Archived = [];
        public TextBlock Status { get; } = Copy("正在读取外设…", 13);
        public ComboBox Mode { get; } = new() { Header = "显示方式", MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        public Dictionary<string, ToggleSwitch> Options { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PeripheralBatteryRow> Rows { get; } = new(StringComparer.Ordinal);
        public JsonObject Snapshot { get; set; } = new();
        public Button? Refresh { get; set; }
        public Button? Export { get; set; }
        public Button? Lookup { get; set; }
        public string[] Order = [];
        public int ConnectedCount;
        public bool RowsPending, RefreshQueued;
        public bool Updating;
    }

    private class PeripheralDeviceRow
    {
        public required Border Surface;
        public required PathIcon Icon;
        public string DetectedKind = "unknown";
        public string? IconKind;
        public required TextBlock Name;
        public required TextBlock Details;
        public required Grid Readings;
        public required Button More;
        public MenuFlyoutItem Merge { get; } = new();
        public MenuFlyoutItem Forget { get; } = new() { Text = "忘记…" };
    }

    private sealed class PeripheralBatteryRow : PeripheralDeviceRow
    {
        public required TextBlock Position;
        public required ToggleSwitch Visible;
        public required PointerDragButton Handle;
        public required MenuFlyoutItem Up;
        public required MenuFlyoutItem Down;
    }

    private void RenderPeripheralBattery()
    {
        var page = new PeripheralBatteryPage { Snapshot = _peripheralSession?.Snapshot ?? new JsonObject() };
        _peripheralPage = page;
        var devices = Section("设备与顺序", "选择要在卡片中显示的设备。拖动手柄排序，也可按 Alt + ↑ / ↓ 或使用更多菜单。");
        page.Refresh = ActionButton("刷新设备", () => RequestPeripheralRefreshAsync(page));
        AutomationProperties.SetAutomationId(page.Refresh, "peripheral-battery-refresh");
        AutomationProperties.SetName(page.Refresh, "刷新外设电量");
        AutomationProperties.SetAutomationId(page.Status, "peripheral-battery-status");
        AutomationProperties.SetLiveSetting(page.Status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        page.Status.VerticalAlignment = VerticalAlignment.Center;
        var summary = new Grid { ColumnSpacing = 12 };
        summary.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        summary.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddCardRow(summary, page.Status, 0);
        AddCardRow(summary, page.Refresh, 1);
        devices.Children.Add(summary);
        AutomationProperties.SetAutomationId(page.Devices, "peripheral-battery-devices");
        devices.Children.Add(page.Devices);
        AutomationProperties.SetAutomationId(page.History, "peripheral-battery-history");
        page.History.Content = page.HistoryDevices;
        page.History.Expanding += (_, _) =>
        {
            if (_peripheralPage != page) return;
            UpdatePeripheralHistory(page);
            UpdatePeripheralStatus(page);
        };
        page.History.Collapsed += (_, _) =>
        {
            if (page.History.IsExpanded) return;
            page.HistoryDevices.Children.Clear();
            page.HistoryRows.Clear();
        };
        devices.Children.Add(page.History);

        var appearance = Section("卡片显示");
        page.Mode.Items.Add("缩略");
        page.Mode.Items.Add("详细");
        AutomationProperties.SetName(page.Mode, "外设电量显示方式");
        AutomationProperties.SetAutomationId(page.Mode, "setting-peripheralBattery-mode");
        page.Mode.SelectionChanged += (_, _) => {
            if (page.Updating || page.Mode.SelectedIndex < 0) return;
            PeripheralDraft.Set("mode", page.Mode.SelectedIndex == 1 ? "detailed" : "compact");
            Changed();
        };
        appearance.Children.Add(page.Mode);
        void Toggle(StackPanel parent, string key, string label, string? description = null)
        {
            var control = SettingsToggle.Compact(false, label, "setting-peripheralBattery-" + key,
                changed: value => {
                    if (page.Updating) return;
                    PeripheralDraft.Set(key, value);
                    Changed();
                });
            page.Options[key] = control;
            parent.Children.Add(SettingsToggle.WithLabel(label, description, control));
        }
        Toggle(appearance, "hideDisconnected", "隐藏已断开的设备", "仅影响卡片，设备仍保留在上方列表中。");
        var extensions = Section("设备支持与诊断");
        Toggle(extensions, "airPodsAdvertisementEnabled", "AirPods 和 Beats 广播电量", "每档约 10%，附近有多台同型号耳机时暂停估算。");
        Toggle(extensions, "headsetControlEnabled", "启用 HeadsetControl", "为支持的耳机读取电量。");
        Toggle(extensions, "vendorExtensionsEnabled", "使用已安装的厂商服务", "读取厂商服务提供的电量。");
        page.Export = ActionButton("导出诊断", ExportPeripheralDiagnosticsAsync);
        AutomationProperties.SetAutomationId(page.Export, "peripheral-battery-export-diagnostics");
        AutomationProperties.SetName(page.Export, "导出外设电量诊断");
        page.Export.IsEnabled = !_peripheralDiagnosticsExporting && (_connection.IsConnected || ProbeRequestHandler is not null);
        page.Lookup = ActionButton("查询兼容性", () => OpenPeripheralLookupAsync(page));
        AutomationProperties.SetAutomationId(page.Lookup, "peripheral-battery-lookup");
        AutomationProperties.SetName(page.Lookup, "在浏览器中离线查询外设兼容性");
        ToolTipService.SetToolTip(page.Lookup, "按型号或硬件 ID 查询，使用本机浏览器，无需联网。");
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        tools.Children.Add(page.Lookup);
        tools.Children.Add(page.Export);
        extensions.Children.Add(tools);
        var attribution = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 4, 0) };
        attribution.Inlines.Add(new Run { Text = "协议支持：" });
        var project = new Hyperlink { NavigateUri = new Uri("https://github.com/evren-oct/vigil-watt") };
        project.Inlines.Add(new Run { Text = "VigilWatt" });
        AutomationProperties.SetName(project, "VigilWatt 项目主页");
        attribution.Inlines.Add(project);
        attribution.Inlines.Add(new Run { Text = " · 感谢开源贡献者" });
        _page.Children.Add(attribution);
        UpdatePeripheralControls(page);
        UpdatePeripheralRows(page);
    }

    private bool UsesPeripheralInventory => _currentPage is "taskbar" or "peripheralBattery" or "statusRing";

    private void UpdatePeripheralSampling()
    {
        if (_closed || !_loaded || !UsesPeripheralInventory)
        {
            LeavePeripheralBatteryPage();
            return;
        }
        if (_peripheralSession is not null) return;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        var session = new PeripheralBatterySession(timer);
        _peripheralSession = session;
        timer.Tick += async (_, _) => await ReadPeripheralBatteriesAsync(session);
        _ = ReadPeripheralBatteriesAsync(session, subscribe: true);
    }

    private void UpdatePeripheralControls(PeripheralBatteryPage page)
    {
        page.Updating = true;
        try
        {
            page.Mode.SelectedIndex = PeripheralDraft.Mode == "detailed" ? 1 : 0;
            foreach (var (key, toggle) in page.Options) toggle.IsOn = PeripheralDraft.Bool(key);
        }
        finally { page.Updating = false; }
    }

    private bool PeripheralRequestCurrent(PeripheralBatterySession page, int generation, int connection) =>
        !_closed && ReferenceEquals(page, _peripheralSession) && UsesPeripheralInventory &&
        generation == page.Generation && connection == Volatile.Read(ref _peripheralConnectionVersion) &&
        (_connection.IsConnected || ProbeRequestHandler is not null);

    private Task RequestPeripheralRefreshAsync(PeripheralBatteryPage view)
    {
        if (!ReferenceEquals(view, _peripheralPage) || _peripheralSession is not { Managing: false } session) return Task.CompletedTask;
        if (!session.Reading) return ReadPeripheralBatteriesAsync(session, refresh: true);
        // A routine poll must not steal keyboard focus by disabling the refresh button.
        view.RefreshQueued = true;
        UpdatePeripheralStatus(view);
        return Task.CompletedTask;
    }

    private async Task ReadPeripheralBatteriesAsync(PeripheralBatterySession page, bool subscribe = false, bool refresh = false)
    {
        var generation = page.Generation;
        var connection = Volatile.Read(ref _peripheralConnectionVersion);
        if (page.Reading || page.Managing || !PeripheralRequestCurrent(page, generation, connection)) return;
        page.Reading = true;
        if (refresh)
        {
            page.RefreshRequested = true;
            page.ReadFailed = false;
            if (_peripheralPage is { } current) UpdatePeripheralStatus(current);
        }
        try
        {
            if (subscribe || !page.SubscriptionConfirmed)
            {
                // Mark before awaiting so leaving during subscription still sends the release.
                page.Subscribed = true;
                await RequestAsync("subscribePeripheralBatteries", new { active = true });
                if (!PeripheralRequestCurrent(page, generation, connection)) return;
                page.SubscriptionConfirmed = true;
                page.Timer.Start();
            }
            var snapshot = await RequestAsync(refresh ? "refreshPeripheralBatteries" : "getPeripheralBatteries");
            if (!PeripheralRequestCurrent(page, generation, connection)) return;
            if (snapshot["version"]?.ToString() is not ("1" or "2") || snapshot["devices"] is not JsonArray)
                throw new InvalidDataException("外设电量数据格式不受支持。");
            var revision = (long)Number(snapshot["revision"]);
            if (revision < page.Revision) return;
            var connectionChanged = _currentPage == "taskbar" && page.Revision != revision &&
                !DisconnectedPeripherals(page.Snapshot).SetEquals(DisconnectedPeripherals(snapshot));
            // A manual request returns the current snapshot, possibly before acquisition starts.
            page.RefreshRequested = refresh && revision == page.Revision;
            page.Revision = revision;
            page.ReadFailed = false;
            _media.SetPeripheralAliases(snapshot);
            UpdateSaveStatus();
            page.Snapshot = snapshot;
            _ringDevicesChanged?.Invoke();
            if (_peripheralPage is { } view)
            {
                view.Snapshot = snapshot;
                UpdatePeripheralRows(view);
            }
            var inventory = PeripheralSettingsDraft.InventoryKey(snapshot);
            if (_peripheralInventory != inventory)
            {
                if (await RefreshPeripheralModuleSchemaAsync()) _peripheralInventory = inventory;
            }
            else if (connectionChanged) RefreshSettingControls();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        {
            if (PeripheralRequestCurrent(page, generation, connection))
            {
                page.ReadFailed = true;
                page.RefreshRequested = false;
                if (_peripheralPage is { } view) UpdatePeripheralRows(view);
            }
        }
        finally
        {
            if (PeripheralRequestCurrent(page, generation, connection))
            {
                page.Reading = false;
                if (_peripheralPage is { RefreshQueued: true } queued)
                {
                    queued.RefreshQueued = false;
                    await ReadPeripheralBatteriesAsync(page, refresh: true);
                }
                else if (_peripheralPage is { } view) UpdatePeripheralStatus(view);
            }
        }
    }

    private const string PeripheralLookupFile = "peripheral-compatibility.html";

    private async Task OpenPeripheralLookupAsync(PeripheralBatteryPage page)
    {
        if (_closed || page.Lookup is not { IsEnabled: true } button || _peripheralPage != page) return;
        button.IsEnabled = false;
        try
        {
            // Only open our bundled, static index. Never pass an inventory, query or IPC path to the shell.
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.Combine(AppContext.BaseDirectory, PeripheralLookupFile));
            if (_closed || _peripheralPage != page || await Launcher.LaunchFileAsync(file)) return;
        }
        catch (FileNotFoundException)
        {
            if (!_closed && _peripheralPage == page)
                ShowError("未找到离线查询页。请打开安装目录中的 peripheral-compatibility.csv 查看清单。");
            return;
        }
        catch (Exception) { /* The system may have no default handler for local HTML files. */ }
        finally { if (!_closed) button.IsEnabled = true; }
        if (!_closed && _peripheralPage == page)
            ShowError($@"无法打开查询页，请用浏览器打开安装目录中的 UI\{PeripheralLookupFile}。");
    }

    private async Task<string> ReadPeripheralDiagnosticsReportAsync()
    {
        var response = await RequestAsync("getPeripheralDiagnostics");
        return response["report"] is JsonValue value && value.TryGetValue<string>(out var report) && !string.IsNullOrWhiteSpace(report)
            ? report : throw new InvalidDataException("外设诊断数据格式不受支持。");
    }

    private async Task ExportPeripheralDiagnosticsAsync()
    {
        if (_peripheralDiagnosticsExporting || _closed) return;
        _peripheralDiagnosticsExporting = true;
        if (_peripheralPage?.Export is { } button) { button.IsEnabled = false; button.Content = "正在导出…"; }
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            { SuggestedFileName = "peripheral-diagnostics", DefaultFileExtension = ".json" };
            picker.FileTypeChoices.Add("JSON 文件", new List<string> { ".json" });
            var file = await picker.PickSaveFileAsync();
            if (file is null || _closed) return;
            var report = await ReadPeripheralDiagnosticsReportAsync();
            if (_closed) return;
            // The service supplies redacted content, never an output path.
            await File.WriteAllTextAsync(file.Path, report);
            if (!_closed) ShowNotice("外设诊断已导出。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!_closed) ShowError("导出外设诊断失败，请检查保存位置后重试。");
        }
        finally
        {
            _peripheralDiagnosticsExporting = false;
            if (!_closed && _peripheralPage?.Export is { } export)
            {
                export.Content = "导出诊断";
                export.IsEnabled = _connection.IsConnected || ProbeRequestHandler is not null;
            }
        }
    }

    private void LeavePeripheralBatteryPage()
    {
        _peripheralPage = null;
        if (_peripheralSession is not { } page) return;
        _peripheralSession = null;
        _peripheralInventory = null;
        page.Generation++;
        page.Timer.Stop();
        if (page.Subscribed && (_connection.IsConnected || ProbeRequestHandler is not null))
            _ = ReleasePeripheralSubscriptionAsync();
    }

    private async Task ReleasePeripheralSubscriptionAsync()
    {
        try
        {
            // Closing cancels the settings lifetime; allow this release to finish.
            if (ProbeRequestHandler is not null)
                await ProbeRequestHandler("subscribePeripheralBatteries", new JsonObject { ["active"] = false });
            else await _connection.RequestAsync("subscribePeripheralBatteries", new { active = false });
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException) { }
    }

    private void PeripheralConnectionChanged(bool connected)
    {
        if (_peripheralSession is not { } page) return;
        page.Timer.Stop();
        page.Generation++;
        page.Reading = page.Subscribed = page.SubscriptionConfirmed = page.Managing = false;
        page.ReadFailed = page.RefreshRequested = false;
        page.Disconnected = !connected;
        page.Revision = -1;
        if (_peripheralPage is { } view)
        {
            view.RefreshQueued = false;
            UpdatePeripheralRows(view);
        }
        if (_peripheralPage?.Export is { } export) export.IsEnabled = connected && !_peripheralDiagnosticsExporting;
        if (connected)
        {
            _peripheralInventory = null;
            _ = ReadPeripheralBatteriesAsync(page, subscribe: true);
        }
        else if (_peripheralPage is null) RefreshSettingControls();
    }

    private async Task<bool> RefreshPeripheralModuleSchemaAsync()
    {
        if (_closed || _busy || !_loaded || _peripheralSchemaReading ||
            (!_connection.IsConnected && ProbeRequestHandler is null)) return false;
        _peripheralSchemaReading = true;
        var version = _nativeSchemaVersion;
        var connection = Volatile.Read(ref _peripheralConnectionVersion);
        var session = _peripheralSession;
        var generation = session?.Generation;
        var captured = _native.Capture();
        try
        {
            var schema = await RequestAsync("getNativeSettings");
            if (_closed || _busy || !ReferenceEquals(session, _peripheralSession) || generation != session?.Generation ||
                version != _nativeSchemaVersion || connection != _peripheralConnectionVersion) return false;
            SetNativeReadback(schema, captured, preservePending: true);
            RefreshSettingControls();
            UpdateSaveStatus();
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_closed && session == _peripheralSession && generation == session?.Generation && connection == _peripheralConnectionVersion)
                ShowError("无法更新外设显示模块：" + error.Message);
            return false;
        }
        finally { _peripheralSchemaReading = false; }
    }

    private IEnumerable<JsonObject> PeripheralDevices(JsonObject snapshot)
    {
        // GroupBy preserves the first slot in Media's ordering. Prefer current data
        // when both a migrated ID and its old alias appear in the same snapshot.
        var rows = (snapshot["devices"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(row => Text(row["id"]).Length > 0)
            .GroupBy(row => _media.PeripheralId(Text(row["id"])), StringComparer.Ordinal);
        foreach (var group in rows)
        {
            if (group.FirstOrDefault(row => Text(row["id"]) == group.Key) is { } current)
                yield return current;
            else
            {
                var migrated = (JsonObject)group.First().DeepClone();
                migrated["id"] = group.Key;
                yield return migrated;
            }
        }
    }

    private void UpdatePeripheralStatus(PeripheralBatteryPage page)
    {
        var session = _peripheralSession;
        var offline = session is null || session.Disconnected || (!_connection.IsConnected && ProbeRequestHandler is null);
        var failed = session?.ReadFailed == true;
        var requested = page.RefreshQueued || session?.RefreshRequested == true;
        var refreshing = !failed && page.Snapshot["refreshing"] is JsonValue flag && flag.TryGetValue<bool>(out var active) && active;
        var count = page.Rows.Count;
        var empty = count == 0 && page.Archived.Length == 0;
        var managing = session?.Managing == true;
        string status;
        if (offline) status = empty ? "主程序连接已断开，重连后将自动读取。" : "主程序连接已断开，以下为上次读取的设备和电量。";
        else if (managing) status = "正在更新设备记录…";
        else if (requested || refreshing) status = "正在刷新设备…";
        else if (failed) status = empty ? "读取失败，请重试。" : "刷新失败，已保留上次读数。请重试。";
        else if (session?.Revision < 0) status = "正在读取外设…";
        else if (!string.IsNullOrWhiteSpace(Text(page.Snapshot["error"])))
            status = empty ? "未能获取设备列表，请检查连接后重试。" : "部分设备未能更新，请检查连接后重试。";
        else if (empty) status = "未发现支持电量读取的设备。请连接或唤醒设备后刷新。";
        else if (count == 0) status = "仅有历史记录。请连接或唤醒设备后刷新。";
        else status = $"已连接 {page.ConnectedCount} 台 · 共 {count} 台设备";
        if (page.Status.Text != status) page.Status.Text = status;
        var canManage = !offline && !failed && !refreshing && !requested && !managing && session?.Revision >= 0;
        foreach (var row in page.Rows.Values.Cast<PeripheralDeviceRow>().Concat(page.HistoryRows.Values))
            row.Merge.IsEnabled = row.Forget.IsEnabled = canManage;
        if (page.Refresh is { } button)
        {
            button.IsEnabled = !offline && !refreshing && !requested && !managing;
            var label = !offline && (refreshing || requested) ? "刷新中…" : "刷新设备";
            if (!Equals(button.Content, label)) button.Content = label;
        }
    }

    private void UpdatePeripheralRows(PeripheralBatteryPage page)
    {
        // Keep realized rows and focus stable; inventory changes wait until a drag ends.
        page.RowsPending = _pointerReorder?.IsActive == true;
        if (page.RowsPending) return;
        var inventory = PeripheralDevices(page.Snapshot).ToArray();
        page.Archived = inventory.Where(IsPeripheralHistory).ToArray();
        var devices = inventory.Where(row => !IsPeripheralHistory(row)).ToDictionary(row => Text(row["id"]), StringComparer.Ordinal);
        var order = PeripheralDraft.Order(devices.Keys).Where(devices.ContainsKey).ToArray();
        page.ConnectedCount = devices.Values.Count(device => Text(device["state"]) == "online");
        foreach (var id in page.Rows.Keys.Where(id => !devices.ContainsKey(id)).ToArray())
        {
            page.Devices.Children.Remove(page.Rows[id].Surface);
            page.Rows.Remove(id);
        }
        page.Updating = true;
        try
        {
            for (var index = 0; index < order.Length; index++)
            {
                var id = order[index];
                var device = devices[id];
                if (!page.Rows.TryGetValue(id, out var row))
                {
                    row = BuildPeripheralBatteryRow(page, id);
                    page.Rows.Add(id, row);
                }
                UpdatePeripheralDeviceRow(row, device);
                row.Handle.DragLabel = row.Name.Text;
                row.Position.Text = (index + 1).ToString();
                row.Visible.IsOn = PeripheralDraft.Visible(id, device["showInCard"]?.ToString() == "true");
                row.Up.IsEnabled = index > 0;
                row.Down.IsEnabled = index < order.Length - 1;
                AutomationProperties.SetName(row.Visible, "在外设电量卡片中显示 " + row.Name.Text);
                AutomationProperties.SetHelpText(row.Visible, AutomationProperties.GetHelpText(row.More));
                AutomationProperties.SetName(row.Handle, $"{row.Name.Text}，第 {index + 1} 位，共 {order.Length} 台，拖动排序或按 Alt 加上下键调整");
                if (index < page.Devices.Children.Count && ReferenceEquals(page.Devices.Children[index], row.Surface)) continue;
                page.Devices.Children.Remove(row.Surface);
                page.Devices.Children.Insert(index, row.Surface);
            }
            page.Order = order;
            var header = $"历史设备（{page.Archived.Length}）";
            if (!Equals(page.History.Header, header))
            {
                page.History.Header = header;
                AutomationProperties.SetName(page.History, header);
            }
            page.History.Visibility = page.Archived.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (page.Archived.Length == 0) page.History.IsExpanded = false;
            if (page.History.IsExpanded || (page.Archived.Length == 0 && page.HistoryRows.Count > 0)) UpdatePeripheralHistory(page);
            UpdatePeripheralStatus(page);
        }
        finally { page.Updating = false; }
    }

    private PeripheralBatteryRow BuildPeripheralBatteryRow(PeripheralBatteryPage page, string id)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 12, 12, 12) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var position = Copy("");
        position.HorizontalAlignment = HorizontalAlignment.Center;
        var grip = new StackPanel { Spacing = 2 };
        grip.Children.Add(ReorderDots());
        grip.Children.Add(position);
        var handle = new PointerDragButton { Content = grip, MinWidth = 32, MinHeight = 44, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        AutomationProperties.SetAutomationId(handle, "peripheral-handle-" + id);
        var content = BuildPeripheralLabels(out var icon, out var name, out var readings, out var details);
        var visible = SettingsToggle.Compact(false, "在卡片中显示", "peripheral-visible-" + id,
            changed: value => { if (!page.Updating) { PeripheralDraft.SetVisible(id, value); Changed(); } });
        var menu = ThemeFlyout(new MenuFlyout());
        var up = new MenuFlyoutItem { Text = "上移" };
        var down = new MenuFlyoutItem { Text = "下移" };
        up.Click += (_, _) => MovePeripheralBy(page, id, -1);
        down.Click += (_, _) => MovePeripheralBy(page, id, 1);
        var choose = new MenuFlyoutItem { Text = "更换图标…" };
        AutomationProperties.SetAutomationId(choose, "peripheral-change-icon-" + id);
        menu.Items.Add(choose);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(up); menu.Items.Add(down);
        menu.Items.Add(new MenuFlyoutSeparator());
        var more = PeripheralMoreButton(id, menu);
        var openIcons = false;
        choose.Click += (_, _) => openIcons = true;
        menu.Closed += (_, _) => {
            if (!openIcons) return;
            openIcons = false;
            ShowPeripheralIcons(page, id, more);
        };
        var caption = Copy("在卡片中显示", 13);
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.Visibility = Visibility.Collapsed;
        AddCardRow(grid, handle, 0);
        AddCardRow(grid, content, 1);
        AddCardRow(grid, caption, 1);
        AddCardRow(grid, visible, 2);
        AddCardRow(grid, more, 3);
        Grid.SetRow(caption, 1);
        grid.SizeChanged += (_, args) => {
            var stacked = args.NewSize.Width < 520;
            if (stacked == (Grid.GetRow(more) == 1)) return;
            grid.RowSpacing = stacked ? 8 : 0;
            Grid.SetColumnSpan(content, stacked ? 3 : 1);
            Grid.SetRow(visible, stacked ? 1 : 0);
            Grid.SetRow(more, stacked ? 1 : 0);
            caption.Visibility = stacked ? Visibility.Visible : Visibility.Collapsed;
        };
        var surface = UiThemeStyles.Apply(new Border { Child = grid, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ContextFlyout = menu }, "SettingsSourceSurface");
        AutomationProperties.SetAutomationId(surface, "peripheral-row-" + id);
        ToolTipService.SetToolTip(handle, "拖动排序；Alt + ↑ / ↓ 调整");
        grid.PreviewKeyDown += (_, args) => {
            if ((InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0 || args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
            MovePeripheralBy(page, id, args.Key == VirtualKey.Up ? -1 : 1);
            args.Handled = true;
        };
        handle.StartPointerDrag = (button, args) => {
            if (!CanReorderPeripheral(page) || _pointerReorder is not { } reorder ||
                !page.Rows.TryGetValue(id, out var current) || !ReferenceEquals(current.Surface, surface)) return false;
            var order = page.Order;
            var source = Array.IndexOf(order, id);
            if (source < 0) return false;
            var rows = order.Select(key => page.Rows[key].Surface).ToArray();
            return reorder.Begin(button, args, null,
                point => MovePeripheralDrag(page, rows, source, point), point => {
                    if (!CanReorderPeripheral(page) || !ReferenceEquals(order, page.Order)) return;
                    if (PeripheralDropGap(page, rows, point) is { } gap) ReorderPeripheral(page, id, gap);
                    else if (page.RowsPending) UpdatePeripheralRows(page);
                }, surface, () => PointerReorder.CreateDragGhost(
                    new PathIcon { Data = icon.Data, Width = 22, Height = 18 }, name.Text, "外设电量"));
        };
        var row = new PeripheralBatteryRow { Surface = surface, Icon = icon, Name = name, Details = details, Readings = readings,
            Visible = visible, Handle = handle, Position = position, More = more, Up = up, Down = down };
        AddPeripheralManagementMenu(page, id, menu, row);
        return row;
    }

    private static Grid BuildPeripheralLabels(out PathIcon icon, out TextBlock name, out Grid readings, out TextBlock details)
    {
        icon = new PathIcon { Width = 24, Height = 20, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        name = new TextBlock { FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2 };
        AutomationProperties.SetHeadingLevel(name, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
        details = Copy("");
        readings = new Grid { ColumnSpacing = 20, RowSpacing = 3 };
        readings.SizeChanged += (sender, args) => ArrangePeripheralReadings((Grid)sender, args.NewSize.Width);
        var labels = new StackPanel { Spacing = 4 };
        labels.Children.Add(name);
        labels.Children.Add(readings);
        labels.Children.Add(details);
        var content = new Grid { ColumnSpacing = 10 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddCardRow(content, icon, 0);
        AddCardRow(content, labels, 1);
        return content;
    }

    // A pending save only blocks positional changes. The revisioned draft
    // can accept a new visibility or icon choice while an earlier edit saves.
    private bool CanEditPeripheral(PeripheralBatteryPage page) =>
        !_closed && !page.Updating && ReferenceEquals(page, _peripheralPage) && _pointerReorder?.IsActive != true &&
        _peripheralSession?.Managing != true;

    private bool CanReorderPeripheral(PeripheralBatteryPage page) => !_busy && CanEditPeripheral(page);

    private void MovePeripheralBy(PeripheralBatteryPage page, string id, int delta)
    {
        if (!ReferenceEquals(page, _peripheralPage)) return;
        CancelReorder();
        if (!CanReorderPeripheral(page)) return;
        var source = Array.IndexOf(page.Order, id);
        if (source < 0 || source + delta < 0 || source + delta >= page.Order.Length) return;
        var previous = page.Rows[id];
        var toggleFocused = previous.Visible.FocusState == FocusState.Keyboard;
        var menuFocused = previous.More.FocusState == FocusState.Keyboard;
        ReorderPeripheral(page, id, source + (delta > 0 ? 2 : -1));
        if (CanReorderPeripheral(page) && page.Rows.TryGetValue(_media.PeripheralId(id), out var row))
        {
            Control target = toggleFocused ? row.Visible : menuFocused ? row.More : row.Handle;
            target.Focus(FocusState.Keyboard);
            row.Surface.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        }
    }

    private void ReorderPeripheral(PeripheralBatteryPage page, string id, int gap)
    {
        if (!CanReorderPeripheral(page)) return;
        var order = page.Order;
        var source = Array.IndexOf(order, id);
        if (source < 0 || gap < 0 || gap > order.Length || gap == source || gap == source + 1)
        {
            if (page.RowsPending) UpdatePeripheralRows(page);
            return;
        }
        if (page.RowsPending)
        {
            // Refresh only after capture ends. Keep the gap relative to the row crossed.
            UpdatePeripheralRows(page);
            if (!CanReorderPeripheral(page)) return;
            id = _media.PeripheralId(id);
            var after = gap > source;
            var anchor = _media.PeripheralId(order[after ? gap - 1 : gap]);
            order = page.Order;
            var target = Array.IndexOf(order, anchor);
            source = Array.IndexOf(order, id);
            if (target < 0 || source < 0) return;
            gap = after ? target + 1 : target;
            if (gap == source || gap == source + 1) return;
        }
        PeripheralDraft.Reorder(order, id, gap);
        Changed();
        if (CanReorderPeripheral(page)) UpdatePeripheralRows(page);
    }

    private int? PeripheralDropGap(PeripheralBatteryPage page, Border[] rows, Point point)
    {
        if (_pageScroll is null || !ContainsPoint(_pageScroll, point) || !ContainsPoint(page.Devices, point)) return null;
        for (var index = 0; index < rows.Length; index++)
        {
            var bounds = PointerReorder.LayoutBounds(rows[index], _navigation);
            if (point.Y < bounds.Y + bounds.Height / 2) return index;
        }
        return rows.Length;
    }

    private void MovePeripheralDrag(PeripheralBatteryPage page, Border[] rows, int source, Point point)
    {
        if (_closed || _busy || !ReferenceEquals(page, _peripheralPage)) { CancelReorder(); return; }
        if (PeripheralDropGap(page, rows, point) is not { } gap)
        {
            _pointerReorder?.HideInsertion();
            _pointerReorder?.ClearRowPreview();
            return;
        }
        _pointerReorder?.PreviewList(rows, source, gap, page.Devices.Spacing);
    }

    private static string SpokenPeripheralReading(string value) => value.Replace("≈", "约").Replace("—", "电量未知");

    private static void UpdatePeripheralReadings(Grid grid, string[] values)
    {
        var changed = grid.Children.Count != values.Length;
        while (grid.Children.Count > values.Length) grid.Children.RemoveAt(grid.Children.Count - 1);
        for (var i = 0; i < values.Length; i++)
        {
            if (i == grid.Children.Count)
                grid.Children.Add(new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap });
            var label = (TextBlock)grid.Children[i];
            if (label.Text == values[i]) continue;
            changed = true;
            label.Text = values[i];
            AutomationProperties.SetName(label, SpokenPeripheralReading(values[i]));
        }
        if (changed) ArrangePeripheralReadings(grid, grid.ActualWidth);
    }

    private static void ArrangePeripheralReadings(Grid grid, double width)
    {
        var count = grid.Children.Count;
        if (count == 0) return;
        // Measure whole labels, including estimated values and charging state.
        // Fixed equal columns needlessly split three short readings on a narrow page.
        var columns = 1;
        if (count > 1 && width > 0)
        {
            var required = (count - 1) * grid.ColumnSpacing;
            foreach (var part in grid.Children.OfType<TextBlock>())
            {
                part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                required += Math.Ceiling(part.DesiredSize.Width);
            }
            if (required <= width) columns = count;
        }
        var rows = count / columns;
        if (grid.ColumnDefinitions.Count == columns && grid.RowDefinitions.Count == rows) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = i + 1 < columns ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < rows; i++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < count; i++)
        {
            Grid.SetColumn((FrameworkElement)grid.Children[i], i % columns);
            Grid.SetRow((FrameworkElement)grid.Children[i], i / columns);
        }
    }

    private static bool IsPeripheralHistory(JsonObject device) => device["isHistory"]?.ToString() == "true";

    private static bool IsLastPeripheralReading(JsonObject device, bool unavailable) =>
        unavailable || IsPeripheralHistory(device) || Text(device["state"]) != "online" || device["stale"]?.ToString() == "true";

    private static int? PeripheralPercentage(JsonObject battery) =>
        battery["percentage"] is JsonValue percentage && percentage.TryGetValue<int>(out var number) && number is >= 0 and <= 100
            ? number : null;

    private static string PeripheralDeviceDetails(JsonObject device, string type, bool unavailable = false)
    {
        var connection = Text(device["connection"]) switch {
            "bluetooth" or "ble" => "蓝牙", "usb" => "USB", "wireless" or "receiver" or "dongle" or "usb-2.4g" => "无线接收器", _ => "连接方式未知" };
        var state = Text(device["state"]) switch {
            "online" => "已连接", "disconnected" => "已断开", "sleeping" => "休眠",
            "unsupported" => "不支持读取电量", _ => "状态未知" };
        if (unavailable) state = "上次状态：" + state;
        var historical = IsLastPeripheralReading(device, unavailable);
        var hasReading = device["batteries"] is JsonArray parts && parts.OfType<JsonObject>().Any(part =>
            PeripheralPercentage(part) is not null || !string.IsNullOrWhiteSpace(Text(part["levelText"])) ||
            (!historical && part["charging"] is not null));
        var updated = historical ? "暂无读数" : "等待首次读数";
        if (DateTimeOffset.TryParse(Text(device["updatedAt"]), out var time))
        {
            var local = time.ToLocalTime();
            updated = (historical ? hasReading ? "上次读数 " : "暂无读数 · 上次更新 " : "更新于 ") +
                local.ToString(local.Date == DateTime.Today ? "HH:mm" : "yyyy-MM-dd HH:mm");
        }
        else if (hasReading)
            updated = historical ? "上次读数 · 时间未知" : "更新时间未知";
        var prefix = type.Length == 0 ? "" : type + " · ";
        return prefix + connection + " · " + state + " · " + updated;
    }

    private static string PeripheralEvidence(JsonObject device)
    {
        var support = Text(device["compatibility"]) switch {
            "verified" => "已验证", "implemented" => "协议已实现", "extension" => "扩展支持", _ => "仅识别设备" };
        var updated = DateTimeOffset.TryParse(Text(device["updatedAt"]), out var time) ? time.ToLocalTime().ToString("g") : "更新时间未知";
        return support + " · " + Text(device["source"], "来源未知") + " · " + updated;
    }

    // BAS and standard HID use distinct stable keys for numbered batteries.
    private static string PeripheralPartLabel(string role) => role switch
    {
        "left" => "左耳", "right" => "右耳", "case" => "充电盒", "main" or "primary" or "" => "",
        _ when PeripheralBatteryRole.Number(role) != 0 => "电池 " + role[^1],
        _ => role
    };

    private static string[] PeripheralBatteryText(JsonObject device, bool unavailable = false)
    {
        var historical = IsLastPeripheralReading(device, unavailable);
        string FormatPart(JsonObject battery)
        {
            var role = PeripheralPartLabel(Text(battery["role"]));
            var level = Text(battery["levelText"]).Trim();
            var value = level;
            if (PeripheralPercentage(battery) is { } number)
                value = $"{number}%" + (level.Length > 0 ? "（" + level + "）" : "");
            if (value.Length == 0) value = "—";
            else if (battery["estimated"]?.ToString() == "true") value = "≈" + value;
            var charging = !historical && battery["charging"] is JsonValue charge && charge.TryGetValue<bool>(out var active)
                ? active ? " · 充电中" : " · 未充电" : "";
            return (historical && value != "—" ? "上次 " : "") + (role.Length > 0 ? role + " " : "") + value + charging;
        }
        var batteries = (device["batteries"] as JsonArray ?? []).OfType<JsonObject>()
            .OrderBy(battery => Text(battery["role"]) switch { "main" => 0, "left" => 1, "right" => 2, "case" => 3, _ => 4 })
            .Select(FormatPart).ToArray();
        return batteries.Length > 0 ? batteries : ["—"];
    }
}
