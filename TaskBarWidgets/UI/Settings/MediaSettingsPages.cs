using System.Text.Json;
using TaskbarLyrics.App;
using System.Text.Json.Nodes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using TaskBarWidgets.Contracts;
using TaskBarWidgets.UI.Settings;
using Windows.System;
using Windows.Storage.Pickers;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private readonly Dictionary<string, JsonNode?> _serviceEvents = new(StringComparer.Ordinal);
    private int _offsetRequestSequence;
    private int _offsetLatestRequestId;
    private bool _offsetPumpScheduled;
    private bool _offsetPumpRunning;
    private OffsetPageRequest? _offsetPendingRequest;
    private string _offsetSearch = "";
    private int _offsetPage = 1;
    private StackPanel? _offsetCurrentContent;
    private StackPanel? _offsetHistoryContent;
    private bool _storageBusy;
    private StackPanel? _storageStatus;
    private Task<JsonObject>? _storageRead;
    private sealed record OffsetPageRequest(
        int RequestId,
        int Generation,
        int Page,
        string Search,
        bool Activate,
        TaskCompletionSource<bool> Completion);

    private static JsonObject MediaValues(JsonObject values)
    {
        var result = (JsonObject)values.DeepClone();
        foreach (var (source, alias) in new[] { ("playerLyricOffsets", "playerLyricOffset:"), ("playerLyricProviders", "playerLyricProviders:") })
            if (values[source] is JsonObject items) foreach (var item in items) result[alias + item.Key] = item.Value?.DeepClone();
        if (values["customPlayerSources"] is JsonArray custom) foreach (var item in custom.OfType<JsonObject>()) result["customPlayerEnabled:" + Text(item["sourceAppUserModelId"])] = item["enabled"]?.DeepClone();
        return result;
    }
    private FrameworkElement MediaEditor(string key, string label, string type = "boolean", double min = 0, double max = 100, string? description = null, string[]? choices = null, string[]? labels = null)
    {
        var field = new JsonObject { ["key"] = key, ["label"] = label, ["type"] = type, ["min"] = min, ["max"] = max, ["description"] = description };
        if (choices is not null) {
            var options = new JsonArray(); var numeric = _media.Get(key) is JsonValue value && value.TryGetValue<int>(out _);
            for (var index = 0; index < choices.Length; index++) options.Add(new JsonObject { ["value"] = numeric ? JsonValue.Create(index) : JsonValue.Create(choices[index]), ["label"] = labels?[index] ?? choices[index] });
            field["options"] = options;
        }
        return FieldEditor(field, _media);
    }
    private void RenderMediaPage(string page)
    {
        switch (page) {
            case "sources": RenderSources(); break;
            case "lyrics": RenderLyrics(); break;
            case "displayArea": RenderLyricsAppearance(); break;
            case "trackOffsets": RenderOffsets(); break;
            case "lyricDiagnostics": RenderDiagnostics(); break;
            case "advanced": RenderMaintenance(); break;
            case "about": RenderAbout(); break;
        }
    }
    private void RenderGeneral()
    {
        var registration = Section("登录启动状态");
        var startupStatus = Copy(""); var registeredPath = Copy(""); var currentPath = Copy(""); var startupError = Copy("");
        registration.Children.Add(startupStatus); registration.Children.Add(registeredPath);
        registration.Children.Add(currentPath); registration.Children.Add(startupError);
        var repair = ActionButton("修复并启用登录启动", async () => {
            await ApplyStartupCommandAsync("general.repair_startup", true);
        });
        var pendingStartup = Copy("正在保存登录启动开关的更改…");
        registration.Children.Add(pendingStartup); registration.Children.Add(repair);
        var clear = ActionButton("清除旧启动项", async () => {
            await ApplyStartupCommandAsync("general.auto_run", false);
        });
        registration.Children.Add(clear);
        void RefreshStartup()
        {
            var startup = _schema["startup"] as JsonObject;
            registration.Visibility = startup is null ? Visibility.Collapsed : Visibility.Visible;
            startupStatus.Text = Text(startup?["status"]) switch {
                "enabled" => "已通过当前用户的登录计划任务启用。",
                "repairRequired" => "启动项需要修复，请重新注册到当前程序位置。",
                "error" => "无法读取或验证启动项。",
                _ => "未启用登录启动。" };
            var path = Text(startup?["registeredPath"], Text(startup?["legacyPath"]));
            registeredPath.Text = "已登记位置：" + path;
            registeredPath.Visibility = path.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            currentPath.Text = "当前程序：" + Text(startup?["currentPath"]);
            startupError.Text = Text(startup?["error"]);
            startupError.Visibility = startupError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            repair.IsEnabled = clear.IsEnabled = !_native.Pending.ContainsKey("general.auto_run");
            pendingStartup.Visibility = repair.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
            clear.Visibility = startup?["needsRepair"]?.GetValue<bool>() == true ? Visibility.Visible : Visibility.Collapsed;
        }
        RefreshStartup();
        RegisterReadback(registration, () => (_schema["startup"]?.ToJsonString() ?? "null") + "|" + _native.Pending.ContainsKey("general.auto_run"), RefreshStartup);
        var section = Section("应用界面");
        section.Children.Add(MediaEditor("toolWindowTheme", "界面主题", "select", choices: ["System", "Light", "Dark"], labels: ["跟随系统", "浅色", "深色"]));
        section.Children.Add(Copy("主题更改会自动保存，并同步至设置窗口和快捷卡片。登录启动由上方主程序设置管理。"));
        RenderDataStorage();
    }

    private async Task ApplyStartupCommandAsync(string key, bool value)
    {
        if (!_settingsSyncTask.IsCompleted) await _settingsSyncTask;
        if (_busy || _aiUsageMutating || _weatherPage?.Committing == true)
            throw new InvalidOperationException("设置正在同步，请稍后重试。");
        _busy = true; UpdateSaveStatus();
        var snapshot = _native.Capture();
        try
        {
            var result = await RequestAsync("applyNativeSettings", new Dictionary<string, object> { [key] = value });
            SetNativeReadback(result, snapshot, preservePending: true);
            RefreshSettingControls();
        }
        finally
        {
            _busy = false; UpdateSaveStatus();
            if (_native.Pending.Count + _media.Pending.Count > 0) QueueSettingsSync();
        }
    }

    private void RenderDataStorage()
    {
        var section = Section("数据与备份", "所有运行数据固定在安装目录的 Data 文件夹中；备份不包含缓存、日志和迁移归档。");
        _storageStatus = new StackPanel { Spacing = 6 };
        section.Children.Add(_storageStatus);
        _ = LoadDataStatusAsync();
        var primary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var open = ActionButton("打开数据目录", () => StorageActionAsync("openDataFolder"));
        var backup = ActionButton("立即备份", () => StorageActionAsync("backup"));
        var restore = ActionButton("恢复备份", PickAndRestoreAsync);
        primary.Children.Add(open);
        primary.Children.Add(backup);
        primary.Children.Add(restore);
        section.Children.Add(primary);

        var maintenance = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var import = ActionButton("重新导入旧数据", async () =>
        {
            if (await ConfirmAsync("重新导入旧数据？", "重新扫描旧安装目录和共享 AppData。已有新数据不会覆盖，旧文件会归档；下一次启动时执行。"))
                await StorageActionAsync("importLegacy");
        });
        var clearCache = ActionButton("清理可重建缓存", async () =>
        {
            if (await ConfirmAsync("清理可重建缓存？", "只删除 Data\\cache 中的内容。歌词数据库、单曲偏移、配置、历史、迁移归档和备份不会被删除。"))
                await StorageActionAsync("clearCache");
        });
        maintenance.Children.Add(import);
        maintenance.Children.Add(clearCache);
        section.Children.Add(maintenance);
        foreach (var button in new[] { open, backup, restore, import, clearCache })
            button.IsEnabled = !_storageBusy;
    }

    private void RenderDataStatus(StackPanel section, JsonObject status)
    {
        section.Children.Add(Copy("数据目录：" + Text(status["dataRoot"])));
        section.Children.Add(Copy("布局版本 " + Text(status["layoutVersion"]) + " · 迁移状态 " + Text(status["layoutState"])));
        section.Children.Add(Copy($"个人数据 {FormatBytes(Number(status["personalBytes"]))} · 缓存 {FormatBytes(Number(status["cacheBytes"]))} · 归档 {FormatBytes(Number(status["archiveBytes"]))}"));
        if (status["credentialPresent"]?.GetValue<bool>() == true)
        {
            section.Children.Add(Copy(status["credentialDecryptable"]?.GetValue<bool>() == true
                ? "天气密钥已加密保存（仅当前 Windows 用户可解密）。"
                : "天气密钥无法解密，请重新输入。备份中的密文不能跨用户或跨机器使用。"));
        }
        if (status["containsLegacyPlaintextCredential"]?.GetValue<bool>() == true)
            section.Children.Add(Copy("警告：旧版天气 INI 曾含明文 AppKey，迁移归档中可能仍有该明文。不要分享 Data\\migration\\archive；常规备份不会包含归档。"));
        if (status["migrationWarnings"] is JsonArray warnings)
            foreach (var warning in warnings.Take(4))
                section.Children.Add(Copy("迁移提示：" + Text(warning)));
        if (status["pendingRestore"]?.GetValue<bool>() == true)
            section.Children.Add(Copy("已排队恢复备份；请关闭并重新启动应用以执行。"));
        else if (Text(status["layoutState"]) == "migration-requested")
            section.Children.Add(Copy("已排队重新导入旧数据；请关闭并重新启动应用以执行。"));
        if (!string.IsNullOrWhiteSpace(Text(status["migrationId"])))
            section.Children.Add(Copy("最近迁移 " + Text(status["migrationCompletedAtUtc"], "时间未知")));
        if (!string.IsNullOrWhiteSpace(Text(status["lastBackup"])))
            section.Children.Add(Copy("最近备份：" + Text(status["lastBackup"])));
    }

    private async Task LoadDataStatusAsync()
    {
        var panel = _storageStatus;
        if (panel is null || _closed) return;
        panel.Children.Clear();
        if (_serviceEvents.GetValueOrDefault("dataStatus") is JsonObject cached)
        {
            RenderDataStatus(panel, cached);
            return;
        }

        panel.Children.Add(Copy("正在读取数据状态…"));
        if (_storageBusy) return;
        // A re-render may attach another panel to the same request. A storage
        // command invalidates that read, even if the command finishes first.
        var read = _storageRead ??= RequestAsync("getDataStatus");
        try
        {
            var status = await read;
            if (_closed || _storageRead != read || _storageStatus != panel) return;
            _serviceEvents["dataStatus"] = status;
            panel.Children.Clear();
            RenderDataStatus(panel, status);
        }
        catch (Exception error)
        {
            if (_closed || _storageRead != read || _storageStatus != panel) return;
            panel.Children.Clear();
            panel.Children.Add(Copy("读取数据状态失败：" + error.Message));
            panel.Children.Add(ActionButton("重新读取", LoadDataStatusAsync));
        }
        finally
        {
            if (_storageRead == read && (_storageStatus == panel || _storageStatus is null))
                _storageRead = null;
        }
    }

    private async Task StorageActionAsync(string action, string? path = null)
    {
        if (_storageBusy || _closed) return;
        _storageBusy = true;
        _storageRead = null;
        if (_currentPage == "general") RenderPage();
        try
        {
            var response = await RequestAsync("storageCommand", new { action, path });
            if (_closed) return;
            _serviceEvents["dataStatus"] = response["status"]?.DeepClone() ?? response;
            if (action == "backup" && response["path"] is JsonNode backupPath)
                ShowNotice("备份已保存：" + Text(backupPath), InfoBarSeverity.Success);
        }
        catch (Exception error)
        {
            if (!_closed) ShowError("数据操作失败：" + error.Message);
        }
        finally
        {
            _storageBusy = false;
            if (!_closed && _currentPage == "general") RenderPage();
        }
    }

    private async Task PickAndRestoreAsync()
    {
        if (_storageBusy) return;
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".zip");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        if (!await ConfirmAsync("恢复备份？",
                "备份会先校验清单、版本、路径和 SHA256，并排队到下一次冷启动。执行前会自动生成 pre-restore-latest.zip；失败时回滚当前数据。"))
            return;
        await StorageActionAsync("scheduleRestore", file.Path);
    }

    private static string FormatBytes(double bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => $"{bytes / 1024 / 1024 / 1024:0.0} GB",
        >= 1024 * 1024 => $"{bytes / 1024 / 1024:0.0} MB",
        >= 1024 => $"{bytes / 1024:0.0} KB",
        _ => $"{bytes:0} B"
    };

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot,
            RequestedTheme = _root.RequestedTheme,
            Title = title,
            Content = message,
            PrimaryButtonText = "继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private void RenderLyrics()
    {
        var behavior = Section("歌词显示");
        behavior.Children.Add(MediaEditor("showLyricTranslation", "显示歌词翻译"));
        behavior.Children.Add(MediaEditor("enableWordScanning", "逐词扫描"));
        var spectrum = Section("音频频谱", "启用后会读取系统正在播放的声音，仅用于实时频谱。关闭或撤销授权后停止读取。");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var retryCapture = ActionButton("重试采集", () => ServiceCommandAsync("retrySpectrumCapture"));
        var revokeAccess = ActionButton("停止并撤销授权", () => ServiceCommandAsync("revokeSpectrumAudioAccess"));
        AutomationProperties.SetAutomationId(retryCapture, "retry-spectrum");
        AutomationProperties.SetAutomationId(revokeAccess, "revoke-spectrum");
        actions.Children.Add(retryCapture);
        actions.Children.Add(revokeAccess);
        void RefreshSpectrumActions()
        {
            var granted = _media.Bool("spectrumAudioAccessGranted");
            var disabled = _media.Text("spectrumDisplayMode", "Disabled") == "Disabled";
            retryCapture.IsEnabled = granted && !disabled;
            revokeAccess.IsEnabled = granted;
        }
        RefreshSpectrumActions();
        RegisterReadback(actions, () => _media.Bool("spectrumAudioAccessGranted") + "|" + _media.Text("spectrumDisplayMode", "Disabled"), RefreshSpectrumActions);
        var modes = new[] { "Disabled", "PureMusicOnly", "PureMusicOrNoLyrics", "Always" };
        var choice = new ComboBox { Header = "显示策略", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in new[] { "关闭", "仅纯音乐时", "纯音乐或无歌词时", "始终显示" }) choice.Items.Add(label);
        choice.SelectedIndex = Math.Max(0, Array.IndexOf(modes, _media.Text("spectrumDisplayMode", "Disabled")));
        choice.SelectionChanged += async (_, _) => await GuardAsync(async () => {
            if (_refreshingControls || choice.SelectedIndex < 0) return;
            var mode = modes[choice.SelectedIndex];
            if (mode != "Disabled" && !_media.Bool("spectrumAudioAccessGranted")) {
                var dialog = new ContentDialog { XamlRoot = _root.XamlRoot, RequestedTheme = _root.RequestedTheme, Title = "允许读取系统播放声音？", Content = "频谱只在需要显示时读取扬声器或耳机当前播放的声音。可随时在这里撤销。", PrimaryButtonText = "允许并启用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary) await ServiceCommandAsync("confirmSpectrumAudioAccess", JsonValue.Create(mode));
                else {
                    var refreshing = _refreshingControls;
                    _refreshingControls = true;
                    try { choice.SelectedIndex = Math.Max(0, Array.IndexOf(modes, _media.Text("spectrumDisplayMode", "Disabled"))); }
                    finally { _refreshingControls = refreshing; }
                }
            }
            else { _media.Set("spectrumDisplayMode", mode); RefreshSpectrumActions(); Changed(); }
        });
        RegisterSettingReadback(choice, _media, "spectrumDisplayMode", () => choice.SelectedIndex = Math.Max(0, Array.IndexOf(modes, _media.Text("spectrumDisplayMode", "Disabled"))));
        spectrum.Children.Add(choice);
        string CaptureStatus() => Text((_serviceEvents.GetValueOrDefault("spectrumCaptureState") as JsonObject)?["message"], _media.Bool("spectrumAudioAccessGranted") ? "已授权系统音频访问。" : "尚未授权系统音频访问。");
        var captureStatus = Copy(CaptureStatus()); spectrum.Children.Add(captureStatus);
        RegisterReadback(captureStatus, CaptureStatus, () => captureStatus.Text = CaptureStatus());
        spectrum.Children.Add(actions);
        var presets = new (string Label, SpectrumTuningSettings Tuning)[] {
            ("柔和", new() { BarCount = 24, BackendAttack = 0.50, BackendRelease = 0.25,
                FrontendRise = 0.40, FrontendFall = 0.18, MinBarHeight = 4, BarHeightRange = 20, BarOpacity = 0.65 }),
            ("均衡", SpectrumTuningSettings.CreateDefault()),
            ("动感", new() { BackendAttack = 0.95, BackendRelease = 0.65,
                FrontendRise = 0.90, FrontendFall = 0.50, BarHeightRange = 32, BarOpacity = 0.90 })
        };
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var preset = new ComboBox { Header = "频谱效果", PlaceholderText = "当前配置", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(preset, "频谱效果");
        AutomationProperties.SetAutomationId(preset, "setting-spectrumPreset");
        foreach (var option in presets)
            preset.Items.Add(new ComboBoxItem { Content = option.Label, Tag = JsonSerializer.SerializeToNode(option.Tuning, jsonOptions) });
        void ReadPreset()
        {
            // Opening the page must never replace an existing custom configuration.
            var current = _media.Get("spectrumTuning") ?? JsonSerializer.SerializeToNode(SpectrumTuningSettings.CreateDefault(), jsonOptions);
            preset.SelectedItem = preset.Items.OfType<ComboBoxItem>().FirstOrDefault(item => JsonNode.DeepEquals(item.Tag as JsonNode, current));
        }
        ReadPreset();
        preset.SelectionChanged += (_, _) => {
            if (_refreshingControls || preset.SelectedItem is not ComboBoxItem item) return;
            _media.SetNode("spectrumTuning", item.Tag as JsonNode); Changed();
        };
        RegisterSettingReadback(preset, _media, "spectrumTuning", ReadPreset);
        spectrum.Children.Insert(spectrum.Children.IndexOf(choice) + 1, preset);
    }
    private void RenderLyricsAppearance()
    {
        var style = Section("歌词样式", "共用字体、字号、背景色与透明度在任务栏与布局中设置。");
        style.Children.Add(MediaEditor("foregroundColorMode", "任务栏歌词颜色", "select", choices: ["Dark", "Light", "Custom", "System"], labels: ["深色", "浅色", "自定义", "跟随系统"]));
        style.Children.Add(MediaEditor("foregroundColor", "自定义文字颜色", "color"));
        style.Children.Add(MediaEditor("showTextShadow", "文字阴影"));
        style.Children.Add(MediaEditor("showBorder", "显示歌词边框"));
        var cover = Section("封面与布局");
        cover.Children.Add(MediaEditor("showCover", "显示封面"));
        cover.Children.Add(MediaEditor("coverPosition", "封面位置", "select", choices: ["Left", "Right"], labels: ["歌词左侧", "歌词右侧"]));
        cover.Children.Add(MediaEditor("lyricsTextAlignment", "歌词对齐", "select", choices: ["Left", "Center", "Right"], labels: ["左侧", "居中", "右侧"]));
        cover.Children.Add(MediaEditor("lyricsLayoutScalePercent", "整体布局缩放（%）", "number", 25, 300, description: "按比例缩放歌词文字、封面、间距与频谱的整体尺寸。"));
        cover.Children.Add(MediaEditor("coverSize", "基础封面尺寸", "number", 12, 200));
        cover.Children.Add(MediaEditor("coverGap", "封面间距", "number", 0, 240));
        cover.Children.Add(MediaEditor("coverCornerRadius", "封面圆角", "number", 0, 100));
    }
    private IEnumerable<(string Id, string Label, string Key, bool Custom)> SourceList()
    {
        var order = (_media.Get("sourceRecognitionOrder") as JsonArray)?.Select(node => Text(node)).ToList() ?? [];
        var custom = (_media.Get("customPlayerSources") as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        foreach (var id in BuiltInPlayers.Ids) if (!order.Contains(id, StringComparer.Ordinal)) order.Add(id);
        foreach (var id in order) {
            var known = BuiltInPlayers.All.FirstOrDefault(player => player.Id == id);
            if (known is not null) yield return (id, known.Label, known.Key, false);
            else if (custom.FirstOrDefault(item => Text(item["sourceAppUserModelId"]) == id) is { } item) yield return (id, Text(item["displayName"], id), "customPlayerEnabled:" + id, true);
        }
    }
    private sealed record SourceRow((string Id, string Label, string Key, bool Custom) Source,
        Border Surface, Button Handle, ToggleSwitch Enabled, Action<int> SetPosition)
    {
        public string Id => Source.Id;
    }
    private readonly List<SourceRow> _sourceRows = [];
    private Border? _sourceOrderSurface;
    private StackPanel? _reorderingSources;
    private bool IsReorderingSources => _reorderingSources is not null;
    private void RenderSources()
    {
        _sourceRows.Clear();
        var sources = Section("播放器优先级", "优先识别排在前面的播放器。拖动左侧手柄即可排序。");
        var rows = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        _sourceOrderSurface = new Border { Child = rows, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "SourcePriorityList" };
        sources.Children.Add(_sourceOrderSurface);
        void RefreshSources()
        {
            var list = SourceList().ToList();
            if (list.Count == _sourceRows.Count && list.ToHashSet().SetEquals(_sourceRows.Select(row => row.Source))) {
                foreach (var row in _sourceRows)
                    row.Enabled.IsOn = _media.Bool(row.Source.Key, row.Id == "AppleMusic");
                if (!ReferenceEquals(_reorderingSources, rows))
                    ApplySourceOrder(rows, list.Select(source => source.Id).ToArray());
                return;
            }
            var focused = _root.XamlRoot is null ? null : FocusManager.GetFocusedElement(_root.XamlRoot) as Control;
            var focusId = focused is not null && _sourceRows.Any(item => item.Surface.Child is Grid row && row.Children.Contains(focused))
                ? AutomationProperties.GetAutomationId(focused) : "";
            _sourceRows.Clear(); rows.Children.Clear();
            for (var index = 0; index < list.Count; index++) {
                var source = list[index];
                var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 10, 8, 10), MinHeight = 64, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "SourcePriorityRowContent" };
                foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
                Border? surface = null;
                var handle = new PointerDragButton { Content = ReorderDots(), DragLabel = source.Label, Width = 32, Height = 36, Padding = new Thickness(0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Tag = "source:" + source.Id };
                AutomationProperties.SetAutomationId(handle, "source-handle-" + source.Id);
                ToolTipService.SetToolTip(handle, "拖动调整优先级；Alt + ↑ / ↓ 调整，Enter 打开设置");
                handle.StartPointerDrag = (button, args) => {
                    if (_busy || IsReorderingSources || !IsCurrentSourceList(rows)) return false;
                    var dragRows = _sourceRows.Select(item => item.Surface).ToArray();
                    var sourceIndex = Array.IndexOf(dragRows, surface);
                    if (sourceIndex < 0) return false;
                    return _pointerReorder?.Begin(button, args, null, point => MoveSourcePointerDrag(dragRows, sourceIndex, point), point => {
                        if (IsCurrentSourceList(rows) && SourceDropGap(point) is { } gap) { _pointerReorder.Record("source-drop", $"gap={gap}"); _ = GuardAsync(() => ReorderSourceAsync(source.Id, gap)); }
                        else _pointerReorder?.Record("source-drop-rejected", "no-target");
                    }, surface, () => PointerReorder.CreateDragGhost("\uE8D6", source.Label, source.Custom ? "自定义播放器" : "内置播放器")) == true;
                };
                handle.Click += (_, _) => OpenSource(source.Id);
                handle.KeyDown += async (_, args) => {
                    var alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
                    if (!alt || args.Key is not (VirtualKey.Up or VirtualKey.Down)) return;
                    args.Handled = true;
                    if (!IsCurrentSourceList(rows) || handle.FocusState == FocusState.Unfocused) return;
                    await GuardAsync(() => MoveSourceAsync(source.Id, args.Key == VirtualKey.Up ? -1 : 1));
                };
                row.Children.Add(handle);
                var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                labels.Children.Add(new TextBlock { Text = source.Label, FontSize = 14, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
                var priority = new TextBlock
                {
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                };
                labels.Children.Add(UiThemeStyles.Apply(priority, "CardTextSecondary"));
                Grid.SetColumn(labels, 1); row.Children.Add(labels);
                var enabled = SettingsToggle.Compact(_media.Bool(source.Key, source.Id == "AppleMusic"), "启用" + source.Label,
                    "source-enabled-" + source.Id,
                    changed: value => { _media.Set(source.Key, value); Changed(); });
                Grid.SetColumn(enabled, 2); row.Children.Add(enabled);
                var menu = ThemeFlyout(new MenuFlyout());
                var settings = new MenuFlyoutItem { Text = "设置" }; settings.Click += (_, _) => OpenSource(source.Id); menu.Items.Add(settings);
                MenuFlyoutItem AddMove(string text, int delta)
                {
                    var move = new MenuFlyoutItem { Text = text };
                    move.Click += async (_, _) => {
                        if (IsCurrentSourceList(rows)) await GuardAsync(() => MoveSourceAsync(source.Id, delta));
                    };
                    menu.Items.Add(move);
                    return move;
                }
                var up = AddMove("提高优先级", -1);
                var down = AddMove("降低优先级", 1);
                void SetPosition(int position)
                {
                    priority.Text = $"优先级 {position + 1} · " + (source.Custom ? "自定义播放器" : "内置播放器");
                    AutomationProperties.SetName(handle, source.Label + "，优先级 " + (position + 1) + "；拖动排序，Alt 加上下方向键调整，Enter 打开设置");
                    up.IsEnabled = position > 0;
                    down.IsEnabled = position + 1 < list.Count;
                }
                var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Width = 36, Height = 36, Padding = new Thickness(0), Flyout = menu, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAutomationId(more, "source-more-" + source.Id);
                AutomationProperties.SetName(more, source.Label + "的更多操作");
                Grid.SetColumn(more, 3); row.Children.Add(more);
                surface = UiThemeStyles.Apply(new Border { Child = row, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "SourcePriorityRow" }, "SettingsSourceSurface");
                surface.ContextFlyout = menu;
                SetPosition(index);
                _sourceRows.Add(new SourceRow(source, surface, handle, enabled, SetPosition));
                rows.Children.Add(surface);
            }
            if (focusId.Length > 0) {
                var control = rows.Children.OfType<Border>().Select(item => item.Child).OfType<Grid>()
                    .SelectMany(row => row.Children.OfType<Control>()).FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == focusId);
                if (IsCurrentSourceList(rows)) control?.Focus(FocusState.Programmatic);
            }
        }
        RefreshSources();
        // Reordering can unload a row. Keep toggle readback on the stable list.
        RegisterReadback(rows, () => JsonSerializer.Serialize(SourceList().Select(source => new {
            source.Id, source.Label, source.Key, source.Custom, Enabled = _media.Bool(source.Key, source.Id == "AppleMusic")
        })), RefreshSources);
        sources.Children.Add(ActionButton("发现正在运行的播放器", () => ServiceCommandAsync("discoverPlayerSessions")));
        var discovery = new StackPanel { Spacing = 8 }; sources.Children.Add(discovery);
        void RefreshDiscovery()
        {
            discovery.Children.Clear();
            if (_serviceEvents.GetValueOrDefault("playerSessions") is JsonObject discovered && discovered["sessions"] is JsonArray sessions) {
                if (sessions.Count == 0) discovery.Children.Add(Copy("没有发现可添加的媒体会话，请先在播放器内开始播放。"));
                foreach (var session in sessions.OfType<JsonObject>().Where(item => item["isBuiltIn"]?.ToString() != "true")) {
                    var add = ActionButton("添加 " + Text(session["displayName"]), () => ServiceCommandAsync("addPlayerSource", new JsonObject { ["sourceAppUserModelId"] = Text(session["sourceAppUserModelId"]), ["displayName"] = Text(session["displayName"]), ["iconDataUrl"] = Text(session["iconDataUrl"]), ["enabled"] = true }));
                    discovery.Children.Add(add);
                }
            }
        }
        RefreshDiscovery();
        RegisterReadback(discovery, () => _serviceEvents.GetValueOrDefault("playerSessions")?.ToJsonString() ?? "null", RefreshDiscovery);
        var local = Section("本地歌词与封面", "优先匹配音乐目录内的同名 .lrc、.qrc 或 .krc 歌词文件。在线封面不可用时，也会在音乐目录内查找封面图。");
        local.Children.Add(MediaEditor("enableLocalLyrics", "使用本地歌词与封面"));
        var folders = new TextBox { Header = "本地音乐目录（每行一个）", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, Text = string.Join(Environment.NewLine, (_media.Get("localMusicFolders") as JsonArray)?.Select(item => Text(item)) ?? []) };
        RegisterSettingReadback(folders, _media, "localMusicFolders", () => folders.Text = string.Join(Environment.NewLine, (_media.Get("localMusicFolders") as JsonArray)?.Select(item => Text(item)) ?? []));
        folders.TextChanged += (_, _) => { _media.Set("localMusicFolders", folders.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); Changed(); }; local.Children.Add(ConditionalField("localMusicFolders", folders));
    }
    private static Grid ReorderDots()
    {
        var dots = new Grid { Width = 14, Height = 20, IsHitTestVisible = false };
        for (var index = 0; index < 6; index++) dots.Children.Add(UiThemeStyles.Apply(new Microsoft.UI.Xaml.Shapes.Ellipse {
            Width = 3, Height = 3, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(index % 2 * 7 + 2, index / 2 * 6 + 2, 0, 0) }, "SettingsReorderDot"));
        return dots;
    }
    private int? SourceDropGap(Point point)
    {
        if (_sourceOrderSurface is null || _pageScroll is null || !ContainsPoint(_pageScroll, point) || !ContainsPoint(_sourceOrderSurface, point)) return null;
        for (var index = 0; index < _sourceRows.Count; index++) {
            var row = _sourceRows[index].Surface;
            var bounds = PointerReorder.LayoutBounds(row, _navigation);
            if (point.Y < bounds.Y + bounds.Height / 2) return index;
        }
        return _sourceRows.Count;
    }
    private void MoveSourcePointerDrag(Border[] rows, int sourceIndex, Point point)
    {
        if (_busy || IsReorderingSources) { CancelReorder(); return; }
        _split.IsPaneOpen = false;
        if (SourceDropGap(point) is not { } gap)
        {
            _pointerReorder?.HideInsertion();
            _pointerReorder?.ClearRowPreview();
            SetHeaderStatus("拖到列表内 · Esc 取消");
            return;
        }
        _pointerReorder?.PreviewList(rows, sourceIndex, gap, 8);
        SetHeaderStatus("松开调整优先级 · Esc 取消");
    }
    private bool IsCurrentSourceList(StackPanel rows) => !_closed && !_shutdown && _currentPage == "sources" &&
        ReferenceEquals(_sourceOrderSurface?.Child, rows) && rows.IsLoaded;

    private void ApplySourceOrder(StackPanel rows, string[] order)
    {
        if (order.Length != _sourceRows.Count || order.SequenceEqual(_sourceRows.Select(row => row.Id))) return;
        var byId = _sourceRows.ToDictionary(row => row.Id);
        if (!order.ToHashSet().SetEquals(byId.Keys)) return;
        var focused = rows.XamlRoot is null ? null : FocusManager.GetFocusedElement(rows.XamlRoot) as DependencyObject;
        while (focused is not null && VisualTreeHelper.GetParent(focused) is { } parent && !ReferenceEquals(parent, rows))
            focused = parent;
        var anchor = Array.FindIndex(order, id => ReferenceEquals(byId[id].Surface, focused));

        // Keep the focused row attached. Place its neighbors from the outside in.
        void Place(int index)
        {
            var surface = byId[order[index]].Surface;
            if (ReferenceEquals(rows.Children[index], surface)) return;
            rows.Children.Remove(surface);
            rows.Children.Insert(index, surface);
        }
        for (var i = 0; i < anchor; i++) Place(i);
        for (var i = order.Length - 1; i > anchor; i--) Place(i);
        for (var i = 0; i < order.Length; i++) {
            if (_sourceRows[i].Id == order[i]) continue;
            _sourceRows[i] = byId[order[i]];
            _sourceRows[i].SetPosition(i);
        }
    }

    private Task MoveSourceAsync(string id, int delta)
    {
        if (_sourceOrderSurface?.Child is not StackPanel rows || !IsCurrentSourceList(rows)) return Task.CompletedTask;
        CancelReorder();
        var index = _sourceRows.FindIndex(row => row.Id == id);
        if (index < 0 || index + delta < 0 || index + delta >= _sourceRows.Count) return Task.CompletedTask;
        return ReorderSourceAsync(id, index + delta + (delta > 0 ? 1 : 0));
    }
    private async Task ReorderSourceAsync(string id, int gap)
    {
        if (_busy || IsReorderingSources || _sourceOrderSurface?.Child is not StackPanel rows || !IsCurrentSourceList(rows)) return;
        var order = _sourceRows.Select(row => row.Id).ToArray();
        var updated = ReorderSequence.MoveToGap(order, id, gap);
        if (order.SequenceEqual(updated)) return;
        _reorderingSources = rows;
        try {
            ApplySourceOrder(rows, updated);
            SetHeaderStatus("正在保存优先级…");
            await ServiceCommandAsync("reorderSources", JsonSerializerNode(updated));
        }
        finally {
            _reorderingSources = null;
            // Only the visual order was speculative. A failed command leaves the saved order intact.
            if (IsCurrentSourceList(rows)) {
                ApplySourceOrder(rows, SourceList().Select(source => source.Id).ToArray());
                UpdateSaveStatus();
            }
        }
    }
    private void OpenSource(string id)
    {
        var source = SourceList().First(item => item.Id == id);
        _properties.Children.Clear();
        var close = new Button { Content = "关闭属性", HorizontalAlignment = HorizontalAlignment.Right }; close.Click += (_, _) => _split.IsPaneOpen = false; _properties.Children.Add(close);
        var title = new TextBlock { Text = source.Label, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _properties.Children.Add(title);
        RegisterReadback(title, () => SourceList().FirstOrDefault(item => item.Id == id).Label ?? "", () => title.Text = SourceList().FirstOrDefault(item => item.Id == id).Label ?? source.Label);
        var ordering = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, delta) in new[] { ("优先", -1), ("靠后", 1) })
            ordering.Children.Add(ActionButton(label, () => ordering.IsLoaded && _split.IsPaneOpen ? MoveSourceAsync(id, delta) : Task.CompletedTask));
        _properties.Children.Add(ordering);
        _properties.Children.Add(MediaEditor("playerLyricOffset:" + id, "歌词同步偏移（毫秒）", "number", -5000, 5000));
        _properties.Children.Add(Copy("歌词源按优先顺序尝试，关闭某个歌词源会保留其位置。浏览器媒体仅显示元数据，不查找歌词。"));
        var providerRows = new StackPanel { Spacing = 12 }; _properties.Children.Add(providerRows);
        void RefreshProviders()
        {
            var focused = _root.XamlRoot is null ? null : FocusManager.GetFocusedElement(_root.XamlRoot) as Control;
            var focusId = focused is not null && providerRows.Children.OfType<Grid>().Any(row => row.Children.Contains(focused))
                ? AutomationProperties.GetAutomationId(focused) : "";
            providerRows.Children.Clear();
            if (_media.Get("playerLyricProviders:" + id) is JsonArray providers) {
                for (var index = 0; index < providers.Count; index++) {
                    if (providers[index] is not JsonObject provider) continue;
                    var position = index;
                    var providerId = Text(provider["providerId"]);
                    var line = new Grid { ColumnSpacing = 4 };
                    for (var column = 0; column < 4; column++)
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = column == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                    var check = SettingsToggle.Compact(provider["enabled"]?.ToString() == "true", ProviderLabel(Text(provider["providerId"])),
                        $"lyric-provider-enabled-{id}-{Text(provider["providerId"])}");
                    void Toggle(bool enabled) {
                        if (_refreshingControls || _media.Get("playerLyricProviders:" + id) is not JsonArray updated) return;
                        var current = updated.OfType<JsonObject>().FirstOrDefault(item => Text(item["providerId"]) == providerId);
                        if (current is null) return;
                        current["enabled"] = enabled; _media.SetNode("playerLyricProviders:" + id, updated); Changed();
                    }
                    RegisterSettingReadback(check, _media, "playerLyricProviders:" + id, () => check.IsOn =
                        (_media.Get("playerLyricProviders:" + id) as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => Text(item["providerId"]) == providerId)?["enabled"]?.ToString() == "true");
                    check.Toggled += (_, _) => Toggle(check.IsOn);
                    line.Children.Add(new TextBlock { Text = ProviderLabel(Text(provider["providerId"])), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                    Grid.SetColumn(check, 1); line.Children.Add(check);
                    foreach (var (delta, column, glyph) in new[] { (-1, 2, "↑"), (1, 3, "↓") }) {
                        var button = new Button { Content = glyph, MinHeight = 28, MinWidth = 28, Padding = new Thickness(4), IsEnabled = position + delta >= 0 && position + delta < providers.Count };
                        AutomationProperties.SetName(button, (delta < 0 ? "上移" : "下移") + ProviderLabel(Text(provider["providerId"])));
                        button.Click += (_, _) => {
                            if (_media.Get("playerLyricProviders:" + id) is not JsonArray updated) return;
                            var current = updated.ToList().FindIndex(item => Text(item?["providerId"]) == providerId);
                            if (current < 0 || current + delta < 0 || current + delta >= updated.Count) return;
                            var moved = updated[current]!.DeepClone(); updated.RemoveAt(current); updated.Insert(current + delta, moved);
                            _media.SetNode("playerLyricProviders:" + id, updated); Changed(); OpenSource(id);
                        };
                        Grid.SetColumn(button, column); line.Children.Add(button);
                    }
                    providerRows.Children.Add(line);
                }
            }
            if (focusId.Length > 0) {
                var control = providerRows.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<Control>())
                    .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == focusId);
                DispatcherQueue.TryEnqueue(() => control?.Focus(FocusState.Programmatic));
            }
        }
        RefreshProviders();
        RegisterReadback(providerRows, () => new JsonArray(((_media.Get("playerLyricProviders:" + id) as JsonArray)?.OfType<JsonObject>() ?? [])
            .Select(provider => (JsonNode?)JsonValue.Create(Text(provider["providerId"]))).ToArray()).ToJsonString(), RefreshProviders);
        if (source.Custom && (_media.Get("customPlayerSources") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => Text(item["sourceAppUserModelId"]) == id) is { } custom) {
            var name = new TextBox { Header = "显示名称", Text = source.Label }; _properties.Children.Add(name);
            string CurrentName() => SourceList().FirstOrDefault(item => item.Id == id).Label ?? source.Label;
            RegisterReadback(name, CurrentName, () => name.Text = CurrentName());
            _properties.Children.Add(ActionButton("保存播放器名称", async () => {
                var value = (_media.Get("customPlayerSources") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(item => Text(item["sourceAppUserModelId"]) == id);
                if (value is null) return;
                value["displayName"] = name.Text; await ServiceCommandAsync("updatePlayerSource", value);
            }));
            _properties.Children.Add(ActionButton("移除此播放器", () => ServiceCommandAsync("removePlayerSource", JsonValue.Create(id))));
        }
        _split.IsPaneOpen = true;
    }
    private static string ProviderLabel(string id) => id switch { "QQMusic" => "QQ 音乐", "Netease" => "网易云音乐", "Kugou" => "酷狗音乐", _ => id };
    private static JsonNode? JsonSerializerNode(object? value) => System.Text.Json.JsonSerializer.SerializeToNode(value);
    private void RenderOffsets()
    {
        var current = Section("当前歌曲", "偏移按歌曲与歌词源分别保存，修改后立即作用于当前歌词。");
        _offsetCurrentContent = current;
        var history = Section("已保存偏移");
        var search = new TextBox { PlaceholderText = "搜索歌曲或歌手", Text = _offsetSearch }; history.Children.Add(search);
        history.Children.Add(ActionButton("搜索 / 刷新", async () =>
        {
            _offsetSearch = search.Text;
            _offsetPage = 1;
            await QueueOffsetQuery(_pageGeneration, activate: false);
        }));
        _offsetHistoryContent = new StackPanel { Spacing = 10 };
        history.Children.Add(_offsetHistoryContent);
        RefreshOffsetsContent();
    }

    private void RefreshOffsetsContent(bool updateCurrent = true)
    {
        if (_offsetCurrentContent is not { } current || _offsetHistoryContent is not { } history) return;
        // Keep the page sections and search controls attached so data readback
        // cannot replay their entrance transitions or discard in-progress input.
        if (updateCurrent)
        {
            current.Children.Clear();
            if (_serviceEvents.GetValueOrDefault("currentTrackOffset") is JsonObject track) {
                current.Children.Add(new TextBlock { Text = Text(track["title"]) + " — " + Text(track["artist"]), TextWrapping = TextWrapping.Wrap });
                current.Children.Add(Copy("歌词源：" + Text(track["lyricSource"]) + "；播放器偏移：" + Text(track["playerOffsetMilliseconds"]) + " ms"));
                var offset = new NumberBox { Header = "单曲偏移（毫秒）", Value = Number(track["trackOffsetMilliseconds"]), Minimum = -5000, Maximum = 5000, SmallChange = 100, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
                current.Children.Add(offset); current.Children.Add(ActionButton("应用到当前歌曲", () => ServiceCommandAsync("setCurrentTrackOffset", JsonValue.Create(offset.Value))));
            } else current.Children.Add(Copy("尚无确定歌词源的歌曲。"));
        }
        history.Children.Clear();
        if (_serviceEvents.GetValueOrDefault("trackOffsetEntries") is JsonObject page && page["entries"] is JsonArray entries) {
            foreach (var entry in entries.OfType<JsonObject>()) {
                var content = new StackPanel { Spacing = 6 };
                var offset = new NumberBox { Header = "偏移（毫秒）", Value = Number(entry["offsetMilliseconds"]), Minimum = -5000, Maximum = 5000, SmallChange = 100, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact }; content.Children.Add(offset);
                content.Children.Add(Copy("歌词源：" + Text(entry["lyricSource"]) + "；播放器：" + Text(entry["sourceApp"])));
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(ActionButton("保存偏移", () => ServiceCommandAsync("setStoredTrackOffset", new JsonObject { ["key"] = entry["key"]?.DeepClone(), ["offsetMilliseconds"] = offset.Value })));
                buttons.Children.Add(ActionButton("删除这条偏移", () => ServiceCommandAsync("deleteTrackOffset", entry["key"]?.DeepClone()))); content.Children.Add(buttons);
                history.Children.Add(new Expander { Header = Text(entry["title"]) + " — " + Text(entry["artist"]) + $"  {Number(entry["offsetMilliseconds"]):+0;-0;0} ms", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch });
            }
            var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previous = ActionButton("上一页", async () =>
            {
                _offsetPage--;
                await QueueOffsetQuery(_pageGeneration, activate: false);
            });
            previous.IsEnabled = _offsetPage > 1; paging.Children.Add(previous);
            paging.Children.Add(Copy($"{_offsetPage} / {Number(page["pageCount"], 1):0} 页，共 {Number(page["totalCount"]):0} 条"));
            var next = ActionButton("下一页", async () =>
            {
                _offsetPage++;
                await QueueOffsetQuery(_pageGeneration, activate: false);
            });
            next.IsEnabled = _offsetPage < Number(page["pageCount"], 1); paging.Children.Add(next); history.Children.Add(paging);
        }
        else history.Children.Add(Copy("尚未载入偏移列表。"));
    }

    private void BeginOffsetsPageEntry(int generation) => _ = QueueOffsetQuery(generation, activate: true);

    private void LeaveOffsetsPage()
    {
        _offsetLatestRequestId = ++_offsetRequestSequence;
        CancelPendingOffsetQuery();
        _offsetCurrentContent = null;
        _offsetHistoryContent = null;
    }

    private void CancelPendingOffsetQuery()
    {
        var pending = _offsetPendingRequest;
        _offsetPendingRequest = null;
        pending?.Completion.TrySetResult(false);
    }

    private Task<bool> QueueOffsetQuery(int generation, bool activate)
    {
        if (_currentPage != "trackOffsets" || generation != _pageGeneration)
            return Task.FromResult(false);
        var requestId = ++_offsetRequestSequence;
        _offsetLatestRequestId = requestId;
        CancelPendingOffsetQuery();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _offsetPendingRequest = new OffsetPageRequest(
            requestId,
            generation,
            _offsetPage,
            _offsetSearch,
            activate,
            completion);
        ScheduleOffsetPump();
        return completion.Task;
    }

    private void ScheduleOffsetPump()
    {
        if (_offsetPumpScheduled) return;
        _offsetPumpScheduled = true;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                _offsetPumpScheduled = false;
                _ = PumpOffsetRequestsAsync();
            }))
        {
            _offsetPumpScheduled = false;
            _ = PumpOffsetRequestsAsync();
        }
    }

    private async Task PumpOffsetRequestsAsync()
    {
        if (_offsetPumpRunning) return;
        _offsetPumpRunning = true;
        try
        {
            while (_offsetPendingRequest is { } request)
            {
                _offsetPendingRequest = null;
                if (!IsOffsetRequestCurrent(request))
                {
                    request.Completion.TrySetResult(false);
                    continue;
                }

                var commands = new List<(string Action, JsonNode? Value)>(request.Activate ? 2 : 1);
                if (request.Activate) commands.Add(("trackOffsetsPageActivated", null));
                commands.Add(("queryTrackOffsets", new JsonObject
                {
                    ["requestId"] = request.RequestId,
                    ["page"] = request.Page,
                    ["pageSize"] = 25,
                    ["search"] = request.Search,
                    ["lyricSource"] = "All",
                    ["sort"] = "updated"
                }));

                var snapshot = _media.Capture();
                var responses = new List<JsonObject>(commands.Count);
                var valid = true;
                foreach (var (action, value) in commands)
                {
                    try
                    {
                        var response = await RequestAsync("settingsCommand", new { action, value });
                        if (!IsOffsetRequestCurrent(request)) { valid = false; break; }
                        responses.Add(response);
                    }
                    catch (OperationCanceledException) when (_closed)
                    {
                        valid = false;
                        break;
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        if (IsOffsetRequestCurrent(request)) ShowError(error.Message);
                        valid = false;
                        break;
                    }
                }

                if (!valid || !IsOffsetRequestCurrent(request))
                {
                    request.Completion.TrySetResult(false);
                    continue;
                }
                foreach (var response in responses)
                    ApplyServiceResponse(response, snapshot);
                RefreshOffsetsContent(updateCurrent: request.Activate);
                UpdateSaveStatus();
                request.Completion.TrySetResult(true);
            }
        }
        finally
        {
            _offsetPumpRunning = false;
            if (_offsetPendingRequest is not null) ScheduleOffsetPump();
        }
    }

    private bool IsOffsetRequestCurrent(OffsetPageRequest request) =>
        !_closed &&
        _currentPage == "trackOffsets" &&
        request.Generation == _pageGeneration &&
        request.RequestId == _offsetLatestRequestId;

    internal string ProbeOffsetState => string.Join(" ", new[]
    {
        $"page={_currentPage}",
        $"generation={_pageGeneration}",
        $"latest={_offsetLatestRequestId}",
        $"sequence={_offsetRequestSequence}",
        $"pending={( _offsetPendingRequest is { } pending ? pending.RequestId.ToString() : "none")}",
        $"running={_offsetPumpRunning}",
        $"search={_offsetSearch}",
        $"offsetPage={_offsetPage}",
        $"entries={( _serviceEvents.GetValueOrDefault("trackOffsetEntries") is JsonObject entries ? Text(entries["entries"]?[0]?["title"]) : "none")}"
    });

    internal Task<bool> ProbeQueueOffsetsAsync(string search, int page)
    {
        _offsetSearch = search;
        _offsetPage = page;
        return QueueOffsetQuery(_pageGeneration, activate: false);
    }

    internal void ProbeSetOffsetState(string search, int page)
    {
        _offsetSearch = search;
        _offsetPage = page;
    }

    internal async Task ProbeLoadOffsetsAsync(string search, int page)
    {
        if (!await ProbeQueueOffsetsAsync(search, page))
            throw new InvalidOperationException("The probe offset query was superseded before it could apply.");
    }
    private void RenderDiagnostics()
    {
        var section = Section("歌词匹配", "查找当前歌曲的歌词候选，比较标题、歌手、时长和匹配分，再决定是否应用。");
        section.Children.Add(ActionButton("查找当前歌曲", () => ServiceCommandAsync("runLyricDiagnostics")));
        if (_serviceEvents.GetValueOrDefault("lyricDiagnosticsState") is not JsonObject state) return;
        if (state["message"] is { } message) section.Children.Add(Copy(Text(message)));
        if (state["apply"] is JsonObject applied) section.Children.Add(Copy(Text(applied["message"])));
        if (state["report"] is not JsonObject report) return;
        if (report["error"] is { } error) section.Children.Add(Copy(Text(error)));
        if (report["providers"] is JsonArray providers) foreach (var provider in providers.OfType<JsonObject>()) {
            var content = new StackPanel { Spacing = 8 }; var providerId = Text(provider["providerId"]);
            if (provider["candidates"] is JsonArray candidates) foreach (var candidate in candidates.OfType<JsonObject>()) {
                content.Children.Add(new TextBlock { Text = Text(candidate["title"]) + " — " + string.Join(" / ", (candidate["artists"] as JsonArray)?.Select(node => Text(node)) ?? []), TextWrapping = TextWrapping.Wrap });
                content.Children.Add(Copy($"匹配分 {Number(candidate["score"]):0}；时长 {Number(candidate["durationSeconds"]):0} 秒；{Text(candidate["album"])}"));
                if (candidate["rejectionReasons"] is JsonArray reasons && reasons.Count > 0) content.Children.Add(Copy(string.Join("；", reasons.Select(node => Text(node)))));
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                foreach (var (label, mode) in new[] { ("应用本次", "current"), ("应用并记住", "remember") }) {
                    var apply = ActionButton(label, () => ServiceCommandAsync("applyLyricDiagnosticCandidate", new JsonObject { ["providerId"] = providerId, ["candidateId"] = Text(candidate["candidateId"]), ["mode"] = mode })); apply.IsEnabled = candidate["isAdmitted"]?.ToString() == "true"; actions.Children.Add(apply);
                }
                content.Children.Add(actions);
            }
            section.Children.Add(new Expander { Header = ProviderLabel(providerId) + " · " + Text(provider["detail"]), Content = content, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
    }
    private void RenderMaintenance()
    {
        var media = Section("媒体会话诊断", "查看当前媒体标题、来源与 Windows 提供的控制能力。");
        media.Children.Add(ActionButton("刷新媒体状态", async () => { _serviceEvents["mediaSnapshot"] = await RequestAsync("getState"); RenderPage(); }));
        if (_serviceEvents.GetValueOrDefault("mediaSnapshot") is JsonObject snapshot)
        {
            foreach (var (key, label) in new[] { ("title", "歌曲"), ("artist", "歌手"), ("source", "来源"), ("positionSeconds", "播放位置（秒）"), ("durationSeconds", "时长（秒）") })
                media.Children.Add(Copy(label + "：" + Text(snapshot[key], "—")));
            media.Children.Add(Copy(snapshot["isPlaying"]?.ToString() == "true" ? "正在播放" : "已暂停或停止"));
        }
        var section = Section("诊断与维护", "清理歌词缓存不会删除已保存的单曲偏移。");
        section.Children.Add(ActionButton("清理歌词缓存", () => ConfirmCommandAsync("清理歌词缓存？", "已缓存歌词将在下次播放时重新获取。", "clearCache")));
        section.Children.Add(ActionButton("清除全部单曲偏移", () => ConfirmCommandAsync("清除全部单曲偏移？", "这个操作会移除所有歌曲的单独同步调整。", "clearTrackOffsets")));
        section.Children.Add(ActionButton("重置歌词设置", () => ConfirmCommandAsync("重置歌词设置？", "播放器和歌词效果会恢复默认值；任务栏监测设置不受影响。", "resetDefaults")));
    }
    private async Task ConfirmCommandAsync(string title, string message, string action)
    {
        var dialog = new ContentDialog { XamlRoot = _root.XamlRoot, RequestedTheme = _root.RequestedTheme, Title = title, Content = message, PrimaryButtonText = "继续", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) await ServiceCommandAsync(action);
    }
    private void RenderAbout()
    {
        var section = Section("TaskBarWidgets", "任务栏监测、歌词与媒体音频的统一 Windows 应用。");
        section.Children.Add(Copy("版本 " + _media.Text("appVersion", "0.1.0")));
        section.Children.Add(new HyperlinkButton { Content = "项目主页", NavigateUri = new Uri("https://github.com/NoctisWang528/TaskBarWidget") });
        section.Children.Add(Copy("基于 TrafficMonitor、TaskbarLyrics 与 AF-Media-Bar。包含 Battery、PowerMon、WeatherPro 的集成实现。上游许可证与第三方署名见随程序分发的 THIRD-PARTY-NOTICES.md。"));
        RenderUpdateSettings();
    }
    private async Task ServiceCommandAsync(string action, JsonNode? value = null)
    {
        await ServiceCommandBatchAsync((action, value));
    }

    private async Task ServiceCommandBatchAsync(params (string Action, JsonNode? Value)[] commands)
    {
        // A full command response must not race an automatic save/readback.
        if (!_settingsSyncTask.IsCompleted) await _settingsSyncTask;
        if (_busy || _aiUsageMutating) throw new InvalidOperationException("设置正在同步，请稍后重试。");
        _busy = true; UpdateSaveStatus();
        try
        {
            var snapshot = _media.Capture();
            foreach (var (action, value) in commands)
                ApplyServiceResponse(await RequestAsync("settingsCommand", new { action, value }), snapshot);
            ApplyTheme();
            if (_currentPage == "trackOffsets") RefreshOffsetsContent();
            else if (_currentPage == "lyricDiagnostics") RenderPage();
            else RefreshSettingControls();
        }
        finally
        {
            _busy = false; UpdateSaveStatus();
            if (_native.Pending.Count + _media.Pending.Count > 0) QueueSettingsSync();
        }
    }

    private void ApplyServiceResponse(JsonObject response, SettingsDraft.SaveSnapshot snapshot)
    {
        if (response["settings"] is JsonObject settings) _media.Readback(MediaValues(settings), snapshot, preservePending: true);
        if (response["events"] is JsonArray events) foreach (var item in events.OfType<JsonObject>()) {
            var type = Text(item["type"]); _serviceEvents[type] = item["payload"]?.DeepClone();
            if (item["payload"] is JsonObject payload && (Text(payload["status"]) == "error" || payload["isSaved"]?.ToString() == "false")) ShowError(Text(payload["message"], "操作未完成，请重试。"));
        }
    }
}
