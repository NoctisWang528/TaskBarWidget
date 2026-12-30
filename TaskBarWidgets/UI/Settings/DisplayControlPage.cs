using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TaskBarWidgets.Contracts;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private JsonObject? _displayState;
    private int _displayPageGeneration;

    private void LeaveDisplayControlPage()
    {
        _displayPageGeneration++;
        _displayState = null;
    }

    private void RenderDisplayControl()
    {
        _displayPageGeneration++;
        _displayState = null;
        _page.Children.Add(Copy("正在读取显示器控制…"));
        _ = SendDisplayAsync(new { action = "getState" });
    }

    private async Task<JsonObject?> SendDisplayAsync(object payload)
    {
        var generation = _displayPageGeneration;
        try
        {
            var state = await RequestAsync("displayCommand", payload);
            if (generation != _displayPageGeneration || _currentPage != "quickCardsDisplay" || _closed) return state;
            if (Number(state["revision"], -1) < Number(_displayState?["revision"], -1)) return null;
            _displayState = state;
            var offset = _pageScroll?.VerticalOffset ?? 0;
            _page.Children.Clear();
            BuildDisplayControlPage(state);
            _pageScroll?.ChangeView(null, offset, null, true);
            return state;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed && generation == _displayPageGeneration) ShowError(error.Message);
            return null;
        }
    }

    private async Task<bool> ConfirmDisplayDialogAsync(string title, string message, string confirmText)
    {
        if (_root.XamlRoot is null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot,
            RequestedTheme = _root.RequestedTheme,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirmText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void BuildDisplayControlPage(JsonObject state)
    {
        var options = state["options"] as JsonObject ?? new JsonObject();
        var monitors = (state["monitors"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var profiles = (state["profiles"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var mappings = (state["customVcpMappings"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var refreshing = state["refreshing"]?.GetValue<bool>() == true;
        var status = Text(state["status"]);
        var crashBlocked = (options["crashBlockedEdids"] as JsonArray)?.Select(item => Text(item))
            .Where(item => item.Length > 0).ToList() ?? [];
        var hiddenCount = monitors.Count(monitor => Bool(monitor["isHidden"]));

        // Section attaches its own container to the page and returns the nested content panel.
        var overview = Section("显示器控制",
            "通过 DDC/CI 或 WMI 调节外接与内置显示器。显示器控制依赖硬件固件，部分型号可能无法响应某些设置。");
        var statusRow = new Grid { ColumnSpacing = 12 };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var statusText = Copy(refreshing ? "正在扫描显示器…" :
            status.Length > 0 ? status :
            monitors.Count == 0 ? "未发现支持 DDC/CI 的显示器。" :
            $"已发现 {monitors.Count} 台显示器" + (hiddenCount > 0 ? $"（{hiddenCount} 台已隐藏）" : "") + "。");
        statusText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(statusText, "display-control-status");
        statusRow.Children.Add(statusText);
        var scan = new Button { Content = "重新扫描", MinHeight = 32 };
        AutomationProperties.SetAutomationId(scan, "display-control-refresh");
        scan.Click += async (_, _) => await SendDisplayAsync(new { action = "refresh" });
        Grid.SetColumn(scan, 1);
        statusRow.Children.Add(scan);
        var identify = new Button { Content = "识别显示器", MinHeight = 32 };
        AutomationProperties.SetAutomationId(identify, "display-control-identify");
        identify.Click += async (_, _) => await SendDisplayAsync(new { action = "identify" });
        Grid.SetColumn(identify, 2);
        statusRow.Children.Add(identify);
        overview.Children.Add(statusRow);
        if (crashBlocked.Count > 0)
        {
            var warning = new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "已跳过上次探测异常的显示器",
                Message = $"上次 DDC/CI 能力探测异常中断（{string.Join("、", crashBlocked)}）。为避免再次触发问题，这些显示器已临时跳过。确认安全后可重新启用。",
            };
            var enable = new Button { Content = "重新启用" };
            enable.Click += async (_, _) => await SendDisplayAsync(new { action = "clearCrashBlocked" });
            warning.ActionButton = enable;
            overview.Children.Add(warning);
        }

        var general = Section("常规", "这些设置对所有显示器生效。");
        var generalFields = new List<FrameworkElement>();
        generalFields.Add(DisplayOptionToggle("restoreSettingsOnStartup", "启动时恢复显示器设置",
            "启动后把上次成功应用的亮度、对比度、音量、色温和刷新率恢复到可用的显示器。", Bool(options["restoreSettingsOnStartup"])));
        generalFields.Add(DisplayOptionToggle("showProfileSwitcher", "显示配置切换按钮",
            "在卡片标题栏显示配置方案切换按钮。", Bool(options["showProfileSwitcher"])));
        generalFields.Add(DisplayOptionToggle("showIdentifyMonitorsButton", "显示识别显示器按钮",
            "在卡片标题栏显示“识别”按钮，短暂在每个显示器上显示编号。", Bool(options["showIdentifyMonitorsButton"])));
        var maxCompatibility = SettingsToggle.Compact(Bool(options["maxCompatibilityMode"]), "最大兼容模式",
            "display-option-maxCompatibilityMode");
        BindDisplayToggle(maxCompatibility, value => new { action = "setOption", option = "maxCompatibilityMode", value },
            () => ConfirmDisplayDialogAsync("启用最大兼容模式",
                    "此模式会直接读取能力列表中缺少的 VCP 功能，可能导致屏幕短暂黑屏、输入源被意外切换或显示器暂时停止响应 DDC/CI。\n\n仅在显示器或功能识别不完整时启用。启用后会重新扫描显示器。",
                    "启用"));
        generalFields.Add(SettingsToggle.WithLabel("最大兼容模式",
            "直接探测能力列表中缺少的 VCP 功能。可能导致屏幕短暂黑屏或输入源变化。", maxCompatibility));
        generalFields.Add(new NumberBox
        {
            Header = "显示器刷新延迟（秒）",
            Value = Number(options["monitorRefreshDelaySeconds"], 5),
            Minimum = 0,
            Maximum = 60,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            MinHeight = 32,
        });
        var delayBox = (NumberBox)generalFields[^1];
        AutomationProperties.SetName(delayBox, "显示器刷新延迟（秒）");
        AutomationProperties.SetAutomationId(delayBox, "display-option-monitorRefreshDelaySeconds");
        delayBox.ValueChanged += async (_, args) =>
        {
            if (!double.IsFinite(args.NewValue)) return;
            var value = (int)Math.Round(args.NewValue);
            var saved = (int)Number((_displayState?["options"] as JsonObject)?["monitorRefreshDelaySeconds"], 5);
            if (value == saved) return;
            await SendDisplayAsync(new { action = "setOption", option = "monitorRefreshDelaySeconds", value });
        };
        if (Bool(state["linkedAvailable"]))
        {
            var linked = SettingsToggle.Compact(Bool(options["linkedLevelsActive"]), "联动亮度", "display-option-linkedLevelsActive");
            BindDisplayToggle(linked, value => new { action = "setOption", option = "linkedLevelsActive", value });
            var linkedDescription = $"当前已联动 {Number(state["linkedCount"], 0)} 台" +
                (Number(state["excludedCount"], 0) > 0 ? $"，已排除 {Number(state["excludedCount"], 0)} 台" : "") +
                "。联动后卡片显示一个“所有显示器”亮度滑块，可在“单独显示器”中排除个别显示器。";
            generalFields.Add(SettingsToggle.WithLabel("联动亮度", linkedDescription, linked));
        }
        else
        {
            generalFields.Add(Copy("至少两台支持亮度的显示器可用时，才能开启联动亮度。"));
        }
        general.Children.Add(ResponsiveFields(generalFields));

        var monitorSection = Section("显示器", "选择每台显示器在卡片中显示的控制项。输入源、色温和电源状态默认关闭，启用前需要确认。");
        if (monitors.Count == 0)
            monitorSection.Children.Add(Copy("尚未发现可控制的显示器。点击“重新扫描”重试；外接显示器请确认已开启 DDC/CI。"));
        foreach (var monitor in monitors) monitorSection.Children.Add(BuildDisplayMonitorCard(monitor));

        var profileSection = Section("配置方案", "保存亮度、对比度、音量和色温的组合，可在卡片标题栏的“配置”按钮中一键应用。");
        var profileList = new StackPanel { Spacing = 8 };
        if (profiles.Count == 0) profileList.Children.Add(Copy("还没有配置方案。"));
        for (var index = 0; index < profiles.Count; ++index)
        {
            var profile = profiles[index];
            var profileId = (int)Number(profile["id"], 0);
            var row = new StackPanel { Spacing = 6, Padding = new Thickness(12, 10, 12, 10) };
            row.Children.Add(new TextBlock { Text = Text(profile["name"]), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(Copy(DescribeDisplayProfile(profile)));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var apply = new Button { Content = "应用", MinHeight = 30 };
            apply.Click += async (_, _) => await SendDisplayAsync(new { action = "applyProfile", profileId });
            buttons.Children.Add(apply);
            var edit = new Button { Content = "编辑", MinHeight = 30 };
            edit.Click += async (_, _) => await GuardAsync(() => ShowDisplayProfileEditorAsync(profile));
            buttons.Children.Add(edit);
            var up = new Button { Content = "上移", MinHeight = 30, IsEnabled = index > 0 };
            up.Click += async (_, _) => await SendDisplayAsync(new { action = "moveProfile", id = profileId, direction = -1 });
            buttons.Children.Add(up);
            var down = new Button { Content = "下移", MinHeight = 30, IsEnabled = index + 1 < profiles.Count };
            down.Click += async (_, _) => await SendDisplayAsync(new { action = "moveProfile", id = profileId, direction = 1 });
            buttons.Children.Add(down);
            var delete = new Button { Content = "删除", MinHeight = 30 };
            delete.Click += async (_, _) => await GuardAsync(async () =>
            {
                if (!await ConfirmDisplayDialogAsync("删除配置方案", $"确定删除“{Text(profile["name"])}”吗？", "删除")) return;
                await SendDisplayAsync(new { action = "deleteProfile", profileId });
            });
            buttons.Children.Add(delete);
            row.Children.Add(buttons);
            profileList.Children.Add(UiThemeStyles.Apply(new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
            }, "SettingsSourceSurface"));
        }
        var addProfile = new Button { Content = "新建配置", MinHeight = 32 };
        AutomationProperties.SetAutomationId(addProfile, "display-profile-add");
        addProfile.Click += async (_, _) => await GuardAsync(() => ShowDisplayProfileEditorAsync(null));
        profileList.Children.Add(addProfile);
        profileSection.Children.Add(profileList);

        var mappingSection = Section("自定义 VCP 名称", "为色温预设或输入源的值设置更易识别的名称，可只对某台显示器生效。卡片和菜单会立即使用新名称。");
        var mappingList = new StackPanel { Spacing = 8 };
        if (mappings.Count == 0) mappingList.Children.Add(Copy("还没有自定义名称映射。"));
        for (var index = 0; index < mappings.Count; ++index)
        {
            var mappingIndex = index;
            var mapping = mappings[mappingIndex];
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var summary = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var code = (int)Number(mapping["vcpCode"], 0);
            var value = (int)Number(mapping["value"], 0);
            summary.Children.Add(new TextBlock
            {
                Text = $"VCP 0x{code:X2} · 0x{value:X2} → {Text(mapping["customName"])}",
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
            });
            var scope = Bool(mapping["applyToAll"]) ? "所有显示器" :
                "显示器：" + (Text(mapping["targetMonitorName"]) is { Length: > 0 } targetName ? targetName : Text(mapping["targetMonitorId"]));
            summary.Children.Add(Copy(scope));
            row.Children.Add(summary);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var edit = new Button { Content = "编辑", MinHeight = 30 };
            edit.Click += async (_, _) => await GuardAsync(() => ShowDisplayMappingEditorAsync(mappingIndex, mapping));
            actions.Children.Add(edit);
            var remove = new Button { Content = "删除", MinHeight = 30 };
            remove.Click += async (_, _) => await SendDisplayAsync(new { action = "deleteVcpMapping", index = mappingIndex });
            actions.Children.Add(remove);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            mappingList.Children.Add(UiThemeStyles.Apply(new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
            }, "SettingsSourceSurface"));
        }
        var addMapping = new Button { Content = "添加映射", MinHeight = 32 };
        AutomationProperties.SetAutomationId(addMapping, "display-vcp-mapping-add");
        addMapping.Click += async (_, _) => await GuardAsync(() => ShowDisplayMappingEditorAsync(-1, null));
        mappingList.Children.Add(addMapping);
        mappingSection.Children.Add(mappingList);

        _page.Children.Add(Copy("提示：DDC/CI 写入失败时卡片会显示错误信息；输入源、色温和电源状态可能让显示器黑屏或暂时无法软件唤醒。"));
    }

    private void BindDisplayToggle(ToggleSwitch toggle, Func<bool, object> command, Func<Task<bool>>? confirm = null)
    {
        var state = _displayState;
        var generation = _displayPageGeneration;
        var pending = false;
        toggle.Toggled += async (_, _) =>
        {
            if (pending || _closed || state != _displayState) return;
            pending = true;
            var value = toggle.IsOn;
            await GuardAsync(async () =>
            {
                toggle.IsEnabled = false;
                try
                {
                    if (value && confirm is not null && !await confirm()) return;
                    // An earlier save can replace all controls while this confirmation is open.
                    if (!_closed && generation == _displayPageGeneration) await SendDisplayAsync(command(value));
                }
                finally
                {
                    // Successful saves replace the page. On cancellation or failure restore
                    // this control without sending a second command or rebuilding the page.
                    if (!_closed && state == _displayState)
                    {
                        toggle.IsOn = !value;
                        toggle.IsEnabled = true;
                    }
                    pending = false;
                }
            });
        };
    }

    private FrameworkElement DisplayOptionToggle(string option, string label, string description, bool isOn)
    {
        var toggle = SettingsToggle.Compact(isOn, label, "display-option-" + option);
        BindDisplayToggle(toggle, value => new { action = "setOption", option, value });
        return SettingsToggle.WithLabel(label, description, toggle);
    }

    private FrameworkElement BuildDisplayMonitorCard(JsonObject monitor)
    {
        var monitorId = Text(monitor["id"]);
        var number = (int)Number(monitor["number"], 0);
        var name = Text(monitor["name"]);
        var card = new StackPanel { Spacing = 8 };
        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = $"显示器 {number}" + (name.Length > 0 ? " · " + name : ""),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(title);
        var route = Text(monitor["communicationMethod"]);
        if (route.Length == 0) route = "DDC/CI";
        var routeTag = Copy(route, 12);
        routeTag.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(routeTag, 1);
        titleRow.Children.Add(routeTag);
        card.Children.Add(titleRow);
        card.Children.Add(Copy(DescribeDisplayMonitor(monitor)));

        var fields = new List<FrameworkElement>();
        fields.Add(BuildMonitorToggle(monitor, "isHidden", "在卡片中隐藏", "隐藏后卡片不再显示这台显示器，设置保留。", Bool(monitor["isHidden"]), supported: true));
        fields.Add(BuildMonitorToggle(monitor, "enableContrast", "对比度", null, Bool(monitor["enableContrast"]), Bool(monitor["supportsContrast"])));
        fields.Add(BuildMonitorToggle(monitor, "enableVolume", "音量", null, Bool(monitor["enableVolume"]), Bool(monitor["supportsVolume"])));
        fields.Add(BuildMonitorToggle(monitor, "enableInputSource", "输入源",
            "切换输入源可能使屏幕黑屏，直到所选接口有信号；切换后可能需要用显示器实体按键恢复。",
            Bool(monitor["enableInputSource"]), Bool(monitor["supportsInputSource"]),
            "启用输入源控制", "输入源切换会通过 DDC/CI 让显示器切换到其他接口。\n\n如果所选接口没有信号，屏幕会黑屏；部分显示器切换后可能暂时无法通过软件切回，需要用实体按键操作。", "启用"));
        fields.Add(BuildMonitorToggle(monitor, "enableRotation", "旋转",
            "通过 Windows 显示设置旋转屏幕。", Bool(monitor["enableRotation"]), Bool(monitor["supportsRotation"])));
        fields.Add(BuildMonitorToggle(monitor, "enableRefreshRate", "刷新率",
            "在卡片中切换当前分辨率下的可用刷新率。",
            Bool(monitor["enableRefreshRate"]), Bool(monitor["supportsRefreshRate"])));
        fields.Add(BuildMonitorToggle(monitor, "enableColorTemperature", "色温",
            "通过 DDC/CI 选择色温预设；部分显示器写入后无法通过软件恢复默认。",
            Bool(monitor["enableColorTemperature"]), Bool(monitor["supportsColorTemperature"]),
            "启用色温控制", "调整色温会通过 DDC/CI 写入显示器预设，部分显示器可能显示异常颜色，且关闭本应用后仍保留设置，严重时需要恢复出厂设置。", "启用"));
        fields.Add(BuildMonitorToggle(monitor, "enablePowerState", "电源状态",
            "可让显示器进入待机、挂起或关闭；部分显示器无法通过软件唤醒。",
            Bool(monitor["enablePowerState"]), Bool(monitor["supportsPowerState"]),
            "启用电源状态控制", "电源状态控制会通过 DDC/CI 让显示器进入待机、挂起或关闭。\n\n部分显示器进入关闭状态后无法通过软件唤醒，需要按实体电源键或重新插拔线缆。", "启用"));
        card.Children.Add(ResponsiveFields(fields));

        var capabilities = monitor["capabilities"] as JsonObject;
        var codes = (capabilities?["codes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var raw = Text(capabilities?["raw"]);
        if (codes.Count > 0 || raw.Length > 0)
        {
            var expander = new Expander
            {
                Header = $"VCP 能力（{codes.Count} 项）",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsExpanded = false,
            };
            var content = new StackPanel { Spacing = 6 };
            var meta = new List<string>();
            if (Text(capabilities?["model"]) is { Length: > 0 } model) meta.Add("型号 " + model);
            if (Text(capabilities?["type"]) is { Length: > 0 } type) meta.Add("类型 " + type);
            if (Text(capabilities?["mccsVersion"]) is { Length: > 0 } version) meta.Add("MCCS " + version);
            if (Text(capabilities?["protocol"]) is { Length: > 0 } protocol) meta.Add("协议 " + protocol);
            if (meta.Count > 0) content.Children.Add(Copy(string.Join(" · ", meta)));
            foreach (var code in codes)
            {
                var codeTitle = Text(code["title"]);
                string detail;
                if (Bool(code["continuous"])) detail = "连续范围";
                else
                {
                    var values = (code["values"] as JsonArray)?.OfType<JsonObject>()
                        .Select(value => $"{Text(value["value"])} {Text(value["name"])}").ToList() ?? [];
                    detail = values.Count > 0 ? string.Join("、", values) : "显示器未提供可选值";
                }
                content.Children.Add(Copy(codeTitle + " — " + detail));
            }
            if (raw.Length > 0)
            {
                content.Children.Add(Copy("原始能力字符串"));
                content.Children.Add(new TextBlock
                {
                    Text = raw,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                });
            }
            expander.Content = content;
            card.Children.Add(expander);
        }

        return UiThemeStyles.Apply(new Border
        {
            Child = card,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 14),
        }, "SettingsSourceSurface");
    }

    private FrameworkElement BuildMonitorToggle(JsonObject monitor, string option, string label, string? description,
        bool isOn, bool supported, string? dangerTitle = null, string? dangerMessage = null, string? dangerConfirm = null)
    {
        if (!supported) return new Grid { Visibility = Visibility.Collapsed };
        var monitorId = Text(monitor["id"]);
        var unavailable = option switch
        {
            "enableRefreshRate" when Bool(monitor["sharesDisplaySource"]) => "复制显示时无法单独修改刷新率。",
            "enableRefreshRate" when !Bool(monitor["isDisplaySourceVerified"]) => "显示连接信息不完整，请重新扫描。",
            "enableInputSource" when !Bool(monitor["canSelectInputSource"]) => "显示器未提供可选输入源。",
            "enableColorTemperature" when !Bool(monitor["canSelectColorTemperature"]) => "显示器未提供可选色温预设。",
            "enablePowerState" when !Bool(monitor["canSelectPowerState"]) => "显示器未提供可选电源状态。",
            _ => null
        };
        var toggle = SettingsToggle.Compact(isOn, label, "display-" + option + "-" + monitorId);
        if (unavailable is not null)
        {
            toggle.IsEnabled = false;
            return SettingsToggle.WithLabel(label, unavailable, toggle);
        }
        BindDisplayToggle(toggle, value => new { action = "setMonitorOption", monitorId, option, value },
            dangerMessage is null ? null : () => ConfirmDisplayDialogAsync(dangerTitle ?? ("启用" + label),
                dangerMessage, dangerConfirm ?? "启用"));
        return SettingsToggle.WithLabel(label, description, toggle);
    }

    private static string DescribeDisplayMonitor(JsonObject monitor)
    {
        var parts = new List<string>();
        if (Bool(monitor["supportsBrightness"]))
            parts.Add("亮度 " + (Bool(monitor["hasBrightness"]) ? Number(monitor["brightness"], 0) + "%" : "—"));
        if (Bool(monitor["supportsContrast"]))
            parts.Add("对比度 " + (Bool(monitor["hasContrast"]) ? Number(monitor["contrast"], 0) + "%" : "—"));
        if (Bool(monitor["supportsVolume"]))
            parts.Add("音量 " + (Bool(monitor["hasVolume"]) ? Number(monitor["volume"], 0) + "%" : "—"));
        if (Bool(monitor["supportsInputSource"]))
            parts.Add("输入源 " + Text(monitor["inputSourceLabel"], "—"));
        if (Bool(monitor["supportsColorTemperature"]))
            parts.Add("色温 " + Text(monitor["colorTemperatureLabel"], "—"));
        if (Bool(monitor["supportsRotation"]))
            parts.Add("旋转 " + Text(monitor["orientationLabel"], "—"));
        if (Bool(monitor["supportsRefreshRate"]) && Number(monitor["refreshRate"], -1) > 0)
            parts.Add("刷新率 " + Number(monitor["refreshRate"], 0) + " Hz");
        if (Bool(monitor["supportsPowerState"]))
            parts.Add("电源 " + Text(monitor["powerStateLabel"], "—"));
        return parts.Count == 0 ? "没有可用的控制项。" : string.Join(" · ", parts);
    }

    private static string DescribeDisplayProfile(JsonObject profile)
    {
        var settings = (profile["monitorSettings"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var parts = new List<string>();
        foreach (var setting in settings)
        {
            var values = new List<string>();
            if (setting["brightness"] is not null) values.Add("亮度 " + Number(setting["brightness"], 0) + "%");
            if (setting["contrast"] is not null) values.Add("对比度 " + Number(setting["contrast"], 0) + "%");
            if (setting["volume"] is not null) values.Add("音量 " + Number(setting["volume"], 0) + "%");
            if (setting["colorTemperature"] is not null) values.Add("色温 0x" + ((int)Number(setting["colorTemperature"], 0)).ToString("X2"));
            if (values.Count == 0) continue;
            parts.Add($"{Text(setting["monitorName"], Text(setting["monitorId"]))}：{string.Join("、", values)}");
        }
        return parts.Count == 0 ? "未保存任何设置。" : string.Join("；", parts);
    }

    private sealed record DisplayProfileEditor(string MonitorId, Func<int?> Brightness, Func<int?> Contrast,
        Func<int?> Volume, Func<int?> ColorTemperature);

    private async Task ShowDisplayProfileEditorAsync(JsonObject? profile)
    {
        if (_displayState is null) return;
        var generation = _displayPageGeneration;
        var monitors = (_displayState["monitors"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var existing = (profile?["monitorSettings"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var panel = new StackPanel { Spacing = 12 };
        var nameBox = new TextBox
        {
            Header = "配置名称",
            Text = profile is null ? "" : Text(profile["name"]),
            PlaceholderText = "例如：工作、游戏、夜间",
        };
        panel.Children.Add(nameBox);
        var rows = new List<JsonObject>(monitors);
        foreach (var saved in existing)
        {
            var id = Text(saved["monitorId"]);
            if (id.Length == 0 || rows.Any(monitor => Text(monitor["id"]) == id)) continue;
            rows.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = Text(saved["monitorName"], "已断开的显示器"),
                ["number"] = 0,
                ["isDisconnected"] = true,
            });
        }
        if (rows.Count == 0) panel.Children.Add(Copy("尚未发现显示器，无法创建配置方案。"));
        var editors = new List<DisplayProfileEditor>();
        foreach (var monitor in rows)
        {
            var monitorId = Text(monitor["id"]);
            var saved = existing.FirstOrDefault(item => Text(item["monitorId"]) == monitorId);
            var block = new StackPanel { Spacing = 6 };
            block.Children.Add(new TextBlock
            {
                Text = $"显示器 {Number(monitor["number"], 0)} · {Text(monitor["name"], monitorId)}" +
                    (Bool(monitor["isDisconnected"]) ? "（未连接）" : ""),
                FontSize = 14,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            var brightness = BuildProfilePercentField("亮度", saved?["brightness"] is not null, saved?["brightness"], out var brightnessRead);
            var contrast = BuildProfilePercentField("对比度", saved?["contrast"] is not null, saved?["contrast"], out var contrastRead);
            var volume = BuildProfilePercentField("音量", saved?["volume"] is not null, saved?["volume"], out var volumeRead);
            block.Children.Add(brightness);
            block.Children.Add(contrast);
            block.Children.Add(volume);
            var color = BuildProfileColorField(monitor, saved?["colorTemperature"] is not null, saved?["colorTemperature"], out var colorRead);
            block.Children.Add(color);
            editors.Add(new DisplayProfileEditor(monitorId, brightnessRead, contrastRead, volumeRead, colorRead));
            panel.Children.Add(UiThemeStyles.Apply(new Border
            {
                Child = block,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 12),
            }, "SettingsSourceSurface"));
        }
        if (_root.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot,
            RequestedTheme = _root.RequestedTheme,
            Title = profile is null ? "新建配置" : "编辑配置",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || generation != _displayPageGeneration) return;
        var name = nameBox.Text.Trim();
        if (name.Length == 0) { ShowError("配置名称不能为空。"); return; }
        var monitorSettings = new List<object>();
        foreach (var editor in editors)
        {
            var brightnessValue = editor.Brightness();
            var contrastValue = editor.Contrast();
            var volumeValue = editor.Volume();
            var colorValue = editor.ColorTemperature();
            if (colorValue is < 0) { ShowError("请输入有效的十六进制色温值。"); return; }
            if (brightnessValue is null && contrastValue is null && volumeValue is null && colorValue is null) continue;
            monitorSettings.Add(new
            {
                monitorId = editor.MonitorId,
                brightness = brightnessValue,
                contrast = contrastValue,
                volume = volumeValue,
                colorTemperature = colorValue,
            });
        }
        if (monitorSettings.Count == 0) { ShowError("请至少为一个显示器勾选一项设置。"); return; }
        await SendDisplayAsync(new
        {
            action = "saveProfile",
            id = profile is null ? 0 : (int)Number(profile["id"], 0),
            name,
            monitorSettings,
        });
    }

    private static FrameworkElement BuildProfilePercentField(string label, bool enabled, JsonNode? value,
        out Func<int?> read)
    {
        var check = new CheckBox { Content = label, IsChecked = enabled, MinWidth = 100 };
        var number = new NumberBox
        {
            Value = value is null ? 50 : Number(value, 50),
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            MinHeight = 32,
            Width = 130,
            IsEnabled = enabled,
        };
        check.Checked += (_, _) => number.IsEnabled = true;
        check.Unchecked += (_, _) => number.IsEnabled = false;
        read = () => check.IsChecked.GetValueOrDefault() && double.IsFinite(number.Value)
            ? (int)Math.Clamp(Math.Round(number.Value), 0, 100) : null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(check);
        row.Children.Add(number);
        return row;
    }

    private FrameworkElement BuildProfileColorField(JsonObject monitor, bool enabled, JsonNode? value,
        out Func<int?> read)
    {
        var check = new CheckBox { Content = "色温", IsChecked = enabled, MinWidth = 100 };
        var presets = FindColorPresets(Text(monitor["id"]));
        FrameworkElement editor;
        Func<int?> readValue;
        if (presets.Count > 0)
        {
            var combo = new ComboBox { MinHeight = 32, Width = 190, IsEnabled = enabled };
            foreach (var preset in presets)
                combo.Items.Add(new ComboBoxItem { Content = $"{preset.Label} (0x{preset.Value:X2})", Tag = preset.Value });
            var current = value is null ? -1 : (int)Number(value, -1);
            if (current >= 0 && !presets.Any(item => item.Value == current))
                combo.Items.Add(new ComboBoxItem { Content = $"已保存 0x{current:X2}（当前不可用）", Tag = current });
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (int)item.Tag == current)
                ?? combo.Items.OfType<ComboBoxItem>().FirstOrDefault();
            readValue = () => check.IsChecked.GetValueOrDefault() && combo.SelectedItem is ComboBoxItem selected
                ? (int)selected.Tag : null;
            check.Checked += (_, _) => combo.IsEnabled = true;
            check.Unchecked += (_, _) => combo.IsEnabled = false;
            editor = combo;
        }
        else
        {
            var box = new TextBox
            {
                Text = value is null ? "0x05" : "0x" + ((int)Number(value, 5)).ToString("X2"),
                PlaceholderText = "0xNN",
                Width = 120,
                MinHeight = 32,
                IsEnabled = enabled,
            };
            readValue = () =>
            {
                if (!check.IsChecked.GetValueOrDefault()) return null;
                return DisplayControlCatalog.IsHexValue(box.Text, out var parsed) ? parsed : -1;
            };
            check.Checked += (_, _) => box.IsEnabled = true;
            check.Unchecked += (_, _) => box.IsEnabled = false;
            editor = box;
        }
        read = readValue;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(check);
        row.Children.Add(editor);
        return row;
    }

    private List<(int Value, string Label)> FindColorPresets(string monitorId)
    {
        var result = new List<(int, string)>();
        var monitors = (_displayState?["monitors"] as JsonArray)?.OfType<JsonObject>() ?? [];
        var monitor = monitors.FirstOrDefault(item => Text(item["id"]) == monitorId);
        var codes = ((monitor?["capabilities"] as JsonObject)?["codes"] as JsonArray)?.OfType<JsonObject>() ?? [];
        var code = codes.FirstOrDefault(item => (int)Number(item["codeValue"], 0) == DisplayControlCatalog.VcpColorPreset);
        var values = (code?["values"] as JsonArray)?.OfType<JsonObject>() ?? [];
        foreach (var value in values)
            result.Add(((int)Number(value["valueNumber"], 0), Text(value["name"])));
        return result;
    }

    private async Task ShowDisplayMappingEditorAsync(int index, JsonObject? mapping)
    {
        if (_displayState is null) return;
        var generation = _displayPageGeneration;
        var monitors = (_displayState["monitors"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var panel = new StackPanel { Spacing = 10 };
        var codeBox = new ComboBox { Header = "VCP 代码", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 32 };
        codeBox.Items.Add(new ComboBoxItem { Content = "0x14 · 色温预设", Tag = (int)DisplayControlCatalog.VcpColorPreset });
        codeBox.Items.Add(new ComboBoxItem { Content = "0x60 · 输入源", Tag = (int)DisplayControlCatalog.VcpInputSource });
        var currentCode = mapping is null ? DisplayControlCatalog.VcpColorPreset : (int)Number(mapping["vcpCode"], DisplayControlCatalog.VcpColorPreset);
        codeBox.SelectedItem = codeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (int)item.Tag == currentCode)
            ?? codeBox.Items[0];
        panel.Children.Add(codeBox);
        var valueBox = new TextBox
        {
            Header = "VCP 值（十六进制）",
            Text = mapping is null ? "0x05" : "0x" + ((int)Number(mapping["value"], 0)).ToString("X2"),
            PlaceholderText = "例如 0x05、0x11",
        };
        panel.Children.Add(valueBox);
        var nameBox = new TextBox
        {
            Header = "显示名称",
            Text = mapping is null ? "" : Text(mapping["customName"]),
            PlaceholderText = "例如 夜间、HDMI 游戏机",
        };
        panel.Children.Add(nameBox);
        var scopeBox = new ComboBox { Header = "应用范围", HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 32 };
        scopeBox.Items.Add(new ComboBoxItem { Content = "所有显示器", Tag = "" });
        foreach (var monitor in monitors)
        {
            scopeBox.Items.Add(new ComboBoxItem
            {
                Content = $"显示器 {Number(monitor["number"], 0)} · {Text(monitor["name"])}",
                Tag = Text(monitor["id"]),
            });
        }
        var currentScope = mapping is null || Bool(mapping["applyToAll"]) ? "" : Text(mapping["targetMonitorId"]);
        var selectedScopeItem = scopeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
            string.Equals((string)item.Tag, currentScope, StringComparison.OrdinalIgnoreCase));
        if (selectedScopeItem is null)
        {
            selectedScopeItem = new ComboBoxItem
            {
                Content = Text(mapping?["targetMonitorName"], "显示器") + "（未连接）",
                Tag = currentScope,
            };
            scopeBox.Items.Add(selectedScopeItem);
        }
        scopeBox.SelectedItem = selectedScopeItem;
        panel.Children.Add(scopeBox);
        if (_root.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot,
            RequestedTheme = _root.RequestedTheme,
            Title = mapping is null ? "添加 VCP 名称映射" : "编辑 VCP 名称映射",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed || generation != _displayPageGeneration) return;
        if (!DisplayControlCatalog.IsHexValue(valueBox.Text, out var parsedValue) || parsedValue > 0xFFFF)
        {
            ShowError("请输入有效的十六进制 VCP 值，例如 0x05。");
            return;
        }
        var customName = nameBox.Text.Trim();
        if (customName.Length is 0 or > DisplayControlCatalog.MaximumCustomNameLength)
        {
            ShowError("名称长度需为 1–40 个字符。");
            return;
        }
        var code = codeBox.SelectedItem is ComboBoxItem selectedCode ? (int)selectedCode.Tag : DisplayControlCatalog.VcpColorPreset;
        var targetMonitorId = scopeBox.SelectedItem is ComboBoxItem selectedScope ? (string)selectedScope.Tag : "";
        await SendDisplayAsync(new
        {
            action = "saveVcpMapping",
            index,
            vcpCode = code,
            value = parsedValue,
            customName,
            applyToAll = targetMonitorId.Length == 0,
            targetMonitorId,
        });
    }

    private static bool Bool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var result) && result;
}
