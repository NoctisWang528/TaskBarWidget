using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TaskBarWidgets.Contracts;
using TaskBarWidgets.UI.Settings;
using Windows.Graphics;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    internal JsonObject ProbeNativeSchema => (JsonObject)_schema.DeepClone();
    // The published UI renders real templates; all requests terminate in this
    // synthetic handler. No backend, device, user configuration or startup entry.
    internal static async Task<object> ProbePeripheralBatteryControlsAsync(
        JsonObject nativeFixture, JsonObject mediaFixture, string outputDirectory)
    {
        using var connection = new UiConnection("TaskBarWidgets.UI.peripheral-probe.disconnected");
        var window = new SettingsWindow(connection);
        var activated = false;
        window.Activated += (_, args) => {
            if (args.WindowActivationState == WindowActivationState.PointerActivated) activated = true;
        };
        const string mouse = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string keyboard = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string earbuds = "cccccccccccccccccccccccccccccccc";
        const string canonicalMouse = "dddddddddddddddddddddddddddddddd";
        const string missing = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        const string diagnosticReport = "{\"version\":1,\"devices\":[],\"redacted\":true}";
        var native = (JsonObject)nativeFixture.DeepClone();
        var media = (JsonObject)mediaFixture.DeepClone();
        media["peripheralBattery"] = JsonNode.Parse($$$"""{"mode":"compact","hideDisconnected":false,"headsetControlEnabled":false,"vendorExtensionsEnabled":false,"order":[],"cardVisibility":{"{{{mouse}}}":true,"{{{earbuds}}}":false,"{{{missing}}}":false}}""");
        var enabled = media["quickCardEnabled"] as JsonObject ?? new JsonObject();
        enabled["peripheralBattery"] = false;
        if (enabled.Parent is null) media["quickCardEnabled"] = enabled;
        const string longName = "Studio K98 无线机械键盘 · 多设备连接版（全尺寸，带独立数字键区）";
        var snapshot = JsonNode.Parse($$"""
            {"version":1,"revision":1,"mode":"compact","hideDisconnected":false,"refreshing":false,"error":"","devices":[
                {"id":"{{earbuds}}","name":"Studio Buds","kind":"earbuds","connection":"bluetooth","state":"online",
                 "batteries":[{"role":"left","percentage":0,"charging":null},
                              {"role":"right","percentage":80,"estimated":true,"charging":true},
                              {"role":"case","percentage":null,"charging":null}],
                 "stale":false,"showInCard":false,"canRead":true,"source":"fixture","compatibility":"implemented"},
                {"id":"{{mouse}}","name":"无线鼠标","kind":"mouse","connection":"receiver","state":"online",
                 "batteries":[{"role":"main","percentage":null,"charging":null}],
                 "stale":false,"showInCard":true,"canRead":true,"source":"fixture","compatibility":"implemented"}
            ]}
            """)!.AsObject();
        var sample = DateTimeOffset.Now;
        snapshot["devices"]![0]!["updatedAt"] = sample.ToString("O");
        var subscriptions = 0; var releases = 0; var reads = 0; var schemaReads = 0; var refreshes = 0;
        var applyCount = 0; var diagnosticReads = 0; var mediaReads = 0; var active = false;
        TaskCompletionSource<bool>? saveStarted = null, saveRelease = null, readStarted = null;
        TaskCompletionSource<JsonObject>? heldRead = null, inFlightRead = null;
        Func<JsonNode?, Task<JsonObject>>? management = null;
        JsonObject? submittedMedia = null;
        var layouts = new List<object>();

        JsonObject Schema()
        {
            var schema = (JsonObject)native.DeepClone();
            var fields = schema["fields"]!.AsArray();
            foreach (var device in window.PeripheralDevices(snapshot).Where(device => !IsPeripheralHistory(device)))
            {
                var id = "builtin_peripheral_" + Text(device["id"]);
                foreach (var (property, type, value) in new (string, string, JsonNode?)[] {
                    ("label", "text", JsonValue.Create(Text(device["name"]) + ":")),
                    ("show", "boolean", JsonValue.Create(false)), ("row", "number", JsonValue.Create(0)),
                    ("order", "number", JsonValue.Create(100 + fields.Count)) })
                {
                    var key = $"items.{id}.{property}";
                    if (fields.OfType<JsonObject>().Any(field => Text(field["key"]) == key)) continue;
                    fields.Add(new JsonObject { ["key"] = key, ["label"] = property, ["group"] = "items", ["type"] = type,
                        ["value"] = value, ["itemId"] = id, ["itemName"] = Text(device["name"]), ["sampleValue"] = "80%" });
                }
            }
            return schema;
        }

        window.ProbeRequestHandler = async (action, payload) => {
            switch (action)
            {
                case "managePeripheralDevice" when management is not null:
                    return await management(payload);
                case "getPeripheralDiagnostics":
                    if (payload is not null) throw new InvalidOperationException("Diagnostic export sent an unexpected payload.");
                    diagnosticReads++;
                    return new JsonObject { ["report"] = diagnosticReport };
                case "subscribePeripheralBatteries":
                    active = payload?["active"]?.GetValue<bool>() == true;
                    if (active) subscriptions++; else releases++;
                    return new JsonObject();
                case "getPeripheralBatteries":
                case "refreshPeripheralBatteries":
                    if (!active) throw new InvalidOperationException("Peripheral probe read without scoped demand.");
                    reads++;
                    if (action == "refreshPeripheralBatteries") refreshes++;
                    if (heldRead is { } held)
                    {
                        heldRead = null;
                        inFlightRead = held;
                        readStarted?.TrySetResult(true);
                        try { return await held.Task; }
                        finally { inFlightRead = null; }
                    }
                    return (JsonObject)snapshot.DeepClone();
                case "getNativeSettings":
                    schemaReads++;
                    return Schema();
                case "getMediaSettings":
                    mediaReads++;
                    return (JsonObject)media.DeepClone();
                case "applyNativeSettings":
                    native = Schema();
                    foreach (var pair in payload!.AsObject())
                    {
                        var field = native["fields"]!.AsArray().OfType<JsonObject>().SingleOrDefault(field => Text(field["key"]) == pair.Key);
                        if (field is null) throw new InvalidOperationException("Unknown synthetic native setting: " + pair.Key);
                        field["value"] = pair.Value?.DeepClone();
                    }
                    return (JsonObject)native.DeepClone();
                case "applyMediaSettings":
                    submittedMedia = (JsonObject)payload!.DeepClone();
                    foreach (var pair in payload.AsObject()) media[pair.Key] = pair.Value?.DeepClone();
                    if (snapshot["aliases"] is JsonObject aliases && media["peripheralBattery"] is JsonObject preferences)
                        PeripheralSettingsDraft.NormalizeInPlace(preferences, id => Text(aliases[id], id));
                    applyCount++;
                    saveStarted?.TrySetResult(true);
                    if (saveRelease is { } release) await release.Task;
                    return (JsonObject)media.DeepClone();
                default: throw new InvalidOperationException("Unexpected peripheral probe request: " + action);
            }
        };

        try
        {
            Directory.CreateDirectory(outputDirectory);
            UiTemplateProbe.ShowOffscreen(window, 1180, 1000);
            await Task.Delay(120);
            window.LoadValidationData(Schema(), media);
            await WaitPeripheralProbeAsync(() => window._peripheralSession is { Reading: false, SubscriptionConfirmed: true } && schemaReads == 1);
            var session = window._peripheralSession!;
            if (window._currentPage != "taskbar" || subscriptions != 1 || releases != 0 || window.QuickCardEnabled("peripheralBattery"))
                throw new InvalidOperationException("Taskbar page did not own demand with the battery card disabled.");
            var beforePoll = reads;
            var renders = window.PageRenderCount;
            await WaitPeripheralProbeAsync(() => reads > beforePoll && !session.Reading);
            if (window.PageRenderCount != renders || schemaReads != 1)
                throw new InvalidOperationException("Unchanged inventory polling rebuilt taskbar settings or reloaded its schema.");

            var item = "builtin_peripheral_" + mouse;
            window._layout!.Move(item, 1, 0);
            window.OpenModule(item);
            window._root.UpdateLayout();
            var label = VisualTree.Walk(window._properties, includeRoot: false).OfType<TextBox>().Single(control =>
                AutomationProperties.GetAutomationId(control) == $"setting-items.{item}.label");
            label.Text = "未应用的标签";
            await Task.Delay(20);
            var layoutDraft = window._native.Capture().Values;
            snapshot["devices"]!.AsArray().Insert(1, JsonNode.Parse($$"""
                {"id":"{{keyboard}}","name":"{{longName}}","kind":"keyboard","connection":"usb","state":"disconnected",
                 "batteries":[{"role":"main","percentage":50,"charging":false}],"updatedAt":"{{sample.AddDays(-1).ToString("O")}}",
                 "stale":true,"showInCard":true,"canRead":true,"source":"fixture","compatibility":"implemented"}
                """));
            snapshot["revision"] = 2;
            await WaitPeripheralProbeAsync(() => schemaReads == 2 && !session.Reading && window._layout!.Modules.Any(module => module.Id == "builtin_peripheral_" + keyboard));
            if (layoutDraft.Any(pair => !JsonNode.DeepEquals(window._native.Get(pair.Key), pair.Value)))
                throw new InvalidOperationException("Inventory update lost a taskbar layout or property draft.");
            session.Timer.Stop();

            window.ShowPage("peripheralBattery");
            await Task.Delay(120);
            window._root.UpdateLayout();
            var page = window._peripheralPage ?? throw new InvalidOperationException("Peripheral page did not render.");
            if (!ReferenceEquals(session, window._peripheralSession) || subscriptions != 1 || releases != 0 || page.Rows.Count != 3)
                throw new InvalidOperationException("Taskbar-to-peripheral navigation replaced the shared demand lease or lost devices.");
            string Readings(string id) => string.Join("，", page.Rows[id].Readings.Children.OfType<TextBlock>().Select(part => part.Text));
            var parts = Readings(earbuds);
            if (Readings(mouse).Contains("0%") || !Readings(mouse).Contains("—") || Readings(mouse).Contains("未充电") ||
                !page.Rows[mouse].Details.Text.Contains("等待首次读数") ||
                !parts.Contains("左耳 0%") || !parts.Contains("右耳 ≈80%") || !parts.Contains("充电中") || !parts.Contains("充电盒 —") ||
                !page.Rows[earbuds].Details.Text.Contains(sample.ToString("HH:mm")) ||
                !page.Rows[keyboard].Details.Text.Contains("已断开") || !page.Rows[keyboard].Details.Text.Contains("上次读数") ||
                !Readings(keyboard).Contains("上次 50%") || Readings(keyboard).Contains("充电") ||
                page.History.Visibility != Visibility.Collapsed || page.History.IsExpanded ||
                !page.Rows[keyboard].Details.Text.Contains(sample.AddDays(-1).ToLocalTime().ToString("yyyy-MM-dd")) ||
                !AutomationProperties.GetName(page.Rows[keyboard].Visible).Contains(longName))
                throw new InvalidOperationException("Battery rows confused unknown, zero, estimated or disconnected states.");

            void AssertOrder(params string[] expected)
            {
                if (page.RowsPending || !page.Order.SequenceEqual(expected) ||
                    !page.Devices.Children.SequenceEqual(expected.Select(id => page.Rows[id].Surface)))
                    throw new InvalidOperationException("Peripheral rows did not follow the draft and Media snapshot order.");
            }
            void DropWithoutEdit(string id, int gap)
            {
                var revision = window._media.Capture().Revision;
                window._settingsSyncEnabled = true;
                try
                {
                    window.ReorderPeripheral(page, id, gap);
                    if (window._media.Capture().Revision != revision || window._settingsSyncTimer is not { IsRunning: false })
                        throw new InvalidOperationException("An unchanged peripheral drop wrote a draft or queued autosave.");
                }
                finally { window._settingsSyncEnabled = false; }
            }

            AssertOrder(earbuds, keyboard, mouse); // Media kind order is the reverse of ID order.
            DropWithoutEdit(keyboard, 1);
            DropWithoutEdit(keyboard, 2);
            // The pending snapshot already placed the mouse before the drop anchor.
            var shifted = (JsonObject)session.Snapshot.DeepClone();
            var devices = shifted["devices"]!.AsArray();
            var mouseDevice = devices[2];
            devices.RemoveAt(2);
            devices.Insert(0, mouseDevice);
            page.Snapshot = shifted;
            page.RowsPending = true;
            DropWithoutEdit(mouse, 0);
            AssertOrder(mouse, earbuds, keyboard);
            page.Snapshot = session.Snapshot;
            page.RowsPending = true;
            DropWithoutEdit(mouse, 1);
            AssertOrder(earbuds, keyboard, mouse);
            if (window.PeripheralDraft.Order([]).Length != 0 || window._media.Pending.ContainsKey("peripheralBattery"))
                throw new InvalidOperationException("An unchanged drop pinned the default peripheral order.");

            var iconPickerImages = await window.CheckPeripheralIconsAsync(page, mouse, outputDirectory);
            window.SetPeripheralIcon(page, mouse, "pen");
            window.PeripheralDraft.Set("order", new[] { mouse, missing });
            page.RowsPending = true;
            // The new rank moves the anchor (earbuds) from first to second during the drag.
            window.ReorderPeripheral(page, keyboard, 0);
            AssertOrder(mouse, keyboard, earbuds);
            page.Mode.SelectedIndex = 1;
            page.Options["hideDisconnected"].IsOn = true;
            page.Options["headsetControlEnabled"].IsOn = true;
            page.Options["vendorExtensionsEnabled"].IsOn = true;
            page.Rows[mouse].Visible.IsOn = false;
            page.Rows[earbuds].Visible.IsOn = true;
            window.ReorderPeripheral(page, earbuds, 0);
            AssertOrder(earbuds, mouse, keyboard);
            DropWithoutEdit(mouse, 1);
            if (!window.PeripheralDraft.Order([]).SequenceEqual([earbuds, missing, mouse, keyboard]) ||
                window.PeripheralDraft.Visible(missing, true) ||
                window.PeripheralDraft.Visible(mouse, true) ||
                !window.PeripheralDraft.Visible(earbuds, false) || window.PeripheralDraft.Mode != "detailed" || applyCount != 0)
                throw new InvalidOperationException("Peripheral mode, visibility or reorder bypassed the ordinary settings draft.");
            var sections = window._page.Children.ToArray();
            var row = page.Rows[earbuds].Surface;
            renders = window.PageRenderCount;
            snapshot["revision"] = 3;
            snapshot["devices"]![0]!["batteries"]![0]!["percentage"] = 1;
            await window.ReadPeripheralBatteriesAsync(session, refresh: true);
            window.RenderPage();
            if (schemaReads != 2 || refreshes != 1 || window.PageRenderCount != renders ||
                !window._page.Children.SequenceEqual(sections) || !ReferenceEquals(row, page.Rows[earbuds].Surface) ||
                page.Mode.SelectedIndex != 1 || page.Rows[mouse].Visible.IsOn || !page.Rows[earbuds].Visible.IsOn)
                throw new InvalidOperationException("Snapshot refresh rebuilt editors or overwrote peripheral drafts.");

            saveStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            saveRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var save = window.SaveAsync();
            await WaitPeripheralProbeAsync(() => saveStarted.Task.IsCompleted);
            page.Mode.SelectedIndex = 0; // New edit while the previous revision is saving.
            window.SetPeripheralIcon(page, mouse, "tablet");
            if (!window._busy || page.Rows[mouse].IconKind != "tablet")
                throw new InvalidOperationException("An icon selection disappeared during automatic save.");
            snapshot["version"] = 2;
            snapshot["revision"] = 4;
            snapshot["aliases"] = new JsonObject { [mouse] = canonicalMouse };
            var canonicalDevice = (JsonObject)snapshot["devices"]![2]!.DeepClone();
            canonicalDevice["id"] = canonicalMouse;
            snapshot["devices"]![2]!["name"] = "旧鼠标";
            snapshot["devices"]!.AsArray().Add(canonicalDevice); // Old row may still be present during migration.
            await window.ReadPeripheralBatteriesAsync(session);
            AssertOrder(earbuds, canonicalMouse, keyboard);
            if (page.Rows[canonicalMouse].IconKind != "tablet" || page.Rows[canonicalMouse].DetectedKind != "mouse")
                throw new InvalidOperationException("Icon changed identity or did not migrate to the surviving device.");
            if (page.Rows.Count != 3 || page.Rows.ContainsKey(mouse) || page.Rows[canonicalMouse].Name.Text != "无线鼠标" ||
                page.Rows[canonicalMouse].Visible.IsOn || !window.PeripheralDraft.Order([]).SequenceEqual([earbuds, missing, canonicalMouse, keyboard]))
                throw new InvalidOperationException("Alias migration duplicated a row or lost its pending visibility/order.");
            saveRelease.TrySetResult(true);
            await save;
            if (submittedMedia?["peripheralBattery"] is not JsonObject submitted || Text(submitted["mode"]) != "detailed" ||
                submittedMedia.Count != 1 || window.PeripheralDraft.Mode != "compact" || !window._media.Pending.ContainsKey("peripheralBattery"))
                throw new InvalidOperationException("Global Apply lost the whole-object payload or a newer nested edit.");
            if (Text(submitted["iconOverrides"]?[mouse]) != "pen" || window.PeripheralDraft.Icon(canonicalMouse) != "tablet")
                throw new InvalidOperationException("An earlier settings reply reverted the device icon.");
            window.SetPeripheralIcon(page, canonicalMouse, null);
            saveRelease = null;
            await window.SaveAsync();
            if (window._media.Pending.Count != 0 || window.PeripheralDraft.Mode != "compact" || applyCount != 2)
                throw new InvalidOperationException("Second global Apply did not acknowledge the preserved draft.");
            if (window.PeripheralDraft.Icon(canonicalMouse) is not null || page.Rows[canonicalMouse].IconKind != "mouse")
                throw new InvalidOperationException("Automatic icon restoration failed after saving.");
            if (await window.ReadPeripheralDiagnosticsReportAsync() != diagnosticReport || diagnosticReads != 1)
                throw new InvalidOperationException("Diagnostic export did not read the report as string content.");
            if (page.Lookup is not { IsEnabled: true } || AutomationProperties.GetName(page.Lookup).Length == 0 ||
                !File.Exists(Path.Combine(AppContext.BaseDirectory, PeripheralLookupFile)))
                throw new InvalidOperationException("The offline compatibility lookup is missing or inaccessible.");
            if (page.Export is null || AutomationProperties.GetName(page.Export).Length == 0)
                throw new InvalidOperationException("Diagnostic export button is missing its accessible name.");
            if (page.Refresh is not { IsEnabled: true } || AutomationProperties.GetName(page.Refresh).Length == 0)
                throw new InvalidOperationException("Manual refresh did not recover after the next snapshot.");

            foreach (var width in new[] { 720, 1180 })
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                window.AppWindow.Resize(new SizeInt32(width, 1100));
                window._root.RequestedTheme = theme;
                page.Mode.SelectedIndex = theme == ElementTheme.Dark ? 1 : 0;
                window._pageScroll!.ChangeView(null, 0, null, true);
                await Task.Delay(120);
                window._root.UpdateLayout();
                AssertPeripheralProbeRows(page);
                if (page.Mode.ActualWidth <= 0 || page.Mode.ActualHeight <= 0 || page.Options.Values.Any(toggle => toggle.ActualWidth <= 0) ||
                    page.Export.ActualWidth <= 0 || page.Export.ActualHeight <= 0)
                    throw new InvalidOperationException("Peripheral settings controls did not realize their templates.");
                var png = Path.Combine(outputDirectory, $"settings-peripheral-battery-{theme.ToString().ToLowerInvariant()}-{width}.png");
                await UiLayoutProbe.CaptureAsync(window._root, png);
                page.Devices.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
                await Task.Delay(120);
                window._root.UpdateLayout();
                var partsGrid = page.Rows[earbuds].Readings;
                if (partsGrid.ActualWidth >= 380 && partsGrid.ColumnDefinitions.Count == 1 &&
                    partsGrid.Children.OfType<TextBlock>().Sum(part => Math.Ceiling(part.DesiredSize.Width)) +
                        (partsGrid.Children.Count - 1) * partsGrid.ColumnSpacing <= partsGrid.ActualWidth)
                    throw new InvalidOperationException("Short earbud labels were stacked despite sufficient room.");
                var devicesPng = Path.Combine(outputDirectory, $"settings-peripheral-devices-{theme.ToString().ToLowerInvariant()}-{width}.png");
                await UiLayoutProbe.CaptureAsync(window._root, devicesPng);
                window._pageScroll.ChangeView(null, window._pageScroll.ScrollableHeight, null, true);
                await Task.Delay(120);
                window._root.UpdateLayout();
                var supportPng = Path.Combine(outputDirectory, $"settings-peripheral-support-{theme.ToString().ToLowerInvariant()}-{width}.png");
                await UiLayoutProbe.CaptureAsync(window._root, supportPng);
                if (page.Lookup.ActualWidth <= 0 || page.Lookup.ActualHeight <= 0 ||
                    page.Lookup.TransformToVisual(page.Export).TransformPoint(new Windows.Foundation.Point()).X + page.Lookup.ActualWidth > 0)
                    throw new InvalidOperationException("Compatibility lookup must fit beside diagnostic export.");
                layouts.Add(new { requestedPhysicalWidth = width, theme = theme.ToString(), mode = window.PeripheralDraft.Mode,
                    rowCount = page.Rows.Count, rowWidth = row.ActualWidth, modeWidth = page.Mode.ActualWidth,
                    readingColumns = partsGrid.ColumnDefinitions.Count, png, devicesPng, supportPng, systemBackdropCaptured = false });
                UiTemplateProbe.AssertOwnedWindowsOffscreen();
            }

            // Keep the four published layouts above. Exercise both extremes in logical units,
            // independently of the display scale used for the physical-width captures.
            var scale = window._root.XamlRoot.RasterizationScale;
            async Task<string> CaptureStateAsync(string state, int width)
            {
                window.AppWindow.Resize(new SizeInt32((int)(width * scale), (int)(980 * scale)));
                window._pageScroll!.ChangeView(null, 0, null, true);
                await Task.Delay(120);
                window._root.UpdateLayout();
                if (page.Rows.Count > 0) AssertPeripheralProbeRows(page);
                UiTemplateProbe.AssertOwnedWindowsOffscreen();
                var path = Path.Combine(outputDirectory, $"settings-peripheral-{state}.png");
                await UiLayoutProbe.CaptureAsync(window._root, path);
                return path;
            }
            var narrowPng = await CaptureStateAsync("narrow", 480);
            var beforeError = page.Status.Text;
            heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollReply = heldRead;
            var polling = window.ReadPeripheralBatteriesAsync(session);
            if (!page.Refresh.IsEnabled) throw new InvalidOperationException("Background polling disabled manual refresh.");
            await window.RequestPeripheralRefreshAsync(page);
            if (page.Refresh.IsEnabled || page.Status.Text == beforeError)
                throw new InvalidOperationException("An outstanding manual refresh has no feedback.");
            heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            heldRead.SetException(new IOException("SyntheticRefreshFailure"));
            pollReply.SetResult((JsonObject)snapshot.DeepClone());
            await polling;
            if (refreshes != 2 || !page.Refresh.IsEnabled || page.Status.Text == beforeError || page.Status.Text.Contains("SyntheticRefreshFailure") ||
                !ReferenceEquals(row, page.Rows[earbuds].Surface) || !Readings(earbuds).Contains("≈80%") ||
                Readings(earbuds).Contains("充电中") || page.Rows[keyboard].Forget.IsEnabled)
                throw new InvalidOperationException("Refresh failure lost a reading, leaked diagnostics or blocked retry.");
            var errorPng = await CaptureStateAsync("refresh-error-wide", 1320);
            snapshot["refreshing"] = true;
            await window.RequestPeripheralRefreshAsync(page);
            if (page.Refresh.IsEnabled || page.Rows[keyboard].Merge.IsEnabled || page.Rows[keyboard].Forget.IsEnabled)
                throw new InvalidOperationException("Retry allowed duplicate refreshes or device management.");
            snapshot["refreshing"] = false;
            snapshot["error"] = "SyntheticProviderError";
            await window.ReadPeripheralBatteriesAsync(session);
            if (!page.Refresh.IsEnabled || page.Status.Text == beforeError || page.Status.Text.Contains("SyntheticProviderError"))
                throw new InvalidOperationException("Provider error was hidden or exposed internal diagnostics.");
            snapshot["error"] = "";
            await window.ReadPeripheralBatteriesAsync(session);
            if (page.Status.Text != beforeError || !page.Refresh.IsEnabled)
                throw new InvalidOperationException("A valid snapshot did not clear the refresh error.");

            session.Timer.Stop();
            heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnectReply = heldRead;
            readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = window.ReadPeripheralBatteriesAsync(session);
            await WaitPeripheralProbeAsync(() => readStarted.Task.IsCompleted);
            var generation = session.Generation;
            var oldSnapshot = session.Snapshot;
            active = false; // Simulate the server releasing the disconnected lease.
            window.OnConnectionChanged(false);
            await WaitPeripheralProbeAsync(() => session.Generation != generation);
            disconnectReply.TrySetResult(new JsonObject { ["version"] = 1, ["revision"] = 999, ["devices"] = new JsonArray() });
            await pending;
            if (!ReferenceEquals(session.Snapshot, oldSnapshot) || page.Rows.Count != 3 || page.Refresh.IsEnabled || page.Status.Text == beforeError ||
                Readings(earbuds).Contains("充电中") || !Readings(earbuds).Contains("上次") || page.Rows[keyboard].Forget.IsEnabled)
                throw new InvalidOperationException("A disconnected request overwrote the last peripheral snapshot.");
            if (!page.Lookup.IsEnabled || page.Export.IsEnabled)
                throw new InvalidOperationException("Only local lookup should remain available while disconnected.");
            window.OnConnectionChanged(true);
            await WaitPeripheralProbeAsync(() => session.SubscriptionConfirmed && !session.Reading && subscriptions == 2);
            session.Timer.Stop();

            snapshot["devices"] = new JsonArray();
            snapshot["revision"] = 5;
            await window.ReadPeripheralBatteriesAsync(session);
            if (page.Rows.Count != 0 || string.IsNullOrWhiteSpace(page.Status.Text) || !page.Refresh.IsEnabled)
                throw new InvalidOperationException("Empty inventory did not offer refresh.");
            var emptyPng = await CaptureStateAsync("empty", 480);

            snapshot["devices"] = oldSnapshot["devices"]!.DeepClone();
            snapshot["revision"] = 6;
            await window.ReadPeripheralBatteriesAsync(session);
            AssertOrder(earbuds, canonicalMouse, keyboard);

            // The poll timer is stopped. Media merges two rows before the debounced
            // write, so its acknowledgement still carries the retained row's watch.
            window.SetPeripheralIcon(page, earbuds, "watch");
            await window.SaveAsync();
            window.SetPeripheralIcon(page, canonicalMouse, "speaker");
            snapshot["revision"] = 7;
            snapshot["aliases"] = new JsonObject { [mouse] = earbuds, [canonicalMouse] = earbuds };
            var beforeMerge = reads;
            await window.SaveAsync();
            if (reads != beforeMerge + 1 || Text(media["peripheralBattery"]?["iconOverrides"]?[earbuds]) != "watch" ||
                page.Rows[earbuds].IconKind != "speaker" || !window._media.Pending.ContainsKey("peripheralBattery"))
                throw new InvalidOperationException("A save reply preceding the inventory poll lost the edited icon.");
            AssertOrder(earbuds, keyboard);
            await window.SaveAsync();
            if (window._media.Pending.Count != 0 || reads != beforeMerge + 1 ||
                submittedMedia?["peripheralBattery"]?["iconOverrides"] is not JsonObject { Count: 1 } icons ||
                Text(icons[earbuds]) != "speaker")
                throw new InvalidOperationException("The merged icon did not settle on the retained ID in one more save.");

            // A current device, a matching legacy record, an unknown-kind record and
            // an incompatible keyboard exercise both directions of the merge picker.
            const string oldBuds = "ffffffffffffffffffffffffffffffff";
            const string otherBuds = "11111111111111111111111111111111";
            snapshot["revision"] = 8;
            snapshot["devices"]![0]!["stale"] = true;
            var archived = JsonNode.Parse($$"""
                {"id":"{{oldBuds}}","name":"Studio Buds","kind":"earbuds","connection":"bluetooth","state":"disconnected",
                 "isHistory":true,"updatedAt":"{{sample.AddDays(-60).ToString("O")}}",
                 "batteries":[{"role":"left","percentage":0,"charging":true},{"role":"right","percentage":60,"charging":false}]}
                """)!.AsObject();
            var unknown = JsonNode.Parse($$"""
                {"id":"{{otherBuds}}","name":"旧设备","kind":"unknown","state":"disconnected",
                 "batteries":[{"role":"main","percentage":null,"charging":true}]}
                """)!.AsObject();
            var forgotten = JsonNode.Parse($$"""
                {"id":"{{missing}}","name":"历史鼠标","kind":"mouse","state":"disconnected","isHistory":true,"batteries":[]}
                """)!.AsObject();
            var records = snapshot["devices"]!.AsArray();
            records.Add(archived);
            records.Add(unknown);
            records.Add(forgotten);
            await window.ReadPeripheralBatteriesAsync(session);
            AssertOrder(earbuds, keyboard, otherBuds);
            if (page.History.IsExpanded || page.History.Visibility != Visibility.Visible || page.HistoryRows.Count != 0 ||
                !AutomationProperties.GetName(page.History).Contains("2") || Readings(earbuds).Contains("充电中") ||
                !Readings(earbuds).Contains("上次") || Readings(otherBuds) != "—" || !page.Rows[otherBuds].Details.Text.Contains("暂无读数"))
                throw new InvalidOperationException("History was not collapsed or stale and missing readings were misrepresented.");
            page.History.IsExpanded = true;
            await WaitPeripheralProbeAsync(() => page.HistoryRows.Count == 2 && page.HistoryRows[oldBuds].Surface.ActualWidth > 0);
            var historyRow = page.HistoryRows[oldBuds];
            var past = string.Join("，", historyRow.Readings.Children.OfType<TextBlock>().Select(part => part.Text));
            foreach (var control in new FrameworkElement[] { historyRow.Icon, historyRow.Name, historyRow.Details, historyRow.More }
                .Concat(historyRow.Readings.Children.OfType<TextBlock>()))
            {
                var bounds = control.TransformToVisual(historyRow.Surface).TransformBounds(
                    new Windows.Foundation.Rect(0, 0, control.ActualWidth, control.ActualHeight));
                if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Left < -1 || bounds.Top < -1 ||
                    bounds.Right > historyRow.Surface.ActualWidth + 1 || bounds.Bottom > historyRow.Surface.ActualHeight + 1)
                    throw new InvalidOperationException("A narrow history row clipped its battery details or management button.");
            }
            if (historyRow.Name.Text != "Studio Buds" || historyRow.Icon.Data is null || !historyRow.Details.Text.Contains("蓝牙") ||
                !historyRow.Details.Text.Contains(sample.AddDays(-60).ToLocalTime().ToString("yyyy-MM-dd")) ||
                !past.Contains("上次 左耳 0%") || !past.Contains("右耳 60%") || past.Contains("充电") ||
                historyRow.More.Flyout is not MenuFlyout { Items.Count: 2 } historyMenu ||
                !historyMenu.Items.Contains(historyRow.Merge) || !historyMenu.Items.Contains(historyRow.Forget) ||
                historyRow.Merge.Text != "合并至…" || historyRow.Forget.Visibility != Visibility.Visible ||
                page.Rows[keyboard].Forget.Visibility != Visibility.Visible || page.Rows[earbuds].Forget.Visibility != Visibility.Collapsed ||
                page.Rows[earbuds].Merge.Text != "合并旧记录…" || historyRow.More.ActualWidth <= 0 ||
                VisualTree.Walk(historyRow.Surface).Any(control => control is PointerDragButton or ToggleSwitch))
                throw new InvalidOperationException("History row lost its reading, layout, accessible device actions or isolation from sorting.");

            // Let the expander finish revealing its content before centering the
            // disconnected readings in the existing narrow offscreen window.
            await Task.Delay(350);
            historyRow.Surface.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
            await Task.Delay(120);
            window._root.UpdateLayout();
            var viewport = window._pageScroll!;
            var visibleRow = historyRow.Surface.TransformToVisual(viewport).TransformBounds(
                new Windows.Foundation.Rect(0, 0, historyRow.Surface.ActualWidth, historyRow.Surface.ActualHeight));
            if (!page.History.IsExpanded || visibleRow.Width <= 0 || visibleRow.Height <= 0 ||
                visibleRow.Top < -1 || visibleRow.Bottom > viewport.ActualHeight + 1 ||
                visibleRow.Left < -1 || visibleRow.Right > viewport.ActualWidth + 1)
                throw new InvalidOperationException("The history capture would clip the disconnected battery row.");
            UiTemplateProbe.AssertOwnedWindowsOffscreen();
            var historyPng = Path.Combine(outputDirectory, "settings-peripheral-history.png");
            await UiLayoutProbe.CaptureAsync(window._root, historyPng);

            static ToggleButton[] MergeChoices(ContentDialog dialog)
            {
                var list = ((StackPanel)dialog.Content).Children.OfType<ScrollViewer>().Single();
                return ((StackPanel)list.Content).Children.Cast<ToggleButton>().ToArray();
            }
            var (singleDialog, singleSelection) = window.PeripheralManagementDialog(page, archived, forget: false);
            var single = MergeChoices(singleDialog).Single();
            if (single is not RadioButton || single.IsChecked == true || singleDialog.IsPrimaryButtonEnabled ||
                !AutomationProperties.GetName(single).Contains("同名推荐"))
                throw new InvalidOperationException("A matching name should be suggested without selecting the device.");
            single.IsChecked = true;
            if (singleSelection().TargetId != earbuds || !singleSelection().Ids.SequenceEqual([oldBuds]))
                throw new InvalidOperationException("Merge from history reversed the source and target.");
            var (multiDialog, multiSelection) = window.PeripheralManagementDialog(page, snapshot["devices"]![0]!.AsObject(), forget: false);
            var multi = MergeChoices(multiDialog);
            if (multi.Length != 2 || multi.Any(choice => choice is not CheckBox || choice.IsChecked == true) || multiDialog.IsPrimaryButtonEnabled)
                throw new InvalidOperationException("Multi-merge offered an incompatible kind or preselected a record.");
            foreach (var choice in multi) choice.IsChecked = true;
            var change = multiSelection();
            if (!multiDialog.IsPrimaryButtonEnabled || change.TargetId != earbuds || !change.Ids.SequenceEqual([oldBuds, otherBuds]))
                throw new InvalidOperationException("Multi-merge selection lost a record.");
            var sleeping = (JsonObject)archived.DeepClone();
            sleeping["state"] = "sleeping";
            sleeping["isHistory"] = false;
            if (PeripheralBatteryText(sleeping).Any(part => part.Contains("充电") || !part.Contains("上次")) ||
                CanMergePeripheral(sleeping, archived) || window.ValidPeripheralChange(page, new PeripheralChange([earbuds], null)))
                throw new InvalidOperationException("Only disconnected devices can be sources, and sleeping readings must hide charging.");

            var commands = new List<JsonNode>();
            var commandReply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            management = payload => { commands.Add(payload!.DeepClone()); return commandReply.Task; };
            var (_, forgetSelection) = window.PeripheralManagementDialog(page, forgotten, forget: true);
            var failed = window.ManagePeripheralDeviceAsync(page, forgetSelection());
            await WaitPeripheralProbeAsync(() => commands.Count == 1);
            await window.ManagePeripheralDeviceAsync(page, change);
            if (!session.Managing || page.Refresh.IsEnabled || historyRow.Merge.IsEnabled || commands.Count != 1)
                throw new InvalidOperationException("Device management allowed concurrent mutations or manual refresh.");
            commandReply.SetException(new InvalidOperationException("SyntheticPinnedDeviceFailure"));
            await failed;
            if (session.Managing || window._busy || !page.Refresh.IsEnabled || !page.HistoryRows.ContainsKey(missing) ||
                !window._notice.IsOpen || window._notice.Severity != InfoBarSeverity.Error ||
                window._notice.Message.Contains("SyntheticPinnedDeviceFailure") || !window._notice.Message.Contains("状态环"))
                throw new InvalidOperationException("A rejected forget changed the inventory, exposed diagnostics or blocked retry.");

            JsonObject ManagementReply() => new() { ["snapshot"] = snapshot.DeepClone(), ["preferences"] = media["peripheralBattery"]!.DeepClone() };
            async Task RejectReplyAsync(PeripheralChange request, JsonObject candidate, Action<JsonObject> invalidate)
            {
                var reply = (JsonObject)candidate.DeepClone();
                invalidate(reply);
                var beforePreferences = window._media.GetSaved("peripheralBattery");
                var beforeReads = reads;
                var beforeMediaReads = mediaReads;
                var sent = 0;
                var previous = management;
                management = _ => { sent++; return Task.FromResult(reply); };
                try { await window.ManagePeripheralDeviceAsync(page, request); }
                finally { management = previous; }
                if (sent != 1 || reads != beforeReads + 1 || mediaReads != beforeMediaReads + 1 ||
                    window._busy || session.Managing || window._syncFailed || window._readSettingsRequested ||
                    !window._notice.IsOpen || window._notice.Severity != InfoBarSeverity.Error ||
                    session.Revision != 8 || !JsonNode.DeepEquals(session.Snapshot, snapshot) ||
                    !JsonNode.DeepEquals(beforePreferences, window._media.GetSaved("peripheralBattery")) ||
                    window._media.Pending.Count != 0 || window._media.PeripheralId(oldBuds) != oldBuds ||
                    window._media.PeripheralId(otherBuds) != otherBuds || page.HistoryRows.Count != 2 ||
                    !page.History.IsExpanded || !page.Refresh.IsEnabled)
                    throw new InvalidOperationException("An invalid management reply changed the draft or aliases, retried the write, or skipped readback.");
            }

            // Each case differs from a successful reply in just one condition.
            var mergeReply = ManagementReply();
            var merged = mergeReply["snapshot"]!.AsObject();
            merged["revision"] = 9;
            foreach (var id in change.Ids)
            {
                merged["aliases"]![id] = earbuds;
                var devicesAfterMerge = merged["devices"]!.AsArray();
                devicesAfterMerge.Remove(devicesAfterMerge.Single(device => Text(device!["id"]) == id));
            }
            await RejectReplyAsync(change, mergeReply, reply => reply["snapshot"]!["revision"] = 8);
            await RejectReplyAsync(change, mergeReply, reply => reply["snapshot"]!["revision"] = 9.5);
            await RejectReplyAsync(change, mergeReply, reply => reply["preferences"] = new JsonObject());
            await RejectReplyAsync(change, mergeReply, reply => reply["snapshot"]!["aliases"]!.AsObject().Remove(otherBuds));
            await RejectReplyAsync(change, mergeReply, reply => reply["snapshot"]!["aliases"]![oldBuds] = keyboard);

            var forgetReply = ManagementReply();
            var cleared = forgetReply["snapshot"]!.AsObject();
            cleared["revision"] = 9;
            cleared["forgottenIds"] = new JsonArray(missing);
            cleared["devices"]!.AsArray().RemoveAt(records.IndexOf(forgotten));
            forgetReply["preferences"]!["order"] = new JsonArray(earbuds, keyboard);
            forgetReply["preferences"]!["cardVisibility"]!.AsObject().Remove(missing);
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["snapshot"]!.AsObject().Remove("forgottenIds"));
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["snapshot"]!["forgottenIds"] = new JsonArray(keyboard));
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["snapshot"]!["devices"]!.AsArray().Add(forgotten.DeepClone()));
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["preferences"]!["order"]!.AsArray().Add(missing));
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["preferences"]!["cardVisibility"]![missing] = false);
            await RejectReplyAsync(forgetSelection(), forgetReply, reply => reply["preferences"]!["iconOverrides"]![missing] = "mouse");

            var savedCount = applyCount;
            window.SetPeripheralIcon(page, earbuds, "watch");
            var otherSettings = window._media.GetSaved("quickCardEnabled");
            heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var preMergeRead = heldRead;
            var obsoletePoll = window.ReadPeripheralBatteriesAsync(session);
            var obsoleteSnapshot = (JsonObject)snapshot.DeepClone();
            commandReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var merging = window.ManagePeripheralDeviceAsync(page, change);
            await WaitPeripheralProbeAsync(() => commands.Count == 2);
            if (applyCount != savedCount + 1 || Text(media["peripheralBattery"]?["iconOverrides"]?[earbuds]) != "watch" ||
                Text(commands[1]["operation"]) != "merge" || Text(commands[1]["targetId"]) != earbuds ||
                !commands[1]["ids"]!.AsArray().Select(node => Text(node)).SequenceEqual([oldBuds, otherBuds]))
                throw new InvalidOperationException("Management did not save drafts first or sent the wrong merge payload.");
            records.Remove(archived);
            records.Remove(unknown);
            snapshot["aliases"]![oldBuds] = earbuds;
            snapshot["aliases"]![otherBuds] = earbuds;
            snapshot["revision"] = 9;
            snapshot["devices"]![0]!["stale"] = false;
            commandReply.SetResult(ManagementReply());
            await merging;
            obsoleteSnapshot["revision"] = 999;
            preMergeRead.SetResult(obsoleteSnapshot);
            await obsoletePoll;
            AssertOrder(earbuds, keyboard);
            if (session.Revision != 9 || window._media.PeripheralId(oldBuds) != earbuds || window._media.PeripheralId(otherBuds) != earbuds ||
                page.HistoryRows.Count != 1 || !page.History.IsExpanded || !Readings(earbuds).Contains("充电中") ||
                page.Rows[earbuds].IconKind != "watch" || window._media.Pending.Count != 0)
                throw new InvalidOperationException("Merge did not retain target preferences, aliases, current readings and expanded history.");
            commandReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var forgetting = window.ManagePeripheralDeviceAsync(page, forgetSelection());
            await WaitPeripheralProbeAsync(() => commands.Count == 3);
            if (Text(commands[2]["operation"]) != "forget" || commands[2]["targetId"] is not null ||
                commands[2]["ids"] is not JsonArray { Count: 1 } sources || Text(sources[0]) != missing)
                throw new InvalidOperationException("Forget sent an unexpected source or target.");
            records.Remove(forgotten);
            snapshot["revision"] = 10;
            snapshot["forgottenIds"] = new JsonArray(missing);
            media["peripheralBattery"]!["cardVisibility"]!.AsObject().Remove(missing);
            media["peripheralBattery"]!["order"] = new JsonArray(earbuds, keyboard);
            commandReply.SetResult(ManagementReply());
            await forgetting;
            if (page.HistoryRows.Count != 0 || page.History.Visibility != Visibility.Collapsed || page.History.IsExpanded ||
                !window.PeripheralDraft.Visible(missing, true) || window.PeripheralDraft.Order([]).Contains(missing) ||
                !JsonNode.DeepEquals(otherSettings, window._media.GetSaved("quickCardEnabled")) || window._media.Pending.Count != 0)
                throw new InvalidOperationException("Forget retained device preferences or replaced unrelated saved settings.");
            heldRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaveReply = heldRead;
            readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = window.ReadPeripheralBatteriesAsync(session);
            await WaitPeripheralProbeAsync(() => readStarted.Task.IsCompleted);
            commandReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaving = window.ManagePeripheralDeviceAsync(page, new PeripheralChange([keyboard], null));
            await WaitPeripheralProbeAsync(() => commands.Count == 4);
            var savedPreferences = window._media.GetSaved("peripheralBattery");
            var orderBeforeLeave = page.Order;
            page.RowsPending = true;
            window.CancelPointerProbe(); // Queue the deferred row refresh, then leave before it runs.
            window.ShowPage("sources");
            DropWithoutEdit(keyboard, 0);
            await WaitPeripheralProbeAsync(() => releases == 1 && !active);
            var schemaBeforeLateReply = schemaReads;
            leaveReply.TrySetResult(new JsonObject { ["version"] = 1, ["revision"] = 1000, ["devices"] = new JsonArray() });
            commandReply.SetResult(new JsonObject {
                ["snapshot"] = new JsonObject { ["version"] = 2, ["revision"] = 1001, ["devices"] = new JsonArray() },
                ["preferences"] = new JsonObject { ["mode"] = "compact" }
            });
            await Task.WhenAll(pending, leaving);
            if (window._busy || !JsonNode.DeepEquals(savedPreferences, window._media.GetSaved("peripheralBattery")) ||
                !ReferenceEquals(orderBeforeLeave, page.Order))
                throw new InvalidOperationException("A deferred refresh or drop touched the departed peripheral page.");
            if (window._peripheralSession is not null || window._peripheralPage is not null || schemaReads != schemaBeforeLateReply || activated)
                throw new InvalidOperationException("A late peripheral reply resumed sampling, changed schema, or activated the probe.");
            return new { taskbarDemandScoped = true, sharedPageDemand = true, snapshotPolling = true, schemaChangesOnly = true,
                modes = true, perDeviceVisibility = true, reorder = true, draftPreservation = true, globalApply = true,
                snapshotOrderPreserved = true, unchangedDropSkipped = true, deferredDropRebased = true, lateDropIgnored = true,
                newerEditPreserved = true, noPollingRebuild = true, unknownBatteryPreserved = true,
                aliasMigrationPreserved = true, aliasRowsDeduplicated = true, diagnosticReportRead = true, savePickerNotOpened = true,
                historyCollapsed = true, historyActions = true, staleChargingHidden = true, multiMerge = true,
                forgetReadback = true, managementFailureRecovered = true, invalidManagementReplyRecovered = true,
                preMergePollIgnored = true, lateManagementIgnored = true,
                offlineLookupAvailable = true, browserLaunched = false, iconPickerImages, iconPreferenceRoundTrip = true,
                disconnectCallbacksIgnored = true, leaveCallbacksIgnored = true, unsubscribedOnLeave = true,
                realHardwareOrSettingsTouched = false, probeActivated = activated, layouts, narrowPng, errorPng, emptyPng, historyPng };
        }
        finally
        {
            saveRelease?.TrySetResult(true);
            heldRead?.TrySetCanceled();
            inFlightRead?.TrySetCanceled();
            window.LeavePeripheralBatteryPage();
            window.Shutdown();
        }
    }

    private async Task<List<string>> CheckPeripheralIconsAsync(PeripheralBatteryPage page, string id, string output)
    {
        var images = new List<string>();
        var row = page.Rows[id];
        var details = row.Details.Text;
        if (row.More.Flyout is not MenuFlyout menu ||
            !menu.Items.Any(item => AutomationProperties.GetAutomationId(item) == "peripheral-change-icon-" + id))
            throw new InvalidOperationException("Missing device icon menu action.");
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            var previous = PeripheralDraft.Icon(id);
            var target = previous is null ? "gamepad" : null;
            var picker = PeripheralIconPicker(row, previous, kind => SetPeripheralIcon(page, id, kind));
            // Measure the flyout content at the root origin. Page children have
            // both a scroll transform and an entrance animation during capture.
            var host = new Border { Child = picker, Padding = new Thickness(16), IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                RequestedTheme = theme };
            Grid.SetRowSpan(host, _root.RowDefinitions.Count);
            _root.Children.Add(host);
            try
            {
                await Task.Delay(120);
                _root.UpdateLayout();
                var choices = VisualTree.Walk(picker).OfType<ToggleButton>().ToArray();
                if (choices.Length != PeripheralKinds.Selectable.Count() + 1 ||
                    choices.Count(button => button.IsChecked == true) != 1 ||
                    choices.Any(button => button.ActualWidth < 60 || button.ActualHeight < 36 ||
                        string.IsNullOrEmpty(AutomationProperties.GetName(button))) ||
                    VisualTree.Walk(picker).OfType<PathIcon>().Count(icon => icon.ActualWidth > 0 && icon.Data != null) != choices.Length)
                    throw new InvalidOperationException("Icon choices are incomplete, unlabelled or incorrectly selected.");
                foreach (var element in choices.Cast<FrameworkElement>().Concat(VisualTree.Walk(picker).OfType<PathIcon>())
                    .Concat(VisualTree.Walk(picker).OfType<TextBlock>()))
                {
                    var bounds = element.TransformToVisual(host).TransformBounds(
                        new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                    if (bounds.Left < 1 || bounds.Top < 1 || bounds.Right > host.ActualWidth - 1 ||
                        bounds.Bottom > host.ActualHeight - 1 || element is TextBlock { IsTextTrimmed: true })
                        throw new InvalidOperationException($"Clipped icon picker element {element.GetType().Name} at {bounds}.");
                }
                var image = Path.Combine(output, $"settings-peripheral-icons-{theme.ToString().ToLowerInvariant()}.png");
                await UiLayoutProbe.CaptureAsync(host, image);
                images.Add(image);
                choices.Single(button => AutomationProperties.GetAutomationId(button) == "peripheral-icon-" + (target ?? "auto")).IsChecked = true;
                if (PeripheralDraft.Icon(id) != target || row.IconKind != (target ?? "mouse") ||
                    row.DetectedKind != "mouse" || row.Details.Text != details)
                    throw new InvalidOperationException("Icon picker altered hardware metadata or failed to refresh the preview.");
                UiTemplateProbe.AssertOwnedWindowsOffscreen();
            }
            finally { _root.Children.Remove(host); }
        }
        if (_media.Pending.ContainsKey("peripheralBattery"))
            throw new InvalidOperationException("Returning to automatic mode created an unnecessary edit.");
        return images;
    }

    private static async Task WaitPeripheralProbeAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new InvalidOperationException("Peripheral settings probe timed out.");
            await Task.Delay(20);
        }
    }

    private static void AssertPeripheralProbeRows(PeripheralBatteryPage page)
    {
        var widths = page.Rows.Values.Select(row => row.Surface.ActualWidth).ToArray();
        if (widths.Length != 3 || widths.Any(width => width <= 0 || Math.Abs(width - widths[0]) > 1))
            throw new InvalidOperationException("Peripheral device rows are not equal-width realized controls.");
        for (var i = 0; i < page.Order.Length; i++)
        {
            var row = page.Rows[page.Order[i]];
            var readings = row.Readings.Children.OfType<TextBlock>().ToArray();
            if (row.Surface.ActualHeight <= 0 || row.Icon.ActualWidth <= 0 || row.Name.ActualWidth <= 0 ||
                readings.Length == 0 || readings.Any(part => part.ActualWidth <= 0 || part.ActualHeight <= 0) ||
                row.Details.ActualHeight <= 0 || row.Visible.ActualWidth <= 0 || row.Handle.ActualWidth <= 0 ||
                row.Up.IsEnabled != (i > 0) || row.Down.IsEnabled != (i + 1 < page.Order.Length) ||
                new Control[] { row.Visible, row.Handle, row.More }.Any(control => !AutomationProperties.GetName(control).Contains(row.Name.Text)))
                throw new InvalidOperationException("Peripheral row is missing its realized icon, labels, toggle or reorder handle.");
            foreach (var control in new FrameworkElement[] { row.Handle, row.Icon, row.Name, row.Details, row.Visible, row.More }.Concat(readings))
            {
                var bounds = control.TransformToVisual(row.Surface).TransformBounds(new Windows.Foundation.Rect(0, 0, control.ActualWidth, control.ActualHeight));
                if (bounds.X < -1 || bounds.Right > row.Surface.ActualWidth + 1 || bounds.Y < -1 || bounds.Bottom > row.Surface.ActualHeight + 1)
                    throw new InvalidOperationException("A peripheral row control exceeds its bounds.");
            }
        }
    }
}
