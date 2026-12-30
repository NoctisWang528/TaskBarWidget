using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TaskBarWidgets.UI.Settings;
using TaskBarWidgets.UI.Cards;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow
{
    // Use the caller's already-offscreen window. No system-theme change, saved
    // settings, backend requests, activation or additional HWND is required.
    internal static async Task<object> ProbeThemeControlsAsync(SettingsWindow window)
    {
        var top = window._navigation.MenuItems.OfType<NavigationViewItem>().ToArray();
        var lyricsGroup = top.Single(item => Equals(item.Tag, "lyricsGroup"));
        var quickCards = top.Single(item => Equals(item.Tag, "quickCards"));
        if (top.Length != 8 || top.Count(item => Equals(item.Tag, "statusRing")) != 1 || top.Any(item => Equals(item.Tag, "audio") || Equals(item.Tag, "shortcuts")) ||
            lyricsGroup.MenuItems.Count != 5 || quickCards.MenuItems.Count != 5 ||
            !quickCards.MenuItems.OfType<NavigationViewItem>().Select(item => item.Tag as string)
                .SequenceEqual(new[] { "quickCards", "quickCardsWeather", "quickCardsDisplay", "peripheralBattery", "aiUsage" }))
            throw new InvalidOperationException("Simplified settings navigation did not group lyrics or remove obsolete pages.");
        foreach (var child in lyricsGroup.MenuItems.OfType<NavigationViewItem>())
        {
            window.NavigateTo((string)child.Tag);
            if (window._currentPage != (string)child.Tag || !lyricsGroup.IsExpanded)
                throw new InvalidOperationException("Nested lyrics navigation failed.");
        }
        foreach (var child in quickCards.MenuItems.OfType<NavigationViewItem>())
        {
            if (Equals(child.Tag, "quickCardsDisplay")) await window.ProbeDisplayControlsAsync();
            else window.NavigateTo((string)child.Tag);
            if (window._currentPage != (string)child.Tag || !quickCards.IsExpanded)
                throw new InvalidOperationException("Nested quick-card navigation failed.");
        }
        window.NavigateTo("general");
        var theme = window._media.Get("toolWindowTheme");
        window.ApplyTheme();
        var selector = VisualTree.Walk(window._page, includeRoot: false).OfType<ComboBox>().Single(box => box.Items.OfType<ComboBoxItem>().Any(item => (item.Tag as JsonNode)?.ToString() == "Dark"));
        var checks = new List<object>();
        var section = window.Section("主题切换验证");
        var sectionCard = (Border)window._page.Children.Last();
        var colorEditor = window.FieldEditor(new JsonObject { ["key"] = "theme-probe.color", ["label"] = "未完成颜色", ["type"] = "color" }, window._native);
        section.Children.Add(colorEditor);
        var input = VisualTree.Walk(colorEditor, includeRoot: false).OfType<TextBox>().Single();
        input.Text = "#12"; // An intentionally incomplete value must survive.
        var pane = UiThemeStyles.Apply(new Border { Width = 24, Height = 24, BorderThickness = new Thickness(1) }, "SettingsSourceSurface");
        window._properties.Children.Add(pane);
        window._split.IsPaneOpen = true;
        var lightColor = Microsoft.UI.Colors.Transparent;
        try
        {
            foreach (var requested in new[] { "Light", "Dark", "Light", "System" })
            {
                selector.SelectedItem = selector.Items.OfType<ComboBoxItem>().Single(item => (item.Tag as JsonNode)?.ToString() == requested);
                await Task.Delay(80);
                window._root.UpdateLayout();
                if (input.Text != "#12" || !section.Children.Contains(colorEditor) || !window._split.IsPaneOpen)
                    throw new InvalidOperationException("Theme change rebuilt an editor or dismissed the property drawer.");
                var expected = requested == "Light" ? ElementTheme.Light : requested == "Dark" ? ElementTheme.Dark : ElementTheme.Default;
                if (window._root.RequestedTheme != expected || window._dragOverlay.ActualTheme != window._root.ActualTheme || pane.ActualTheme != window._root.ActualTheme)
                    throw new InvalidOperationException("Theme did not reach the settings root, property drawer and drag overlay.");
                var surface = ((SolidColorBrush)sectionCard.Background).Color;
                var drawer = ((SolidColorBrush)pane.Background).Color;
                if (requested == "Light") lightColor = drawer;
                else if (requested == "Dark" && drawer == lightColor && !window._accessibility.HighContrast)
                    throw new InvalidOperationException("Existing drawer ThemeResource did not refresh for the new theme.");
                var navigation = VisualTree.Walk(window._navigation, includeRoot: false).OfType<Grid>()
                    .Single(grid => grid.Name == "ContentGrid" && VisualTree.Walk(grid, includeRoot: false).Contains(window._split));
                var navigationColor = ((SolidColorBrush)navigation.Background).Color;
                if (window._accessibility.HighContrast
                    ? surface.A != 255 || navigationColor.A != 255
                    : surface.A != 0x0A || navigationColor.A != 0)
                    throw new InvalidOperationException("Settings Mica is covered by a duplicate content layer, or high-contrast fallback is transparent.");
                checks.Add(new { requested, actual = window._root.ActualTheme.ToString(), surface = surface.ToString(), drawer = drawer.ToString(), unfinishedText = input.Text, retainedDrawer = true });
            }
        }
        finally
        {
            window._media.SetNode("toolWindowTheme", theme);
            window.ApplyTheme();
                window._page.Children.Remove(sectionCard);
            window._properties.Children.Remove(pane);
            window._split.IsPaneOpen = false;
        }
        return new { checks, systemThemeModified = false, previewUserColorsUntouched = true };
    }

    private async Task ProbeDisplayControlsAsync()
    {
        var previous = ProbeRequestHandler;
        var state = JsonNode.Parse("""
            {"revision":1,"options":{"showIdentifyMonitorsButton":true},"monitors":[{"id":"fixture","number":1,
              "supportsContrast":true,"supportsInputSource":true,"supportsRefreshRate":true,
              "isDisplaySourceVerified":true,"refreshRate":144,"refreshRates":[60,120,144]}]}
            """)!.AsObject();
        var writes = 0;
        var noticeOpen = _notice.IsOpen;
        var message = _notice.Message;
        ToggleSwitch Find(string id)
        {
            _root.UpdateLayout();
            return VisualTree.Walk(_page, includeRoot: false).OfType<ToggleSwitch>()
                .Single(toggle => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(toggle) == id);
        }
        try
        {
            _notice.IsOpen = false;
            ProbeRequestHandler = (action, body) =>
            {
                if (action != "displayCommand") return previous?.Invoke(action, body) ?? Task.FromResult(new JsonObject());
                var command = Text(body?["action"]);
                if (command != "getState")
                {
                    var target = command == "setOption" ? state["options"] :
                        command == "setMonitorOption" && Text(body?["monitorId"]) == "fixture" ? state["monitors"]![0] : null;
                    if (target is null) throw new InvalidOperationException("Invalid display settings command.");
                    target[Text(body?["option"])] = body!["value"]!.DeepClone();
                    writes++;
                }
                return Task.FromResult(state.DeepClone().AsObject());
            };
            NavigateTo("quickCardsDisplay");
            await DrainDispatcherAsync();
            if (_notice.IsOpen) throw new InvalidOperationException("Display page failed to load: " + _notice.Message);
            foreach (var id in new[] { "display-enableRefreshRate-fixture", "display-enableContrast-fixture",
                "display-option-showIdentifyMonitorsButton", "display-enableRefreshRate-fixture" })
            {
                var toggle = Find(id);
                var next = !toggle.IsOn;
                var before = writes;
                toggle.IsOn = next;
                await DrainDispatcherAsync();
                if (writes != before + 1 || _notice.IsOpen || Find(id).IsOn != next)
                    throw new InvalidOperationException("Display toggle did not survive readback: " + id + " " + _notice.Message);
            }
            var cancelled = new ToggleSwitch();
            BindDisplayToggle(cancelled, _ => throw new InvalidOperationException("Cancelled toggle sent a command."),
                () => Task.FromResult(false));
            cancelled.IsOn = true;
            await DrainDispatcherAsync();
            if (cancelled.IsOn || !cancelled.IsEnabled || _notice.IsOpen || writes != 4)
                throw new InvalidOperationException("Cancelled display toggle failed to revert.");
            if (Find("display-enableInputSource-fixture").IsEnabled)
                throw new InvalidOperationException("Input selector with no supported choices was enabled.");

            // A readback can rebuild the page before a second switch's prompt returns.
            var prompt = new TaskCompletionSource<bool>();
            var confirmed = new ToggleSwitch();
            BindDisplayToggle(confirmed, value => new { action = "setOption", option = "showProfileSwitcher", value },
                () => prompt.Task);
            confirmed.IsOn = true;
            state["revision"] = 2;
            await SendDisplayAsync(new { action = "getState" });
            prompt.SetResult(true);
            await DrainDispatcherAsync();
            if (writes != 5 || !Bool(state["options"]?["showProfileSwitcher"]))
                throw new InvalidOperationException("A concurrent readback lost a confirmed toggle.");
            state["revision"] = 1;
            await SendDisplayAsync(new { action = "getState" });
            if (Number(_displayState?["revision"]) != 2)
                throw new InvalidOperationException("Older display settings replaced a newer reply.");
            state["revision"] = 3;
            state["monitors"]![0]!["sharesDisplaySource"] = true;
            await SendDisplayAsync(new { action = "getState" });
            if (Find("display-enableRefreshRate-fixture").IsEnabled)
                throw new InvalidOperationException("A cloned display offered independent refresh control.");
        }
        finally
        {
            ProbeRequestHandler = previous;
            _notice.Message = message;
            _notice.IsOpen = noticeOpen;
        }
    }

    internal static async Task<object> ProbeCardMaterialControlsAsync(SettingsWindow window)
    {
        var originalMaterial = window._media.Get("cardMaterial")?.DeepClone();
        var glassKeys = new[] { "cardGlassBlur", "cardGlassStrength", "cardGlassOpacity" };
        var originalGlass = glassKeys.ToDictionary(key => key, key => window._media.Get(key));
        var originalPage = window._currentPage;
        var originalHighContrast = window._probeCardHighContrast;
        var originalTheme = window._media.Get("toolWindowTheme")?.DeepClone();
        ElementTheme? lastTheme = null;
        void OnTheme(ElementTheme theme) => lastTheme = theme;
        window.ThemePreviewChanged += OnTheme;
        CardMicaPreviewState? lastPreview = null;
        void OnPreview(CardMicaPreviewState state) => lastPreview = state;
        window.MicaPreviewChanged += OnPreview;
        T? Find<T>(string id) where T : FrameworkElement => VisualTree.Walk(window._page, includeRoot: false).OfType<T>()
            .SingleOrDefault(element => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(element) == id);
        Slider GlassSlider(string key) => Find<Slider>("setting-" + key)
            ?? throw new InvalidOperationException($"Missing glass control {key}.");
        void CheckGlassPercent(int blur, int strength, int opacity)
        {
            Check("cardGlassBlur", "模糊度", blur);
            Check("cardGlassStrength", "材质强度", strength);
            Check("cardGlassOpacity", "不透明度", opacity);

            void Check(string key, string label, int percent)
            {
                var slider = GlassSlider(key);
                if (slider.Minimum != 0 || slider.Maximum != 100 || slider.StepFrequency != 1 ||
                    slider.Value != percent || !Equals(slider.Header, $"{label} · {percent}%"))
                    throw new InvalidOperationException($"{key} must show {percent}% on a 0–100 scale.");
            }
        }
        void CheckGlassPreview(double blur, double strength, double opacity)
        {
            if (lastPreview?.Preview is not { Material: "LiquidGlass" } preview ||
                preview.GlassBlur != blur || preview.GlassStrength != strength || preview.GlassOpacity != opacity ||
                preview != window.ActiveMicaPreview?.Preview)
                throw new InvalidOperationException("Glass preview did not preserve each draft independently.");
        }
        try
        {
            foreach (var key in glassKeys) window._media.SetNode(key, null);
            window._media.Set("toolWindowTheme", "Light");
            window.ApplyTheme();
            window.NavigateTo("quickCards");
            foreach (var id in new[] { "LiquidGlass", "Solid", "Mica" })
            {
                var picker = Find<ComboBox>("setting-cardMaterial") ?? throw new InvalidOperationException("Material picker missing.");
                picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
                window._root.UpdateLayout();
                var mica = Find<Slider>("setting-cardMicaTintOpacity");
                if (glassKeys.Any(key => IsVisible(Find<Slider>("setting-" + key)) != (id == "LiquidGlass")) ||
                    IsVisible(mica) != (id == "Mica"))
                    throw new InvalidOperationException("Material-specific controls were not disclosed correctly.");
                if (id == "LiquidGlass")
                {
                    CheckGlassPercent(35, 70, 100);
                    foreach (var (value, percent) in new[] { (0d, 0), (1d, 100) })
                    {
                        foreach (var key in glassKeys) window._media.Set(key, value);
                        window.RefreshSettingControls();
                        CheckGlassPercent(percent, percent, percent);
                    }
                    window._media.Set("cardGlassBlur", 0.456);
                    window._media.Set("cardGlassStrength", 0.234);
                    window._media.Set("cardGlassOpacity", 0.876);
                    window.RefreshSettingControls();
                    CheckGlassPercent(46, 23, 88);
                    GlassSlider("cardGlassStrength").Value = 41;
                    await window.DrainDispatcherAsync();
                    CheckGlassPreview(0.456, 0.41, 0.876);
                    GlassSlider("cardGlassOpacity").Value = 58;
                    await window.DrainDispatcherAsync();
                    CheckGlassPreview(0.456, 0.41, 0.58);
                    GlassSlider("cardGlassBlur").Value = 72;
                    await window.DrainDispatcherAsync();
                    CheckGlassPreview(0.72, 0.41, 0.58);
                    CheckGlassPercent(72, 41, 58);
                }
                if (lastPreview?.Preview?.Material != id)
                    throw new InvalidOperationException("Material selection did not reach native preview state.");
            }
            // Exercise the same dispatched accessibility callback without changing
            // the user's OS setting. Native owns the actual visual fallback.
            window._probeCardHighContrast = true;
            window.OnSettingsHighContrastChanged(window._accessibility, new object());
            await window.DrainDispatcherAsync();
            window._root.UpdateLayout();
            foreach (var key in new[] { "cardMicaTintOpacity", "cardMicaLuminosityOpacity", "cardMicaDarkTintOpacity", "cardMicaDarkLuminosityOpacity" })
                if (Find<Slider>("setting-" + key) is not { IsEnabled: false })
                    throw new InvalidOperationException("High contrast did not disable Mica tuning.");
            foreach (var id in new[] { "Solid", "LiquidGlass" })
            {
                var picker = Find<ComboBox>("setting-cardMaterial")!;
                picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
                window._root.UpdateLayout();
                if (lastPreview?.Preview?.Material != id)
                    throw new InvalidOperationException("High contrast suppressed material draft preview.");
            }
            if (glassKeys.Any(key => !GlassSlider(key).IsEnabled))
                throw new InvalidOperationException("High contrast disabled glass draft editing.");
            CheckGlassPercent(72, 41, 58);
            GlassSlider("cardGlassBlur").Value = 63;
            await window.DrainDispatcherAsync();
            CheckGlassPreview(0.63, 0.41, 0.58);

            window._media.Set("toolWindowTheme", "Dark");
            window.ApplyTheme();
            CheckGlassPercent(63, 41, 58);
            window.OnConnectionChanged(false);
            await window.DrainDispatcherAsync();
            if (!window._notice.IsOpen || window._notice.Message != DisconnectedNotice)
                throw new InvalidOperationException("A lost connection did not show the recovery notice.");
            // Simulate Media discarding previews on connection close.
            lastPreview = null;
            lastTheme = null;
            window.OnConnectionChanged(true);
            await window.DrainDispatcherAsync();
            if (window._notice.IsOpen && window._notice.Message == DisconnectedNotice)
                throw new InvalidOperationException("Reconnect left the disconnection notice on the settings page.");
            CheckGlassPreview(0.63, 0.41, 0.58);
            if (lastTheme != ElementTheme.Dark)
                throw new InvalidOperationException("Reconnect did not restore current material and theme drafts.");

            window.NavigateTo("general");
            if (lastPreview?.Preview is not null)
                throw new InvalidOperationException("Leaving material settings did not reset native preview.");
            lastPreview = null;
            window.OnConnectionChanged(true);
            await window.DrainDispatcherAsync();
            if (lastPreview?.Preview is not null || window.ActiveMicaPreview is not null)
                throw new InvalidOperationException("Reconnect outside card settings activated material preview.");
            window.NavigateTo("quickCards");
            CheckGlassPercent(63, 41, 58);
            CheckGlassPreview(0.63, 0.41, 0.58);
        }
        finally
        {
            window._probeCardHighContrast = originalHighContrast;
            window._media.SetNode("cardMaterial", originalMaterial);
            foreach (var pair in originalGlass) window._media.SetNode(pair.Key, pair.Value);
            window._media.SetNode("toolWindowTheme", originalTheme);
            window.ApplyTheme();
            window.NavigateTo(originalPage);
            window.MicaPreviewChanged -= OnPreview;
            window.ThemePreviewChanged -= OnTheme;
        }

        return new { materialSpecificControls = true, glassAdjustmentPreview = true,
            glassPercentReadback = true, sharedGlassPercentAcrossThemes = true,
            independentGlassAdjustments = true,
            highContrastDraftPreview = true, highContrastMicaDisabled = true,
            reconnectRestoresDraftAndTheme = true, leaveResetsPreview = true,
            reconnectOutsidePageDoesNotActivate = true, draftPreserved = true,
            systemHighContrastModified = false };

        static bool IsVisible(FrameworkElement? element)
        {
            if (element is null) return false;
            for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is FrameworkElement { Visibility: Visibility.Collapsed }) return false;
            return true;
        }

    }

    private Task DrainDispatcherAsync()
    {
        var completion = new TaskCompletionSource<bool>();
        if (!DispatcherQueue.TryEnqueue(() => completion.SetResult(true)))
            throw new InvalidOperationException("Probe dispatcher is unavailable.");
        return completion.Task;
    }
}
