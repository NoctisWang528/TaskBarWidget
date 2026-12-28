using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TaskBarWidgets.Contracts;
using TaskBarWidgets.UI.Settings;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    private static Button PeripheralMoreButton(string id, MenuFlyout menu)
    {
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Width = 36, Height = 36,
            Padding = new Thickness(0), Flyout = menu, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(more, "peripheral-more-" + id);
        ToolTipService.SetToolTip(more, "更多设备选项");
        return more;
    }

    private void UpdatePeripheralDeviceRow(PeripheralDeviceRow row, JsonObject device)
    {
        var id = Text(device["id"]);
        row.DetectedKind = Text(device["kind"], "unknown");
        var icon = PeripheralDraft.Icon(id) ?? row.DetectedKind;
        if (row.IconKind != icon)
        {
            row.Icon.Data = PeripheralIconGeometry(icon);
            row.IconKind = icon;
        }
        var type = PeripheralKinds.Label(row.DetectedKind);
        var name = Text(device["name"]).Trim();
        row.Name.Text = name.Length == 0 ? type : name;
        var unavailable = _peripheralSession is not { Disconnected: false, Revision: >= 0, ReadFailed: false };
        row.Details.Text = PeripheralDeviceDetails(device, row.Name.Text == type ? "" : type, unavailable);
        var readings = PeripheralBatteryText(device, unavailable);
        UpdatePeripheralReadings(row.Readings, readings);
        var disconnected = IsDisconnectedRecord(device);
        row.Merge.Text = disconnected ? "合并至…" : "合并旧记录…";
        row.Forget.Visibility = disconnected ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(row.More, row.Name.Text + "的更多设备选项");
        AutomationProperties.SetHelpText(row.More, row.Details.Text + "，" + SpokenPeripheralReading(string.Join("，", readings)));
        ToolTipService.SetToolTip(row.Name, row.Name.Text);
        ToolTipService.SetToolTip(row.Surface, PeripheralEvidence(device));
    }

    private void UpdatePeripheralHistory(PeripheralBatteryPage page)
    {
        if (_peripheralPage != page) return;
        var ids = page.Archived.Select(device => Text(device["id"])).ToHashSet(StringComparer.Ordinal);
        foreach (var id in page.HistoryRows.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            page.HistoryDevices.Children.Remove(page.HistoryRows[id].Surface);
            page.HistoryRows.Remove(id);
        }
        for (var index = 0; index < page.Archived.Length; index++)
        {
            var device = page.Archived[index];
            var id = Text(device["id"]);
            if (!page.HistoryRows.TryGetValue(id, out var row))
            {
                var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(10) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                AddCardRow(grid, BuildPeripheralLabels(out var icon, out var name, out var readings, out var details), 0);
                var menu = ThemeFlyout(new MenuFlyout());
                var more = PeripheralMoreButton(id, menu);
                AddCardRow(grid, more, 1);
                var surface = UiThemeStyles.Apply(new Border { Child = grid, BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6), ContextFlyout = menu }, "SettingsSourceSurface");
                AutomationProperties.SetAutomationId(surface, "peripheral-history-row-" + id);
                row = new PeripheralDeviceRow { Surface = surface, Icon = icon, Name = name, Readings = readings, Details = details, More = more };
                AddPeripheralManagementMenu(page, id, menu, row);
                page.HistoryRows.Add(id, row);
            }
            UpdatePeripheralDeviceRow(row, device);
            var children = page.HistoryDevices.Children;
            if (index < children.Count && ReferenceEquals(children[index], row.Surface)) continue;
            children.Remove(row.Surface);
            children.Insert(index, row.Surface);
        }
    }

    private static bool IsDisconnectedRecord(JsonObject device) => Text(device["state"]) == "disconnected";

    private static string? KnownPeripheralKind(JsonObject device) =>
        Text(device["kind"]) is "" or "unknown" ? null : Text(device["kind"]);

    private static bool CanMergePeripheral(JsonObject source, JsonObject target)
    {
        var from = KnownPeripheralKind(source);
        var to = KnownPeripheralKind(target);
        return IsDisconnectedRecord(source) && !IsDisconnectedRecord(target) && !IsPeripheralHistory(target) &&
            (from == to || from is null || to is null);
    }

    private void AddPeripheralManagementMenu(PeripheralBatteryPage page, string id, MenuFlyout menu, PeripheralDeviceRow row)
    {
        AutomationProperties.SetAutomationId(row.Merge, "peripheral-merge-" + id);
        AutomationProperties.SetAutomationId(row.Forget, "peripheral-forget-" + id);
        menu.Items.Add(row.Merge);
        menu.Items.Add(row.Forget);
        row.Merge.Click += async (_, _) => await GuardAsync(() => ShowPeripheralManagementAsync(page, id, row, forget: false));
        row.Forget.Click += async (_, _) => await GuardAsync(() => ShowPeripheralManagementAsync(page, id, row, forget: true));
    }

    private sealed record PeripheralChange(string[] Ids, string? TargetId);

    private static string PeripheralChoiceText(JsonObject device)
    {
        var name = Text(device["name"]).Trim();
        var kind = PeripheralKinds.Label(Text(device["kind"]));
        var id = Text(device["id"]);
        var details = PeripheralDeviceDetails(device, name.Length == 0 || name == kind ? "" : kind);
        return $"{(name.Length == 0 ? kind : name)} · {id[^Math.Min(id.Length, 6)..]}\n{details}";
    }

    private (ContentDialog Dialog, Func<PeripheralChange> Selection) PeripheralManagementDialog(
        PeripheralBatteryPage page, JsonObject device, bool forget)
    {
        var id = Text(device["id"]);
        var fromOld = IsDisconnectedRecord(device);
        var content = new StackPanel { Spacing = 10 };
        var dialog = new ContentDialog
        {
            XamlRoot = _root.XamlRoot, RequestedTheme = _root.RequestedTheme, Content = content,
            Title = forget ? "忘记此设备？" : fromOld ? "合并至当前设备" : "合并旧记录",
            PrimaryButtonText = forget ? "忘记" : "合并", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = forget
        };
        content.Children.Add(new TextBlock { Text = PeripheralChoiceText(device), TextWrapping = TextWrapping.Wrap });
        if (forget)
        {
            content.Children.Add(Copy("将永久清除此设备在应用内的历史记录和专属偏好，不影响 Windows 配对。重新连接后可以再次发现。已固定在任务栏或状态环的设备须先取消固定。", 14));
            return (dialog, () => new PeripheralChange([id], null));
        }

        var name = Text(device["name"]).Trim();
        bool SameName(JsonObject other) => name.Length != 0 &&
            name.Equals(Text(other["name"]).Trim(), StringComparison.OrdinalIgnoreCase);
        var candidates = PeripheralDevices(page.Snapshot)
            .Where(other => fromOld ? CanMergePeripheral(device, other) : CanMergePeripheral(other, device))
            .OrderByDescending(SameName);
        var choices = new StackPanel { Spacing = 4 };
        var options = new List<(ToggleButton Button, JsonObject Device)>();
        IEnumerable<JsonObject> Selected() => options.Where(option => option.Button.IsChecked == true).Select(option => option.Device);
        void SelectionChanged(object sender, RoutedEventArgs args)
        {
            var selection = Selected().ToArray();
            dialog.IsPrimaryButtonEnabled = selection.Length is > 0 and <= 256;
            if (fromOld) return;
            // An unknown target can accept any one known kind, but cannot
            // make incompatible source records eligible for a batch merge.
            var kind = selection.Select(KnownPeripheralKind).FirstOrDefault(value => value is not null);
            foreach (var (button, item) in options)
                button.IsEnabled = button.IsChecked == true || (selection.Length < 256 &&
                    (kind is null || KnownPeripheralKind(item) is not { } other || kind == other));
        }
        foreach (var candidate in candidates)
        {
            var label = (SameName(candidate) ? "同名推荐 · " : "") + PeripheralChoiceText(candidate);
            ToggleButton choice = fromOld ? new RadioButton() : new CheckBox();
            options.Add((choice, candidate));
            choice.IsChecked = false;
            choice.HorizontalAlignment = HorizontalAlignment.Stretch;
            choice.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            choice.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            AutomationProperties.SetName(choice, label);
            AutomationProperties.SetAutomationId(choice, "peripheral-merge-choice-" + Text(candidate["id"]));
            choice.Checked += SelectionChanged;
            choice.Unchecked += SelectionChanged;
            choices.Children.Add(choice);
        }
        if (choices.Children.Count == 0)
        {
            content.Children.Add(Copy(fromOld ? "没有类型匹配的当前设备。请连接设备后重试。" : "没有类型匹配的已断开记录。", 14));
            dialog.PrimaryButtonText = "";
            dialog.CloseButtonText = "关闭";
        }
        else
        {
            content.Children.Add(Copy(fromOld ? "选择要保留的当前设备。" : "选择要并入此设备的已断开记录，可多选。", 14));
            content.Children.Add(new ScrollViewer { Content = choices, MaxHeight = 240,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            content.Children.Add(Copy("同名设备可能不同，请核对连接方式和时间。合并将保留当前设备的 ID 和偏好，并将旧记录的绑定迁移到当前设备。此操作无法撤销。", 13));
        }
        return (dialog, () => fromOld ? new PeripheralChange([id], Text(Selected().Single()["id"]))
            : new PeripheralChange(Selected().Select(item => Text(item["id"])).ToArray(), id));
    }

    private bool _peripheralDialogOpen;

    private async Task ShowPeripheralManagementAsync(PeripheralBatteryPage page, string id, PeripheralDeviceRow row, bool forget)
    {
        if (_peripheralDialogOpen || !CanEditPeripheral(page) || _peripheralSession is not { } session ||
            !row.Merge.IsEnabled || (row != page.Rows.GetValueOrDefault(id) && row != page.HistoryRows.GetValueOrDefault(id))) return;
        var device = PeripheralDevices(page.Snapshot).FirstOrDefault(item => Text(item["id"]) == id);
        if (device is null || (forget && !IsDisconnectedRecord(device))) return;
        var generation = session.Generation;
        var connection = Volatile.Read(ref _peripheralConnectionVersion);
        var (dialog, selection) = PeripheralManagementDialog(page, device, forget);
        // Keep the dialog modal while saving. No other per-device draft can be
        // created against the old IDs between the save and the management reply.
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                ((StackPanel)dialog.Content).IsHitTestVisible = false;
                if (page == _peripheralPage && PeripheralRequestCurrent(session, generation, connection))
                    await GuardAsync(() => ManagePeripheralDeviceAsync(page, selection()));
            }
            finally { deferral.Complete(); }
        };
        _peripheralDialogOpen = true;
        try { await dialog.ShowAsync(); }
        finally { _peripheralDialogOpen = false; }
    }

    private bool ValidPeripheralChange(PeripheralBatteryPage page, PeripheralChange change)
    {
        var devices = PeripheralDevices(page.Snapshot).ToDictionary(device => Text(device["id"]), StringComparer.Ordinal);
        return change.Ids.Length > 0 && change.Ids.All(id => devices.TryGetValue(id, out var source) &&
            (change.TargetId is null ? IsDisconnectedRecord(source) :
                devices.TryGetValue(change.TargetId, out var target) && CanMergePeripheral(source, target)));
    }

    private static (JsonObject Snapshot, JsonObject Preferences, long Revision) ReadPeripheralChangeReply(
        JsonObject reply, PeripheralChange change, long previousRevision)
    {
        static string ReadId(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var id) && SettingsDraft.ValidPeripheralId(id)
                ? id : throw new InvalidDataException();

        static HashSet<string> ReadIds(IEnumerable<JsonNode?> nodes)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes)
                if (!ids.Add(ReadId(node))) throw new InvalidDataException();
            return ids;
        }

        // Validate the raw identities before Readback or SetPeripheralAliases can
        // collapse a leftover source into its target and hide an incomplete write.
        if (reply["snapshot"] is not JsonObject snapshot ||
            snapshot["version"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != 2 ||
            snapshot["revision"] is not JsonValue number ||
            snapshot["devices"] is not JsonArray devices || snapshot["aliases"] is not JsonObject aliases ||
            reply["preferences"] is not JsonObject preferences ||
            Text(preferences["mode"]) is not ("compact" or "detailed") ||
            preferences["hideDisconnected"] is not JsonValue hide || !hide.TryGetValue<bool>(out _) ||
            preferences["order"] is not JsonArray order || preferences["cardVisibility"] is not JsonObject visibility ||
            preferences["iconOverrides"] is not JsonObject icons)
            throw new InvalidDataException();

        // JsonValue may wrap a CLR int in the probe or a JSON integer on the wire.
        if (!number.TryGetValue<long>(out var revision))
        {
            if (!number.TryGetValue<int>(out var integer)) throw new InvalidDataException();
            revision = integer;
        }
        var rows = ReadIds(devices.Select(item => (item as JsonObject)?["id"]));
        var ordered = ReadIds(order);
        if (revision <= previousRevision ||
            aliases.Any(pair => !SettingsDraft.ValidPeripheralId(pair.Key) || aliases.ContainsKey(ReadId(pair.Value))) ||
            visibility.Any(pair => !SettingsDraft.ValidPeripheralId(pair.Key) ||
                pair.Value is not JsonValue value || !value.TryGetValue<bool>(out _)) ||
            icons.Any(pair => !SettingsDraft.ValidPeripheralId(pair.Key) || !PeripheralKinds.IsSelectable(Text(pair.Value))) ||
            change.Ids.Any(rows.Contains))
            throw new InvalidDataException();

        if (change.TargetId is { } target)
        {
            if (!rows.Contains(target) || change.Ids.Any(id => Text(aliases[id]) != target))
                throw new InvalidDataException();
        }
        else
        {
            if (snapshot["forgottenIds"] is not JsonArray forgotten) throw new InvalidDataException();
            var confirmed = ReadIds(forgotten);
            if (change.Ids.Any(id => !confirmed.Contains(id) || ordered.Contains(id) ||
                visibility.ContainsKey(id) || icons.ContainsKey(id)))
                throw new InvalidDataException();
        }
        return (snapshot, preferences, revision);
    }

    private async Task ManagePeripheralDeviceAsync(PeripheralBatteryPage page, PeripheralChange change)
    {
        if (!CanEditPeripheral(page) || _peripheralSession is not { Disconnected: false, Revision: >= 0 } session) return;
        if (session.ReadFailed || session.RefreshRequested || page.RefreshQueued ||
            page.Snapshot["refreshing"]?.ToString() == "true" || !ValidPeripheralChange(page, change))
        {
            ShowError("设备列表正在刷新或设备状态已改变，请核对后重试。");
            return;
        }
        var connection = Volatile.Read(ref _peripheralConnectionVersion);
        // Invalidate an outstanding background poll, even if its reply arrives
        // after the command. The timer resumes normal reads in the same lease.
        var generation = ++session.Generation;
        session.Reading = false;
        session.Managing = true;
        bool Current() => page == _peripheralPage && PeripheralRequestCurrent(session, generation, connection);
        var sent = false;
        var applied = false;
        var invalidReply = false;
        UpdatePeripheralStatus(page);
        try
        {
            _settingsSyncTimer?.Stop();
            await _settingsSyncTask;
            if (!Current()) return;
            if (_native.HasSavableEdits || _media.Pending.Count > 0 || _readSettingsRequested)
                await FlushSettingsAsync();
            if (!Current()) return;
            if (_busy || _aiUsageMutating || _syncFailed || _native.Pending.Count > 0 || _media.Pending.Count > 0)
            {
                ShowError("仍有设置未保存，请先完成同步后重试。");
                return;
            }
            if (!ValidPeripheralChange(page, change))
            {
                ShowError("设备记录已改变，请重新选择。");
                return;
            }

            var saved = _media.Capture();
            var ids = change.Ids;
            _busy = sent = true;
            UpdateSaveStatus();
            var reply = change.TargetId is { } targetId
                ? await RequestAsync("managePeripheralDevice", new { operation = "merge", ids, targetId })
                : await RequestAsync("managePeripheralDevice", new { operation = "forget", ids });
            if (!Current()) { QueueSettingsSync(read: true); return; }
            var (snapshot, preferences, revision) = ReadPeripheralChangeReply(reply, change, session.Revision);

            // The command returns only the peripheral section. Preserve all
            // other saved fields and let Readback replay any later revisions.
            var baseline = _media.Keys.ToDictionary(key => key, key => _media.GetSaved(key), StringComparer.Ordinal);
            baseline["peripheralBattery"] = preferences;
            _media.Readback(baseline, saved);
            _media.SetPeripheralAliases(snapshot);
            session.Snapshot = page.Snapshot = snapshot;
            session.Revision = revision;
            session.ReadFailed = session.RefreshRequested = false;
            _peripheralInventory = null;
            RefreshSettingControls();
            applied = true;
            ShowNotice(change.TargetId is null ? "已忘记设备。" : $"已合并 {ids.Length} 条旧记录。", InfoBarSeverity.Success);
        }
        catch (InvalidDataException) when (sent)
        {
            if (!Current()) return;
            // The write may have committed. Reconcile both settings and inventory
            // before closing the modal dialog, without resending the command.
            invalidReply = true;
            _readSettingsRequested = true;
        }
        catch (Exception error)
        {
            if (!Current()) return;
            if (sent && error is not InvalidOperationException) QueueSettingsSync(read: true);
            ShowError(change.TargetId is null
                ? "未能忘记设备。请确认设备已断开，并取消在任务栏和状态环中的固定后重试。"
                : "未能合并设备。请核对设备类型和连接状态。身份信息冲突的设备无法合并。");
        }
        finally
        {
            if (sent) _busy = false;
            if (generation == session.Generation) session.Managing = false;
            if (!_closed)
            {
                UpdateSaveStatus();
                if (Current()) UpdatePeripheralStatus(page);
                if (_native.HasSavableEdits || _media.Pending.Count > 0 || _readSettingsRequested) QueueSettingsSync();
            }
        }
        if (!Current()) return;
        if (!applied)
        {
            if (invalidReply)
            {
                _settingsSyncTimer?.Stop();
                await FlushSettingsAsync();
                if (!Current()) return;
                if (!_syncFailed) ShowError("设备操作回执无效，无法确认结果。请核对最新设备列表。");
            }
            await ReadPeripheralBatteriesAsync(session);
        }
        else
        {
            var inventory = PeripheralSettingsDraft.InventoryKey(session.Snapshot);
            if (await RefreshPeripheralModuleSchemaAsync() && Current()) _peripheralInventory = inventory;
        }
    }
}
