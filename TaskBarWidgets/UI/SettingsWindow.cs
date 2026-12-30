using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TaskBarWidgets.Contracts;
using TaskBarWidgets.UI.Cards;
using TaskBarWidgets.UI.Settings;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace TaskBarWidgets.UI;

public sealed partial class SettingsWindow : Window
{
    private readonly UiConnection _connection;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SettingsDraft _native = new();
    private readonly SettingsDraft _media = new();
    private readonly Grid _root = new();
    private readonly VividMicaBackdrop _cardMicaPreviewBackdrop = new();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibility = new();
    private bool _highContrastSubscriptionAttempted, _highContrastSubscribed;
    private readonly Grid _titleBar = new() { Height = 48, Tag = "settings-title-bar" };
    private readonly TextBlock _titleBarText = new() { FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image _titleBarIcon = new() { Width = 16, Height = 16, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
    private JsonObject _schema = new();
    private readonly NavigationView _navigation = new() { IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, PaneDisplayMode = NavigationViewPaneDisplayMode.Auto, OpenPaneLength = 224 };
    private readonly SplitView _split = new() { PanePlacement = SplitViewPanePlacement.Right, DisplayMode = SplitViewDisplayMode.Overlay, OpenPaneLength = 352, Tag = "settings-split" };
    private readonly StackPanel _page = new() { Spacing = 14, Margin = new Thickness(24, 10, 24, 28), Tag = "settings-content" };
    private readonly StackPanel _properties = new() { Spacing = 12, Margin = new Thickness(20) };
    private readonly TextBlock _heading = new() { FontSize = 25, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Tag = "settings-heading", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly InfoBar _notice = new() { IsOpen = true, IsClosable = false, Message = "正在读取设置…" };
    private readonly TextBlock _saveStatus = UiThemeStyles.Apply(new TextBlock { Text = "正在连接…", FontSize = 12,
        Tag = "settings-save-status", VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right,
        TextWrapping = TextWrapping.Wrap }, "CardTextSecondary");
    private readonly FontIcon _saveIndicator = UiThemeStyles.Apply(new FontIcon { FontSize = 13,
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed }, "SettingsStatusIcon");
    private ModuleLayout? _layout;
    private StackPanel? _preview;
    private ScrollViewer? _pageScroll;
    private string _currentPage = "taskbar";
    private bool _busy;
    private bool _loaded;
    private bool _shutdown;
    private bool _closed;
    private bool _closeDialogOpen;
    private bool _micaPreviewActive;
    private bool _micaPreviewQueued;
    private bool _updatingNavigationSelection;
    private bool _offsetEntryPending;
    private int _pageGeneration;
    private CardMicaTuning _pendingMicaPreview;
    internal Func<string, JsonNode?, Task<JsonObject>>? ProbeRequestHandler;
    internal int PageRenderCount { get; private set; }
    internal void ProbeRenderPage() => RenderPage();
    public event Action? Dismissed;
    internal event Action<ElementTheme>? ThemePreviewChanged;
    internal event Action<CardMicaPreviewState>? MicaPreviewChanged;
    internal ElementTheme? ThemePreview => _loaded ? _root.RequestedTheme : null;
    internal CardMicaTuning DraftCardMicaTuning => ReadCardMicaTuning(
        key => _media.Number(key, DefaultMicaValue(key)));
    internal CardMicaTuning CommittedCardMicaTuning => ReadCardMicaTuning(
        key => _media.SavedNumber(key, DefaultMicaValue(key)));
    internal bool DraftCardMicaVivid => _media.Bool("cardMicaVivid", CardMaterialRules.DefaultVivid);
    internal bool CommittedCardMicaVivid => _media.GetSaved("cardMicaVivid") is JsonValue saved &&
        saved.TryGetValue<bool>(out var vivid) ? vivid : CardMaterialRules.DefaultVivid;
    internal string DraftCardMaterial => CardMaterialRules.NormalizeMaterial(
        _media.Text("cardMaterial", CardMaterialRules.DefaultMaterial));
    internal double DraftCardGlassBlur => ReadMaterialValue("cardGlassBlur");
    internal double DraftCardGlassStrength => ReadMaterialValue("cardGlassStrength");
    internal double DraftCardGlassOpacity => ReadMaterialValue("cardGlassOpacity");
    internal bool CanPreviewCardMaterial => _loaded && !_closed && _currentPage == "quickCards";
    private bool? _probeCardHighContrast;
    private bool CardHighContrast => _probeCardHighContrast ?? _accessibility.HighContrast;
    internal bool UsesVividSettingsBackdrop => _cardMicaPreviewBackdrop.Custom;
    private CardMicaAppearance DraftCardMicaAppearance(CardMicaTuning tuning) => new(
        DraftCardMicaVivid, tuning, DraftCardMaterial,
        DraftCardGlassBlur, DraftCardGlassStrength, DraftCardGlassOpacity);
    private CardMicaAppearance CommittedCardMicaAppearance => new(
        CommittedCardMicaVivid, CommittedCardMicaTuning,
        CardMaterialRules.NormalizeMaterial(_media.GetSaved("cardMaterial")?.ToString()),
        ReadMaterialValue("cardGlassBlur", saved: true),
        ReadMaterialValue("cardGlassStrength", saved: true),
        ReadMaterialValue("cardGlassOpacity", saved: true));
    internal CardMicaPreviewState? ActiveMicaPreview => _micaPreviewActive
        ? new(CommittedCardMicaAppearance, DraftCardMicaAppearance(DraftCardMicaTuning)) : null;
    internal CardMicaTuning SettingsMicaTuning => _cardMicaPreviewBackdrop.Tuning;
    internal bool UsesWinUiTitleBar => AppWindow.TitleBar.ExtendsContentIntoTitleBar && ReferenceEquals(Content, _root);
    internal double TitleBarHeight => _titleBar.ActualHeight;

    public SettingsWindow(UiConnection connection)
    {
        _connection = connection;
        Title = "TaskBarWidgets — 设置";
        WindowIcon.Apply(this);
        InitializeTitleBar();
        // WinUI can invalidate another window's backdrop state when SystemBackdrop
        // is exchanged on a visible settings window. Assign one backdrop for the
        // lifetime of this reused HWND and preview by updating its controller.
        SystemBackdrop = _cardMicaPreviewBackdrop;
        _cardMicaPreviewBackdrop.StatusChanged += OnMicaStatusChanged;
        _navigation.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("ms-appx:///Resources/SettingsNavigationResources.xaml") });
        if (_cardMicaPreviewBackdrop.NeedsSolidFallback) UiThemeStyles.Apply(_root, "MicaFallbackRoot");
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            _page.ChildrenTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection { new Microsoft.UI.Xaml.Media.Animation.EntranceThemeTransition { IsStaggeringEnabled = false } };
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1180, 820));
        var pages = new (string Id, string Label, string Glyph)[] {
            ("taskbar", "任务栏与布局", "\uE950"), ("statusRing", "状态环", "\uEA3A"), ("quickCards", "快捷卡片", "\uE8A9"), ("hardware", "硬件与网络", "\uE7F4"),
            ("sources", "播放源", "\uE8D6"), ("lyricsGroup", "歌词", "\uE8D2"),
            ("general", "常规", "\uE713"), ("about", "关于", "\uE946") };
        foreach (var page in pages)
        {
            var item = new NavigationViewItem { Content = page.Label, Tag = page.Id, Icon = new FontIcon { Glyph = page.Glyph } };
            if (page.Id == "lyricsGroup")
            {
                item.SelectsOnInvoked = false;
                foreach (var child in new[] { ("lyrics", "显示与行为"), ("displayArea", "布局与样式"),
                    ("lyricDiagnostics", "歌词匹配"), ("trackOffsets", "单曲偏移"), ("advanced", "诊断与维护") })
                    item.MenuItems.Add(new NavigationViewItem { Content = child.Item2, Tag = child.Item1 });
            }
            if (page.Id == "quickCards")
            {
                item.SelectsOnInvoked = false;
                foreach (var child in new[] { ("quickCards", "卡片与顺序"), ("quickCardsWeather", "天气"), ("quickCardsDisplay", "显示器控制"), ("peripheralBattery", "外设电量"), ("aiUsage", "AI 用量") })
                    item.MenuItems.Add(new NavigationViewItem { Content = child.Item2, Tag = child.Item1 });
            }
            _navigation.MenuItems.Add(item);
        }
        _navigation.SelectionChanged += (_, args) => {
            if (_updatingNavigationSelection) return;
            if (args.SelectedItem is NavigationViewItem item && item.Tag is string id)
                EnterPage(id, explicitEntry: true);
        };
        InitializeSettingsSync();
        var body = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "settings-page-viewport" };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var chrome = new Grid { MaxWidth = 1088, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "settings-page-chrome" };
        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        chrome.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { ColumnSpacing = 14, MinHeight = 40 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var status = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AutomationProperties.SetHeadingLevel(_heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        AutomationProperties.SetLiveSetting(_saveStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetAccessibilityView(_saveIndicator, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        status.Children.Add(_saveIndicator);
        Grid.SetColumn(_saveStatus, 1); status.Children.Add(_saveStatus);
        Grid.SetColumn(_retrySync, 2); status.Children.Add(_retrySync);
        header.Children.Add(_heading);
        Grid.SetColumn(status, 1); header.Children.Add(status);
        // Minimal navigation overlays the top-left corner with its menu button.
        void UpdateNavigationInset(NavigationViewDisplayMode mode) =>
            header.Margin = mode == NavigationViewDisplayMode.Minimal
                ? new Thickness(54, 0, 18, 4) : new Thickness(24, 12, 18, 4);
        _navigation.DisplayModeChanged += (_, args) => UpdateNavigationInset(args.DisplayMode);
        UpdateNavigationInset(_navigation.DisplayMode);
        chrome.Children.Add(header);
        _notice.Margin = new Thickness(24, 6, 24, 4); Grid.SetRow(_notice, 1); chrome.Children.Add(_notice);
        body.Children.Add(chrome);

        var pageHost = new Grid { MaxWidth = 1088, Tag = "settings-content-host" };
        pageHost.Children.Add(_page);
        var scroll = new ScrollViewer
        {
            Content = pageHost,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Tag = "settings-page-scroll"
        };
        // ScrollViewer measures its content unconstrained on the scrolling axis.
        // Give the host the actual viewport width so MaxWidth only caps the
        // content and its Grid alignment can center it at every window size.
        void ResizeContentHost(double viewportWidth)
        {
            if (double.IsFinite(viewportWidth) && viewportWidth > 0)
                pageHost.Width = viewportWidth;
        }
        scroll.SizeChanged += (_, _) => ResizeContentHost(scroll.ViewportWidth);
        scroll.ViewChanged += (_, _) => ResizeContentHost(scroll.ViewportWidth);
        _pageScroll = scroll;
        Grid.SetRow(scroll, 1); body.Children.Add(scroll);
        _split.Content = body;
        _split.Pane = UiThemeStyles.Apply(new ScrollViewer { Content = _properties, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, "SettingsPane");
        _navigation.Content = _split;
        Content = _root;
        InitializeModuleGestures();
        _root.ActualThemeChanged += OnRootThemeChanged;
        _root.Loaded += OnRootLoaded;
        Activated += (_, args) => {
            if (_closed) return;
            UpdateTitleBarTheme();
            if (args.WindowActivationState != WindowActivationState.Deactivated) QueueSettingsSync(read: true);
        };
        _navigation.Loaded += async (_, _) => {
            SelectNavigationItem(NavigationPages().FirstOrDefault(item => (string)item.Tag == _currentPage));
            if (!_loaded && _connection.IsConnected) await FlushSettingsAsync();
        };
        _connection.ConnectionChanged += OnConnectionChanged;
        AppWindow.Closing += (_, args) => {
            CancelReorder();
            if (_shutdown || _closed) return;
            args.Cancel = true;
            CloseDeferred();
        };
        Closed += (_, _) => {
            _closed = true;
            _root.ActualThemeChanged -= OnRootThemeChanged;
            _root.Loaded -= OnRootLoaded;
            DeactivateCardMicaPreview();
            _settingsSyncTimer?.Stop();
            _settingReadbacks.Clear();
            _conditionalFields.Clear();
            _storageStatus = null;
            LeaveAiUsagePage();
            LeaveDisplayControlPage();
            LeavePeripheralBatteryPage();
            _cardMicaPreviewBackdrop.StatusChanged -= OnMicaStatusChanged;
            CancelWeatherPage();
            _lifetime.Cancel();
            _connection.ConnectionChanged -= OnConnectionChanged;
            UnsubscribeSettingsHighContrast();
            _lifetime.Dispose();
        };
        ShowPage("taskbar");
    }

    private void InitializeTitleBar()
    {
        var titleBar = AppWindow.TitleBar;
        if (!AppWindowTitleBar.IsCustomizationSupported())
            throw new InvalidOperationException("This Windows version does not support the WinUI title bar.");

        ExtendsContentIntoTitleBar = true;
        titleBar.ExtendsContentIntoTitleBar = true;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;

        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _titleBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        _titleBar.VerticalAlignment = VerticalAlignment.Stretch;
        _titleBar.Margin = new Thickness(0);
        Grid.SetRow(_navigation, 1);
        _titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var identity = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(18, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleBarIcon.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "TaskBarWidgets.ico")));
        identity.Children.Add(_titleBarIcon);
        _titleBarText.Text = Title;
        identity.Children.Add(_titleBarText);
        _titleBar.Children.Add(identity);
        _titleBar.Loaded += (_, _) => SetTitleBar(_titleBar);
    }

    public void NavigateTo(string page) => ShowPage(page);
    private IEnumerable<NavigationViewItem> NavigationPages() => _navigation.MenuItems.OfType<NavigationViewItem>()
        .SelectMany(item => item.MenuItems.Count == 0 ? new[] { item } : item.MenuItems.OfType<NavigationViewItem>());
    public void ShowPage(string? page)
    {
        if (page is "audio" or "shortcuts") page = "general";
        if (page is "weather") page = "quickCardsWeather";
        if (page is "display" or "powerDisplay") page = "quickCardsDisplay";
        var item = NavigationPages().FirstOrDefault(item => (string)item.Tag == page)
            ?? NavigationPages().First();
        foreach (var parent in _navigation.MenuItems.OfType<NavigationViewItem>())
            if (parent.MenuItems.Contains(item)) parent.IsExpanded = true;
        if (_navigation.IsLoaded) SelectNavigationItem(item);
        EnterPage((string)item.Tag, explicitEntry: true);
        _split.IsPaneOpen = false;
    }

    private void SelectNavigationItem(NavigationViewItem? item)
    {
        if (item is null) return;
        _updatingNavigationSelection = true;
        try { _navigation.SelectedItem = item; }
        finally { _updatingNavigationSelection = false; }
    }

    private void EnterPage(string page, bool explicitEntry)
    {
        if ((_aiUsageMutating || _weatherPage?.Committing == true) && page != _currentPage)
        {
            SelectNavigationItem(NavigationPages().FirstOrDefault(item => (string)item.Tag == _currentPage));
            ShowNotice("正在保存，请稍后切换页面。", InfoBarSeverity.Informational);
            return;
        }
        if (_currentPage == "trackOffsets" && page != "trackOffsets")
            LeaveOffsetsPage();
        if (page != "trackOffsets")
            CancelPendingOffsetEntry();
        if (_currentPage != page) _peripheralPage = null;
        _currentPage = page;
        _pageGeneration++;
        RenderPage();
        if (!explicitEntry || page != "trackOffsets") return;
        if (_loaded) BeginOffsetsPageEntry(_pageGeneration);
        else _offsetEntryPending = true;
    }

    private void CompletePendingOffsetsEntry()
    {
        if (!_offsetEntryPending) return;
        if (_currentPage != "trackOffsets") { CancelPendingOffsetEntry(); return; }
        if (!_loaded) return;
        _offsetEntryPending = false;
        BeginOffsetsPageEntry(_pageGeneration);
    }

    private void CancelPendingOffsetEntry() => _offsetEntryPending = false;

    public void Shutdown() { _shutdown = true; Close(); }
    private void CloseDeferred() => BeginCloseConfirmation();
    private async void BeginCloseConfirmation()
    {
        try { await CloseWithPendingChangesAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed) ShowError(error.Message);
        }
    }
    private async Task CloseWithPendingChangesAsync()
    {
        if (_closeDialogOpen) return;
        _closeDialogOpen = true;
        try
        {
            // Commit text/number editors before draining the debounced write.
            _navigation.Focus(FocusState.Programmatic);
            await Task.Yield();
            _settingsSyncTimer?.Stop();
            await _settingsSyncTask;
            await FlushSettingsAsync();
            if (_busy || _aiUsageMutating || _weatherPage is { Committing: true })
            {
                ShowNotice("正在保存，请稍后关闭。", InfoBarSeverity.Informational);
                return;
            }
            if (_native.Pending.Count + _media.Pending.Count == 0 && !HasWeatherDraft())
            {
                CloseConfirmed();
                return;
            }
            if (_root.XamlRoot is null) return;
            var dialog = new ContentDialog
            {
                XamlRoot = _root.XamlRoot,
                RequestedTheme = _root.RequestedTheme,
                Title = "部分设置尚未保存",
                Content = "请继续编辑以重试保存或完成连接验证，也可以放弃这些更改。",
                SecondaryButtonText = "放弃并关闭",
                CloseButtonText = "继续编辑",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Secondary) return;
            if (_busy || _aiUsageMutating || _weatherPage is { Committing: true }) return;
            _native.Pending.Clear(); _media.Pending.Clear();
            CloseConfirmed();
        }
        finally { _closeDialogOpen = false; }
    }
    private void CloseConfirmed()
    {
        CancelWeatherPage();
        CancelReorder();
        DeactivateCardMicaPreview();
        _shutdown = true; // Bypass only the already-completed close confirmation.
        Dismissed?.Invoke();
        Close();
    }
    internal void LoadValidationData(JsonObject native, JsonObject media)
    {
        _settingsSyncEnabled = false; // Component probes explicitly opt into timers when testing autosave.
        SetNativeReadback(native); _media.Readback(MediaValues(media)); _loaded = true;
        _notice.IsOpen = false; ApplyTheme(); RenderPage(); CompletePendingOffsetsEntry(); UpdateSaveStatus();
    }
    internal void OpenModuleProperties(string id) => OpenModule(id);
    private const string DisconnectedNotice = "主程序连接已断开；更改将在连接恢复后自动保存。";
    private void OnConnectionChanged(bool connected)
    {
        var version = Interlocked.Increment(ref _peripheralConnectionVersion);
        DispatcherQueue.TryEnqueue(async () => {
            if (_closed || version != _peripheralConnectionVersion) return;
            PeripheralConnectionChanged(connected);
            if (!connected) { ShowError(DisconnectedNotice); return; }
            if (_notice.Message == DisconnectedNotice) _notice.IsOpen = false;
            if (!_loaded) await FlushSettingsAsync();
            else
            {
                // Media clears previews on disconnect. Re-send current drafts,
                // without reloading over edits made while disconnected.
                ApplyTheme();
                UpdateCardMicaPreviewSurface();
                QueueSettingsSync(read: true);
            }
        });
    }
    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) ShowError(error.Message); }
    }
    private async Task<JsonObject> RequestAsync(string action, object? payload = null)
    {
        if (ProbeRequestHandler is not null)
            return await ProbeRequestHandler(action, System.Text.Json.JsonSerializer.SerializeToNode(payload));
        var result = await _connection.RequestAsync(action, payload, _lifetime.Token);
        return JsonNode.Parse(result.GetRawText()) as JsonObject ?? new JsonObject();
    }
    private async Task ReloadAsync()
    {
        if (_busy || _aiUsageMutating || _weatherPage?.Committing == true) return;
        _busy = true;
        var initial = !_loaded;
        if (initial) UpdateSaveStatus();
        var nativeRevision = _native.Capture(); var mediaRevision = _media.Capture();
        try
        {
            var native = await RequestAsync("getNativeSettings");
            var media = await RequestAsync("getMediaSettings");
            if (initial) await LoadFontsAsync();
            SetNativeReadback(native, nativeRevision, preservePending: true);
            _media.Readback(MediaValues(media), mediaRevision, preservePending: true);
            _loaded = true; ApplyTheme(); RefreshCardMicaAfterReadback();
            if (initial) { RenderPage(); CompletePendingOffsetsEntry(); }
            else RefreshSettingControls();
            _notice.IsOpen = false;
        }
        finally { _busy = false; UpdateSaveStatus(); }
        if (_weatherPage is { Committing: false, Searching: false } page)
        {
            page.HasStatus = false;
            await ReadWeatherStatusAsync(page);
        }
    }
    private void SetNativeReadback(JsonObject schema, SettingsDraft.SaveSnapshot? saved = null, bool preservePending = false)
    {
        if (schema["fields"] is not JsonArray fields || schema["groups"] is not JsonArray) throw new InvalidDataException("主程序没有返回完整的监测设置。");
        _schema = schema;
        _nativeSchemaVersion++;
        _native.Readback(fields.OfType<JsonObject>().Select(field => new KeyValuePair<string, JsonNode?>(Text(field["key"]), field["value"])), saved, preservePending);
        var modules = fields.OfType<JsonObject>().Where(field => Text(field["key"]).StartsWith("items.") && Text(field["key"]).EndsWith(".label"))
            .Select(field => new DisplayModule(Text(field["itemId"], Text(field["key"]).Split('.')[1]), Text(field["itemName"], Text(field["label"])), Text(field["sampleValue"], "42"),
                field["doubleLineExclusive"]?.ToString() == "true", field["batterySource"]?.ToString(), field["batteryPresent"]?.ToString() == "true")).ToList();
        _layout = new ModuleLayout(_native, modules);
    }
    private async Task SaveAsync()
    {
        if (_busy || _aiUsageMutating || !_loaded || _weatherPage is { Committing: true } or { Searching: true } or { LoadingStatus: true }) return;
        if (_weatherPage is { } weather && !WeatherCredentialsPending(weather) &&
            (weather.SelectedCity is not null || CanSwitchWeatherProvider(weather)) && !await SaveWeatherDraftAsync(weather))
        {
            _syncFailed = true;
            return;
        }
        if (_native.Pending.Count + _media.Pending.Count == 0) { UpdateSaveStatus(); return; }
        if (_pointerReorder?.IsActive == true) return;
        _busy = true; UpdateSaveStatus();
        var native = _native.Capture(); var media = _media.Capture();
        try {
            if (native.Values.Count > 0) {
                if (native.Values.ContainsKey("taskbar.horizontal_arrange") || native.Values.Keys.Any(key => key.StartsWith("items.") && (key.EndsWith(".show") || key.EndsWith(".row") || key.EndsWith(".order")))) _layout?.IncludeWholeLayout(native.Values);
                SetNativeReadback(await RequestAsync("applyNativeSettings", native.Values), native);
            }
            if (media.Values.Count > 0)
            {
                var reply = await RequestAsync("applyMediaSettings", media.Values);
                // The periodic inventory poll can lag this write. Read only the published
                // snapshot before retiring edits, so a proven merge uses the usual replay.
                if (_media.NeedsPeripheralAliasCheck(media, reply))
                    _media.SetPeripheralAliases(await RequestAsync("getPeripheralBatteries"));
                _media.Readback(MediaValues(reply), media);
            }
            ApplyTheme();
            if (media.Values.ContainsKey("cardMaterial") || media.Values.ContainsKey("cardGlassBlur") ||
                media.Values.ContainsKey("cardGlassStrength") || media.Values.ContainsKey("cardGlassOpacity") ||
                media.Values.ContainsKey("cardMicaVivid") ||
                media.Values.ContainsKey("cardMicaTintOpacity") ||
                media.Values.ContainsKey("cardMicaLuminosityOpacity") ||
                media.Values.ContainsKey("cardMicaDarkTintOpacity") ||
                media.Values.ContainsKey("cardMicaDarkLuminosityOpacity"))
                RefreshCardMicaAfterReadback();
            _notice.IsOpen = false;
        }
        finally {
            _busy = false;
            RefreshSettingControls();
            UpdateSaveStatus();
        }
    }
    private void ApplyTheme()
    {
        // Mica, popup targets and the sibling drag overlay share one theme root.
        _root.RequestedTheme = UiThemeStyles.ParseTheme(_media.Text("toolWindowTheme"));
        if (_loaded) ThemePreviewChanged?.Invoke(_root.RequestedTheme);
        UpdateTitleBarTheme();
    }

    internal void PreviewCardMica(CardMicaTuning tuning)
    {
        if (!CanPreviewCardMaterial) return;
        _pendingMicaPreview = tuning;
        if (_micaPreviewQueued) return;
        _micaPreviewQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            _micaPreviewQueued = false;
            if (!CanPreviewCardMaterial || !_micaPreviewActive)
            {
                DeactivateCardMicaPreview();
                return;
            }
            // Reload/discard can replace the draft while an edit is queued.
            // The draft is authoritative; never turn the preview off in that case.
            var tuning = _pendingMicaPreview.Matches(DraftCardMicaTuning)
                ? _pendingMicaPreview
                : DraftCardMicaTuning;
            ApplyCardMicaPreview(tuning);
        }))
        {
            _micaPreviewQueued = false;
        }
    }

    private void UpdateCardMicaPreviewSurface()
    {
        if (!CanPreviewCardMaterial)
        {
            DeactivateCardMicaPreview();
            return;
        }
        ApplyCardMicaPreview(DraftCardMicaTuning);
    }

    private void ApplyCardMicaPreview(CardMicaTuning tuning)
    {
        var appearance = DraftCardMicaAppearance(tuning);
        _cardMicaPreviewBackdrop.UpdateAppearance(appearance.Material == "Mica" ? appearance : CardMicaAppearance.Default);
        _micaPreviewActive = true;
        MicaPreviewChanged?.Invoke(new CardMicaPreviewState(CommittedCardMicaAppearance, appearance));
        UpdateMicaStatus();
    }

    private void ActivateCardMicaPreview(CardMicaTuning tuning)
    {
        _cardMicaPreviewBackdrop.UpdateAppearance(DraftCardMaterial == "Mica" ? new(DraftCardMicaVivid, tuning) : CardMicaAppearance.Default);
        _micaPreviewActive = true;
    }

    private void DeactivateCardMicaPreview()
    {
        _micaPreviewQueued = false;
        var committed = CommittedCardMicaAppearance;
        _cardMicaPreviewBackdrop.UpdateAppearance(committed.Material == "Mica" ? committed : CardMicaAppearance.Default);
        if (!_micaPreviewActive) return;
        _micaPreviewActive = false;
        MicaPreviewChanged?.Invoke(new CardMicaPreviewState(committed, null));
    }

    private void RefreshCardMicaAfterReadback()
    {
        if (CanPreviewCardMaterial)
        {
            ApplyCardMicaPreview(DraftCardMicaTuning);
            return;
        }
        var committed = CommittedCardMicaAppearance;
        _cardMicaPreviewBackdrop.UpdateAppearance(committed.Material == "Mica" ? committed : CardMicaAppearance.Default);
        _micaPreviewActive = false;
        MicaPreviewChanged?.Invoke(new CardMicaPreviewState(committed, null));
    }

    private void OnMicaStatusChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed) return;
        if (_cardMicaPreviewBackdrop.NeedsSolidFallback) UiThemeStyles.Apply(_root, "MicaFallbackRoot");
        else _root.ClearValue(FrameworkElement.StyleProperty);
        UpdateMicaStatus();
    });

    private static CardMicaTuning ReadCardMicaTuning(Func<string, double> read) =>
        new CardMicaTuning(
            read("cardMicaTintOpacity"),
            read("cardMicaLuminosityOpacity"),
            read("cardMicaDarkTintOpacity"),
            read("cardMicaDarkLuminosityOpacity")).Normalized();

    private double ReadMaterialValue(string key, bool saved = false)
    {
        var fallback = key switch
        {
            "cardGlassBlur" => CardMaterialRules.DefaultGlassBlur,
            "cardGlassStrength" => CardMaterialRules.DefaultGlassStrength,
            "cardGlassOpacity" => CardMaterialRules.DefaultGlassOpacity,
            _ => DefaultMicaValue(key)
        };
        var value = saved ? _media.SavedNumber(key, fallback) : _media.Number(key, fallback);
        return CardMaterialRules.NormalizeOpacity(value, fallback);
    }

    private static double DefaultMicaValue(string key) => key switch
    {
        "cardMicaTintOpacity" => CardMaterialRules.DefaultLightTintOpacity,
        "cardMicaLuminosityOpacity" => CardMaterialRules.DefaultLightLuminosityOpacity,
        "cardMicaDarkTintOpacity" => CardMaterialRules.DefaultDarkTintOpacity,
        "cardMicaDarkLuminosityOpacity" => CardMaterialRules.DefaultDarkLuminosityOpacity,
        _ => 0
    };

    private void OnRootLoaded(object sender, RoutedEventArgs args)
    {
        if (_closed || _shutdown) return;
        TrySubscribeSettingsHighContrast();
        UpdateTitleBarTheme();
    }

    private void OnRootThemeChanged(FrameworkElement sender, object args)
    {
        if (_closed || _shutdown) return;
        UpdateTitleBarTheme();
        UpdateMicaStatus();
    }

    private void UpdateTitleBarTheme()
    {
        // An in-flight settings readback may finish after the window has closed.
        if (_closed || _shutdown) return;
        var titleBar = AppWindow.TitleBar;
        var contrast = _accessibility.HighContrast;
        var dark = _root.ActualTheme == ElementTheme.Dark;
        // The title area is part of the Mica surface. Keep the caption buttons'
        // hit targets transparent so only the glyphs and their hover fill show.
        Color? foreground = contrast ? null : dark ? Colors.White : Colors.Black;
        titleBar.ForegroundColor = titleBar.ButtonForegroundColor = foreground;
        titleBar.BackgroundColor = titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.InactiveBackgroundColor = titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.InactiveForegroundColor = titleBar.ButtonInactiveForegroundColor = contrast ? null : dark ? Color.FromArgb(255, 160, 160, 160) : Color.FromArgb(255, 96, 96, 96);
        titleBar.ButtonHoverBackgroundColor = contrast ? null : dark ? Color.FromArgb(255, 55, 55, 55) : Color.FromArgb(255, 224, 224, 224);
        titleBar.ButtonPressedBackgroundColor = contrast ? null : dark ? Color.FromArgb(255, 48, 48, 48) : Color.FromArgb(255, 210, 210, 210);
        titleBar.ButtonHoverForegroundColor = titleBar.ButtonPressedForegroundColor = foreground;
    }
    private void OnSettingsHighContrastChanged(Windows.UI.ViewManagement.AccessibilitySettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            UpdateTitleBarTheme();
            if (_currentPage is "quickCards" or "statusRing") RenderPage();
            else UpdateCardMicaPreviewSurface();
        });
    private void TrySubscribeSettingsHighContrast()
    {
        if (_closed || _highContrastSubscriptionAttempted) return;
        _highContrastSubscriptionAttempted = true;
        try { _accessibility.HighContrastChanged += OnSettingsHighContrastChanged; _highContrastSubscribed = true; }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or NotSupportedException or NotImplementedException)
        {
            // Some unpackaged desktop hosts expose HighContrast but cannot add
            // its WinRT event (ERROR_NOT_FOUND). Loaded, activation and actual
            // theme changes still refresh chrome; XAML ThemeResource stays live.
        }
    }
    private void UnsubscribeSettingsHighContrast()
    {
        if (!_highContrastSubscribed) return;
        _highContrastSubscribed = false;
        try { _accessibility.HighContrastChanged -= OnSettingsHighContrastChanged; }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or NotSupportedException or NotImplementedException) { }
    }
    private T ThemeFlyout<T>(T flyout) where T : FlyoutBase
    {
        flyout.Opening += (_, _) => {
            // Flyout presenters live in a popup, outside the settings visual root.
            var type = flyout is MenuFlyout ? typeof(MenuFlyoutPresenter) : typeof(FlyoutPresenter);
            var style = new Style(type) { BasedOn = (Style)Application.Current.Resources["Default" + type.Name + "Style"] };
            style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, _root.RequestedTheme));
            if (flyout is MenuFlyout menu) menu.MenuFlyoutPresenterStyle = style;
            else if (flyout is Flyout content) content.FlyoutPresenterStyle = style;
        };
        return flyout;
    }
    private void ShowError(string message) { _notice.Message = message; _notice.Severity = InfoBarSeverity.Error; _notice.IsOpen = true; }
    private void ShowNotice(string message, InfoBarSeverity severity) { _notice.Message = message; _notice.Severity = severity; _notice.IsOpen = true; }
    private bool CanSaveSettings => !_busy && !_aiUsageMutating && _loaded &&
        _weatherPage is not { Committing: true } and not { Searching: true } and not { LoadingStatus: true } &&
        (_native.Pending.Count + _media.Pending.Count > 0 || HasWeatherDraft());
    private void UpdateSaveStatus()
    {
        var pending = _native.HasSavableEdits || _media.Pending.Count > 0;
        var empty = _loaded && _layout is not null && !_native.Bool("taskbar.status_ring") && !_layout.Modules.Any(module => _layout.Enabled(module.Id));
        _retrySync.Visibility = _syncFailed ? Visibility.Visible : Visibility.Collapsed;
        _retrySync.IsEnabled = !_busy && !_aiUsageMutating && _weatherPage is not { Committing: true };
        if (_busy || _aiUsageMutating || _weatherPage?.Committing == true) SetHeaderStatus("正在同步…", "\uE895");
        else if (_syncFailed) SetHeaderStatus("未保存", "\uE7BA");
        else if (empty) SetHeaderStatus("请至少保留一个显示模块", "\uE7BA");
        else if (pending) SetHeaderStatus("等待自动保存…", "\uE823");
        else if (_native.HasMissingModuleEdits) SetHeaderStatus("等待外设重新连接", "\uE823");
        else if (HasWeatherDraft()) SetHeaderStatus("请选择城市或验证连接", "\uE823");
        else SetHeaderStatus("已自动保存", "\uE73E");
        if (_weatherPage is not null) UpdateWeatherButtons(_weatherPage);
    }
    private void SetHeaderStatus(string text, string? glyph = null)
    {
        if (_saveStatus.Text != text) _saveStatus.Text = text;
        _saveIndicator.Visibility = glyph is null ? Visibility.Collapsed : Visibility.Visible;
        if (glyph is not null) _saveIndicator.Glyph = glyph;
    }
    private void Changed(bool layoutChanged = false)
    {
        if (_refreshingControls) return;
        if (_notice.Severity == InfoBarSeverity.Success) _notice.IsOpen = false;
        _syncFailed = false;
        UpdateSaveStatus();
        if (layoutChanged) RefreshSettingControls();
        else { RefreshConditionalFields(); RenderPreview(); }
        QueueSettingsSync();
    }
    private void RenderPage()
    {
        if (_refreshingControls) return;
        UpdatePeripheralSampling();
        // Global Apply/readback must retain live AI forms, including write-only
        // credentials and selected service-account contents, only in memory.
        if (_loaded && _currentPage == "aiUsage" && _aiUsageCancellation is not null) return;
        LeaveAiUsagePage();
        LeaveDisplayControlPage();
        if (_loaded && _currentPage == "peripheralBattery" && _peripheralPage is { } peripheral)
        {
            UpdatePeripheralControls(peripheral);
            UpdatePeripheralRows(peripheral);
            return;
        }
        PageRenderCount++;
        _settingReadbacks.Clear();
        _conditionalFields.Clear();
        _storageStatus = null;
        CancelReorder();
        if (_currentPage != "quickCardsWeather") CancelWeatherPage();
        if (_currentPage != "peripheralBattery") _peripheralPage = null;
        _ringDevicesChanged = null;
        _moduleDropTargets.Clear();
        _previewFrame = null;
        _cardOrderCells.Clear();
        _micaStatus = null;
        _quickCardDisabledWarning = null;
        _sourceRows.Clear();
        _sourceOrderSurface = null;
        _page.Children.Clear(); _preview = null; _split.IsPaneOpen = false;
        _heading.Text = NavigationPages().FirstOrDefault(item => (string)item.Tag == _currentPage)?.Content?.ToString() ?? "设置";
        UpdateCardMicaPreviewSurface();
        if (!_loaded) { _page.Children.Add(Copy("连接主程序后即可读取设置。")); return; }
        if (_currentPage == "taskbar") RenderTaskbar();
        else if (_currentPage == "statusRing") RenderStatusRing();
        else if (_currentPage is "quickCards" or "quickCardsWeather") RenderQuickCards();
        else if (_currentPage == "peripheralBattery") RenderPeripheralBattery();
        else if (_currentPage == "aiUsage") RenderAiUsage();
        else if (_currentPage == "quickCardsDisplay") RenderDisplayControl();
        else if (_currentPage is "hardware" or "general") { RenderNativeGroups(_currentPage); if (_currentPage == "general") RenderGeneral(); }
        else RenderMediaPage(_currentPage);
    }
    private void RenderNativeGroups(string page)
    {
        var groups = ((_schema["groups"] as JsonArray)?.OfType<JsonObject>() ?? []).Where(group => Text(group["page"]) == page && Text(group["id"]) != "items").OrderBy(group => Text(group["id"]) == "appearance" ? 0 : 1);
        foreach (var group in groups) {
            var fields = NativeFields().Where(field => Text(field["group"]) == Text(group["id"]) && Text(field["key"]) is not ("taskbar.horizontal_arrange" or "taskbar.status_ring")).ToList();
            if (fields.Count == 0) continue;
            if (Text(group["id"]) == "network") { RenderNetworkGroup(fields); continue; }
            if (Text(group["id"]) == "appearance") { RenderAppearanceGroup(fields); continue; }
            if (Text(group["id"]) == "doubleClick") { RenderTaskbarDoubleClick(fields); continue; }
            var restartGroup = fields.All(field => field["restartRequired"]?.ToString() == "true");
            var content = Section(Text(group["label"]), restartGroup ? "本组设置重启应用后生效。" : null);
            content.Children.Add(ResponsiveFields(fields.Select(field => FieldEditor(field, _native, groupRestartHint: restartGroup))));
        }
    }
    private IEnumerable<JsonObject> NativeFields() => (_schema["fields"] as JsonArray)?.OfType<JsonObject>() ?? [];
    private FrameworkElement FieldEditor(JsonObject field, SettingsDraft draft, Action? after = null, bool groupRestartHint = false)
    {
        var key = Text(field["key"]); var label = Text(field["label"]); var type = Text(field["type"]);
        void Change(object? value) { if (_refreshingControls) return; draft.Set(key, value); Changed(); after?.Invoke(); if (key == "taskbar.horizontal_arrange") RenderPage(); }
        var description = Text(field["description"]);
        if (!groupRestartHint && field["restartRequired"]?.ToString() == "true")
            description = (description + " 重启应用后生效。").TrimStart();
        if (type == "number" && field["options"] is JsonArray { Count: > 0 }) type = "select";
        if (type == "boolean") {
            var toggle = SettingsToggle.Compact(draft.Bool(key), label, "setting-" + key, changed: value => Change(value));
            RegisterSettingReadback(toggle, draft, key, () => toggle.IsOn = draft.Bool(key));
            return ConditionalField(key, SettingsToggle.WithLabel(label, description.Length > 0 ? description : null, toggle));
        }
        var row = new Grid { ColumnSpacing = 16, RowSpacing = 6, MinHeight = 40, Margin = new Thickness(0, 2, 0, 2) };
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (description.Length > 0) labels.Children.Add(Copy(description));
        FrameworkElement control;
        if (type == "number") {
            var number = new NumberBox { Value = draft.Number(key), Minimum = Number(field["min"], -1000000), Maximum = Number(field["max"], 1000000), SmallChange = Number(field["step"], 1), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, MinHeight = 32 };
            number.ValueChanged += (_, args) => { if (double.IsFinite(args.NewValue)) Change(args.NewValue); }; control = number;
            RegisterSettingReadback(number, draft, key, () => number.Value = draft.Number(key));
            number.KeyUp += (_, _) => {
                if (double.TryParse(number.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var value) && double.IsFinite(value) && value >= number.Minimum && value <= number.Maximum) Change(value);
            };
        }
        else if (type == "select") {
            var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 32 };
            foreach (var option in (field["options"] as JsonArray)?.OfType<JsonObject>() ?? []) combo.Items.Add(new ComboBoxItem { Content = Text(option["label"]), Tag = option["value"]?.DeepClone() });
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => SameChoice(item.Tag as JsonNode, draft.Get(key)));
            combo.SelectionChanged += (_, _) => { if (_refreshingControls) return; if (combo.SelectedItem is ComboBoxItem selected) { draft.SetNode(key, (selected.Tag as JsonNode)?.DeepClone()); if (key == "toolWindowTheme") ApplyTheme(); Changed(); after?.Invoke(); } }; control = combo;
            RegisterSettingReadback(combo, draft, key, () => combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => SameChoice(item.Tag as JsonNode, draft.Get(key))));
        }
        else {
            var text = new TextBox { Text = draft.Text(key), MinHeight = 32, PlaceholderText = type == "color" ? "#RRGGBB" : "" };
            var pattern = ReferenceEquals(draft, _native) ? "^#[0-9a-fA-F]{6}$" : "^#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?$";
            text.TextChanged += (_, _) => { if (type != "color" || System.Text.RegularExpressions.Regex.IsMatch(text.Text, pattern)) Change(text.Text); };
            text.LostFocus += (_, _) => {
                if (type == "color" && !System.Text.RegularExpressions.Regex.IsMatch(text.Text, pattern)) { ShowError(ReferenceEquals(draft, _native) ? "颜色请输入 #RRGGBB。" : "颜色请输入 #RRGGBB 或 #AARRGGBB。"); return; }
            };
            control = text;
            RegisterSettingReadback(text, draft, key, () => text.Text = draft.Text(key));
            if (type == "color") {
                var picker = new ColorPicker { Color = ParseColor(text.Text), IsAlphaEnabled = !ReferenceEquals(draft, _native), IsAlphaSliderVisible = !ReferenceEquals(draft, _native), IsAlphaTextInputVisible = !ReferenceEquals(draft, _native) };
                var colorButton = new Button { Content = new Border { Width = 18, Height = 18, Background = new SolidColorBrush(picker.Color) }, Padding = new Thickness(6), Flyout = ThemeFlyout(new Flyout { Content = picker }) };
                AutomationProperties.SetName(colorButton, label + "取色器");
                RegisterSettingReadback(colorButton, draft, key, () => {
                    picker.Color = ParseColor(draft.Text(key));
                    ((Border)colorButton.Content).Background = new SolidColorBrush(picker.Color);
                });
                picker.ColorChanged += (_, args) => {
                    if (_refreshingControls) return;
                    var color = args.NewColor;
                    text.Text = ReferenceEquals(draft, _native) ? $"#{color.R:x2}{color.G:x2}{color.B:x2}" : $"#{color.A:x2}{color.R:x2}{color.G:x2}{color.B:x2}";
                    ((Border)colorButton.Content).Background = new SolidColorBrush(color); Change(text.Text);
                };
                var colors = new Grid { ColumnSpacing = 6 }; colors.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); colors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                colors.Children.Add(colorButton); Grid.SetColumn(text, 1); colors.Children.Add(text); control = colors;
            }
        }
        AutomationProperties.SetName(control, label); AutomationProperties.SetAutomationId(control, "setting-" + key);
        ArrangeField(row, labels, control);
        return ConditionalField(key, row);
    }
    private static bool SameChoice(JsonNode? first, JsonNode? second) => JsonNode.DeepEquals(first, second) || Text(first) == Text(second);
    private TextBlock BeginProperties(string name, Action restoreFocus)
    {
        _properties.Children.Clear();
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = name, FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        header.Children.Add(title);
        var close = new Button { Width = 32, Height = 32, Padding = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(close, "关闭属性");
        ToolTipService.SetToolTip(close, "关闭属性");
        close.Click += (_, _) => { _split.IsPaneOpen = false; restoreFocus(); };
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        _properties.Children.Add(header);
        if (_split.Pane is ScrollViewer scroll) scroll.ChangeView(null, 0, null, true);
        return title;
    }

    private StackPanel Section(string title, string? description = null, Panel? host = null)
    {
        var stack = new StackPanel { Spacing = 10 };
        var header = new StackPanel { Spacing = 3 };
        var heading = new TextBlock { Text = title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        header.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(description)) header.Children.Add(Copy(description));
        var card = new StackPanel { Spacing = 12, Padding = new Thickness(16, 14, 16, 16) };
        card.Children.Add(header);
        card.Children.Add(stack);
        (host ?? _page).Children.Add(UiThemeStyles.Apply(new Border { Child = card, CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1) }, "SettingsSurface"));
        return stack;
    }
    private static TextBlock Copy(string text, double size = 12) =>
        UiThemeStyles.Apply(new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap }, "CardTextSecondary");
    private Button ActionButton(string label, Func<Task> action)
    {
        var button = new Button { Content = label, MinHeight = 32 }; button.Click += async (_, _) => await GuardAsync(action); return button;
    }
    private static string Text(JsonNode? node, string fallback = "") => node?.ToString() ?? fallback;
    private static double Number(JsonNode? node, double fallback = 0) => double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
}
