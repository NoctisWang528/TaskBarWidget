using System.IO;
using System.Text.Json;
using TaskbarLyrics.App;
using TaskbarLyrics.Core.Utilities;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.Media.DisplayControl;

// Owns monitor discovery, DDC/CI + WMI hardware access, profiles, custom VCP
// names, linked brightness and the persisted last-known hardware state.
// Hardware I/O always runs on worker threads; configuration saves are
// marshalled back to the WPF dispatcher through `runOnUi`.
internal sealed class DisplayControlService : IDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _hardwareGate = new(1, 1);
    private readonly object _discoveryLock = new();
    private readonly Func<AppSettings> _getSettings;
    private readonly Func<AppSettings, bool> _saveSettings;
    private readonly Action _publish;
    private readonly Func<Action, Task> _runOnUi;
    private readonly string _statePath;
    private readonly string _markerDirectory;
    private readonly CancellationTokenSource _stop = new();
    private DisplayControlState _state = new();
    private DisplayControlSettings _config;
    private readonly List<DisplayMonitorRuntime> _monitors = [];
    private Task? _discoveryTask;
    private CancellationTokenSource? _rescanDelay;
    private int _stateSaveScheduled;
    private long _revision;
    private long _cardRevision = -1;
    private object? _cardSnapshot;
    private string _status = "";
    private bool _refreshing;
    private bool _started;
    private bool _initialDiscoveryDone;
    private bool _disposed;
    private bool _systemEventsSubscribed;

    internal DisplayControlService(
        Func<AppSettings> getSettings,
        Func<AppSettings, bool> saveSettings,
        Action publish,
        Func<Action, Task> runOnUi,
        string statePath,
        string markerDirectory)
    {
        _getSettings = getSettings;
        _saveSettings = saveSettings;
        _publish = publish;
        _runOnUi = runOnUi;
        _statePath = statePath;
        _markerDirectory = markerDirectory;
        _config = (getSettings().DisplayControl ?? new DisplayControlSettings()).Clone();
        _config.Normalize();
        LoadState();
        RecoverCrashMarkers();
    }

    internal long Revision => Interlocked.Read(ref _revision);
    internal bool IsRefreshing { get { lock (_sync) return _refreshing; } }

    internal void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        try
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _systemEventsSubscribed = true;
        }
        catch (Exception error) { Log.Warn("Display control events unavailable: " + error.GetType().Name); }
        _ = EnsureDiscovery(wait: false, CancellationToken.None);
    }

    internal void ApplyConfiguration(DisplayControlSettings config)
    {
        lock (_sync)
        {
            _config = (config ?? new DisplayControlSettings()).Clone();
            _config.Normalize();
        }
        Publish();
    }

    private DisplayControlSettings CurrentConfig()
    {
        lock (_sync) return _config.Clone();
    }

    private void Publish()
    {
        Interlocked.Increment(ref _revision);
        try { _publish(); }
        catch (Exception error) { Log.Warn("Display control publish failed: " + error.GetType().Name); }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs args) =>
        ScheduleRescan(CurrentConfig().MonitorRefreshDelaySeconds * 1000);

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
    {
        if (args.Mode == Microsoft.Win32.PowerModes.Resume)
            ScheduleRescan(Math.Max(1000, CurrentConfig().MonitorRefreshDelaySeconds * 1000));
    }

    private void ScheduleRescan(int delayMilliseconds)
    {
        if (_disposed) return;
        CancellationTokenSource cancellation;
        lock (_discoveryLock)
        {
            _rescanDelay?.Cancel();
            _rescanDelay?.Dispose();
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            _rescanDelay = cancellation;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds, cancellation.Token).ConfigureAwait(false);
                if (!cancellation.IsCancellationRequested) await EnsureDiscovery(wait: false, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Log.Warn("Display rescan failed: " + error.Message); }
        });
    }

    private async Task RescanAfterChangeAsync(CancellationToken token)
    {
        if (!_started || _disposed) return;
        Task? active;
        lock (_discoveryLock) active = _discoveryTask;
        if (active is not null) await active.WaitAsync(token).ConfigureAwait(false);
        await EnsureDiscovery(wait: true, token).ConfigureAwait(false);
    }

    private Task EnsureDiscovery(bool wait, CancellationToken token)
    {
        Task task;
        lock (_discoveryLock)
        {
            if (_discoveryTask is null || _discoveryTask.IsCompleted)
                _discoveryTask = Task.Run(() => DiscoverCoreAsync(_stop.Token));
            task = _discoveryTask;
        }
        return wait ? task.WaitAsync(token) : Task.CompletedTask;
    }

    private async Task DiscoverCoreAsync(CancellationToken token)
    {
        lock (_sync) { _refreshing = true; _status = ""; }
        Publish();
        try
        {
            var config = CurrentConfig();
            var monitors = await DiscoverHardwareAsync(config, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await ApplyDiscoveredAsync(monitors, token).ConfigureAwait(false);
            if (config.RestoreSettingsOnStartup && !_initialDiscoveryDone)
                await RestoreSavedStateAsync(token).ConfigureAwait(false);
            _initialDiscoveryDone = true;
            lock (_sync) { _refreshing = false; _status = ""; }
            Publish();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_sync) _refreshing = false;
        }
        catch (Exception error)
        {
            Log.Warn("Display discovery failed: " + error.Message);
            lock (_sync) { _refreshing = false; _status = "扫描显示器失败：" + error.Message; }
            Publish();
        }
    }

    private async Task<List<DisplayMonitorRuntime>> DiscoverHardwareAsync(
        DisplayControlSettings config, CancellationToken token)
    {
        var inventory = await Task.Run(() =>
        {
            var all = DisplayConfigInventory.GetAll(out var complete);
            return (All: all, Complete: complete);
        }, token).ConfigureAwait(false);

        var blockedEdids = new HashSet<string>(
            DisplayControlCatalog.BlacklistedEdids.Select(item => item.ToUpperInvariant()),
            StringComparer.Ordinal);
        lock (_sync)
            foreach (var edid in _state.CrashBlockedEdids) blockedEdids.Add(edid.ToUpperInvariant());

        var eligible = inventory.All.Values
            .Where(info => !blockedEdids.Contains(MonitorIdentity.EdidIdFromMonitorId(info.DevicePath)))
            .OrderBy(info => info.MonitorNumber)
            .ToList();
        if (eligible.Count == 0) return [];

        var wmiEntries = await Task.Run(WmiBrightness.QueryBrightness, token).ConfigureAwait(false);
        var wmiById = new Dictionary<string, WmiBrightness.Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in wmiEntries)
        {
            var id = MonitorIdentity.FromInstanceName(entry.InstanceName);
            if (id.Length > 0) wmiById[id] = entry;
        }

        var results = new List<DisplayMonitorRuntime>();
        var ddcTargets = new List<MonitorDisplayInfo>();
        foreach (var info in eligible)
        {
            var id = MonitorIdentity.FromDevicePath(info.DevicePath);
            if (id.Length > 0 && wmiById.TryGetValue(id, out var entry))
            {
                var monitor = new DisplayMonitorRuntime
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(info.FriendlyName) ? "内置显示器" : info.FriendlyName.Trim(),
                    GdiDeviceName = info.GdiDeviceName,
                    MonitorNumber = info.MonitorNumber,
                    CommunicationMethod = "WMI",
                    IsInternal = true,
                    InstanceName = entry.InstanceName,
                    SupportsBrightness = true,
                    Brightness = entry.Brightness,
                    HasBrightness = true,
                    IsDisplaySourceVerified = inventory.Complete,
                };
                RefreshDisplayModes(monitor, info.RefreshRate);
                results.Add(monitor);
            }
            else ddcTargets.Add(info);
        }

        var ddcTasks = ddcTargets.Select(info =>
            Task.Run(() => ProbeDdcMonitor(info, config, token), token)).ToList();
        var ddcResults = await Task.WhenAll(ddcTasks).ConfigureAwait(false);
        results.AddRange(ddcResults.Where(item => item is not null)!);

        var perSource = inventory.All.Values
            .GroupBy(info => info.GdiDeviceName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var monitor in results)
        {
            monitor.SharesDisplaySource = perSource.TryGetValue(monitor.GdiDeviceName, out var count) && count > 1;
            monitor.IsDisplaySourceVerified = inventory.Complete &&
                inventory.All.Values.Any(info =>
                    string.Equals(MonitorIdentity.FromDevicePath(info.DevicePath), monitor.Id, StringComparison.OrdinalIgnoreCase));
        }
        return results.OrderBy(item => item.MonitorNumber).ToList();
    }

    private DisplayMonitorRuntime? ProbeDdcMonitor(MonitorDisplayInfo info,
        DisplayControlSettings config, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var monitorId = MonitorIdentity.FromDevicePath(info.DevicePath);
        if (monitorId.Length == 0) return null;
        var hMonitor = DdcNative.FindMonitorHandle(info.GdiDeviceName);
        if (hMonitor == IntPtr.Zero) return null;
        var physicals = DdcNative.GetPhysicalMonitors(hMonitor);
        if (physicals.Count == 0) return null;
        var handle = physicals[0].Handle;
        for (var index = 1; index < physicals.Count; index++) DdcNative.Destroy(physicals[index].Handle);
        var edid = MonitorIdentity.EdidIdFromMonitorId(info.DevicePath);
        var marker = edid.Length > 0 ? ProbeMarkerPath(edid) : null;
        var keepHandle = false;
        try
        {
            if (marker is not null) TryWriteMarker(marker, edid);
            string? capabilitiesRaw = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                capabilitiesRaw = DdcNative.GetCapabilitiesString(handle);
                if (!string.IsNullOrEmpty(capabilitiesRaw)) break;
                if (attempt < 3) Thread.Sleep(1000);
            }
            VcpCapabilities? capabilities = null;
            if (!string.IsNullOrEmpty(capabilitiesRaw))
            {
                var parsed = MccsCapabilitiesParser.Parse(capabilitiesRaw);
                if (parsed.SupportedVcpCodes.Count > 0) capabilities = parsed;
            }

            var knownGood = GetKnownGood(monitorId);
            if (config.MaxCompatibilityMode)
            {
                capabilities ??= new VcpCapabilities { Raw = capabilitiesRaw ?? "" };
                // Probe missing functions even if the monitor returned a partial MCCS table.
                // A successful read cannot tell us which discrete values are safe to offer.
                foreach (var code in DisplayControlCatalog.ProbeVcpCodes)
                {
                    token.ThrowIfCancellationRequested();
                    if (capabilities.SupportsVcpCode(code)) continue;
                    var continuous = DisplayControlCatalog.ContinuousVcpCodes.Contains(code);
                    if (DdcNative.GetVcp(handle, code, out var current, out var maximum, out _) &&
                        (!continuous || maximum > 0))
                    {
                        if (continuous)
                            knownGood[code.ToString()] = new KnownGoodVcpFeature { Code = code, Current = current, Maximum = maximum };
                    }
                    else if (!continuous || !knownGood.ContainsKey(code.ToString())) continue;
                    capabilities.SupportedVcpCodes[code] = new VcpCodeInfo
                    {
                        Code = code, Name = DisplayControlCatalog.CodeName(code),
                    };
                }
            }
            if (capabilities is null || capabilities.SupportedVcpCodes.Count == 0) return null;

            var name = string.IsNullOrWhiteSpace(info.FriendlyName) ||
                info.FriendlyName.Contains("Generic", StringComparison.OrdinalIgnoreCase) ||
                info.FriendlyName.Contains("PnP", StringComparison.OrdinalIgnoreCase)
                ? "外接显示器" : info.FriendlyName.Trim();
            var monitor = new DisplayMonitorRuntime
            {
                Id = monitorId,
                Name = name,
                GdiDeviceName = info.GdiDeviceName,
                MonitorNumber = info.MonitorNumber,
                CommunicationMethod = "DDC/CI",
                Handle = handle,
                CapabilitiesRaw = capabilitiesRaw ?? "",
                Capabilities = capabilities,
                SupportsBrightness = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpBrightness),
                SupportsContrast = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpContrast),
                SupportsVolume = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpVolume),
                SupportsColorTemperature = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpColorPreset),
                SupportsInputSource = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpInputSource),
                SupportsPowerState = capabilities.SupportsVcpCode(DisplayControlCatalog.VcpPowerMode),
                IsDisplaySourceVerified = true,
            };
            if (monitor.SupportsBrightness)
                ReadContinuous(handle, monitor, DisplayControlCatalog.VcpBrightness, knownGood);
            if (monitor.SupportsContrast)
                ReadContinuous(handle, monitor, DisplayControlCatalog.VcpContrast, knownGood);
            if (monitor.SupportsVolume)
                ReadContinuous(handle, monitor, DisplayControlCatalog.VcpVolume, knownGood);
            if (monitor.SupportsColorTemperature)
            {
                if (DdcNative.GetVcp(handle, DisplayControlCatalog.VcpColorPreset, out var value, out _, out _))
                    monitor.ColorTemperature = value;
            }
            if (monitor.SupportsInputSource)
            {
                if (DdcNative.GetVcp(handle, DisplayControlCatalog.VcpInputSource, out var value, out _, out _))
                    monitor.InputSource = value;
            }
            if (monitor.SupportsPowerState)
            {
                if (DdcNative.GetVcp(handle, DisplayControlCatalog.VcpPowerMode, out var value, out _, out _))
                    monitor.PowerState = value;
            }
            RefreshDisplayModes(monitor, info.RefreshRate);
            StoreKnownGood(monitorId, knownGood);
            keepHandle = true;
            return monitor;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            Log.Warn("DDC probe failed: " + error.GetType().Name);
            return null;
        }
        finally
        {
            if (!keepHandle && handle != IntPtr.Zero) DdcNative.Destroy(handle);
            if (marker is not null) TryDeleteMarker(marker);
        }
    }

    private void ReadContinuous(IntPtr handle, DisplayMonitorRuntime monitor, byte code,
        Dictionary<string, KnownGoodVcpFeature> knownGood)
    {
        var id = code.ToString();
        if (DdcNative.GetVcp(handle, code, out var current, out var maximum, out _) && maximum > 0)
        {
            var percent = (int)Math.Clamp(Math.Round(current * 100.0 / maximum), 0, 100);
            ApplyContinuous(monitor, code, percent, maximum, hasReading: true);
            knownGood[id] = new KnownGoodVcpFeature { Code = code, Current = current, Maximum = maximum };
            return;
        }
        if (knownGood.TryGetValue(id, out var cached) && cached.Maximum > 0)
        {
            var percent = (int)Math.Clamp(Math.Round(cached.Current * 100.0 / cached.Maximum), 0, 100);
            ApplyContinuous(monitor, code, percent, cached.Maximum, hasReading: true);
            return;
        }
        ApplyContinuous(monitor, code, 50, 100, hasReading: false);
    }

    private static void ApplyContinuous(DisplayMonitorRuntime monitor, byte code, int percent, int maximum, bool hasReading)
    {
        switch (code)
        {
            case DisplayControlCatalog.VcpBrightness:
                monitor.Brightness = percent; monitor.BrightnessVcpMax = maximum; monitor.HasBrightness = hasReading; break;
            case DisplayControlCatalog.VcpContrast:
                monitor.Contrast = percent; monitor.ContrastVcpMax = maximum; monitor.HasContrast = hasReading; break;
            case DisplayControlCatalog.VcpVolume:
                monitor.Volume = percent; monitor.VolumeVcpMax = maximum; monitor.HasVolume = hasReading; break;
        }
    }

    private static void RefreshDisplayModes(DisplayMonitorRuntime monitor, double targetRate)
    {
        if (string.IsNullOrEmpty(monitor.GdiDeviceName)) return;
        var orientation = DisplaySettingsNative.GetCurrentOrientation(monitor.GdiDeviceName);
        if (orientation >= 0) monitor.Orientation = orientation;
        monitor.RefreshRates = DisplaySettingsNative.GetAvailableRefreshRates(monitor.GdiDeviceName) ?? [];
        monitor.SupportsRefreshRate = monitor.RefreshRates.Count > 1;
        var enumRate = DisplaySettingsNative.GetCurrentRefreshRate(monitor.GdiDeviceName);
        if (enumRate > 1) monitor.RefreshRate = enumRate;
        else if (targetRate > 1)
        {
            var truncated = (int)targetRate;
            if (monitor.RefreshRates.Contains(truncated)) monitor.RefreshRate = truncated;
            else
            {
                var nearest = monitor.RefreshRates.OrderBy(rate => Math.Abs(rate - targetRate)).FirstOrDefault();
                monitor.RefreshRate = nearest > 0 && Math.Abs(nearest - targetRate) < 1
                    ? nearest : (int)Math.Round(targetRate);
            }
        }
        else monitor.RefreshRate = monitor.RefreshRates.FirstOrDefault(-1);
        monitor.SupportsRotation = !string.IsNullOrEmpty(monitor.GdiDeviceName);
    }

    private async Task ApplyDiscoveredAsync(List<DisplayMonitorRuntime> monitors, CancellationToken token)
    {
        List<IntPtr> retired = [];
        await _hardwareGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                foreach (var monitor in _monitors)
                    if (monitor.Handle != IntPtr.Zero) retired.Add(monitor.Handle);
                _monitors.Clear();
                _monitors.AddRange(monitors);
            }
        }
        finally { _hardwareGate.Release(); }
        foreach (var handle in retired) DdcNative.Destroy(handle);

        bool needsSave;
        lock (_sync)
        {
            needsSave = monitors.Any(monitor =>
            {
                var pref = _config.FindMonitor(monitor.Id);
                return pref is null || pref.Name != monitor.Name || pref.MonitorNumber != monitor.MonitorNumber;
            });
        }
        if (needsSave)
        {
            await SaveConfigAsync(config =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var monitor in monitors)
                {
                    var pref = config.FindMonitor(monitor.Id);
                    if (pref is null)
                    {
                        pref = new DisplayMonitorPreference
                        {
                            Id = monitor.Id,
                            Name = monitor.Name,
                            MonitorNumber = monitor.MonitorNumber,
                            EnableContrast = monitor.SupportsContrast,
                            EnableVolume = monitor.SupportsVolume,
                        };
                        config.Monitors.Add(pref);
                    }
                    pref.Name = monitor.Name;
                    pref.MonitorNumber = monitor.MonitorNumber;
                    pref.LastSeenUtc = now;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task RestoreSavedStateAsync(CancellationToken token)
    {
        Dictionary<string, DisplayMonitorSavedState> saved;
        lock (_sync)
            saved = _state.Monitors.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var config = CurrentConfig();
        List<DisplayMonitorRuntime> monitors;
        lock (_sync) monitors = _monitors.ToList();
        foreach (var monitor in monitors)
        {
            token.ThrowIfCancellationRequested();
            var pref = config.FindMonitor(monitor.Id);
            if (pref is null || pref.IsHidden) continue;
            if (!saved.TryGetValue(monitor.Id, out var state)) continue;
            if (state.Brightness is int brightness && monitor.SupportsBrightness)
                await Task.Run(() => SetPercentageCoreAsync(monitor, "brightness", brightness), token).ConfigureAwait(false);
            if (state.ColorTemperature is int color && pref.EnableColorTemperature && monitor.SupportsColorTemperature &&
                monitor.HasChoice(DisplayControlCatalog.VcpColorPreset, color))
                await Task.Run(() => SetDiscreteCoreAsync(monitor, "colorTemperature", color), token).ConfigureAwait(false);
            if (state.Contrast is int contrast && pref.EnableContrast && monitor.SupportsContrast)
                await Task.Run(() => SetPercentageCoreAsync(monitor, "contrast", contrast), token).ConfigureAwait(false);
            if (state.Volume is int volume && pref.EnableVolume && monitor.SupportsVolume)
                await Task.Run(() => SetPercentageCoreAsync(monitor, "volume", volume), token).ConfigureAwait(false);
            if (state.RefreshRate is int rate && pref.EnableRefreshRate && monitor.SupportsRefreshRate &&
                monitor.IsDisplaySourceVerified && !monitor.SharesDisplaySource)
                await Task.Run(() => SetRefreshCoreAsync(monitor, rate), token).ConfigureAwait(false);
        }
    }

    // ---- hardware writes -----------------------------------------------------

    private async Task<string?> SetPercentageCoreAsync(DisplayMonitorRuntime monitor, string setting, int value)
    {
        value = Math.Clamp(value, 0, 100);
        await _hardwareGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (!_monitors.Contains(monitor)) return "显示器已断开。";
            byte code;
            int maximum;
            switch (setting)
            {
                case "brightness":
                    if (!monitor.SupportsBrightness) return "该显示器不支持亮度控制。";
                    code = DisplayControlCatalog.VcpBrightness; maximum = monitor.BrightnessVcpMax; break;
                case "contrast":
                    if (!monitor.SupportsContrast) return "该显示器不支持对比度控制。";
                    code = DisplayControlCatalog.VcpContrast; maximum = monitor.ContrastVcpMax; break;
                case "volume":
                    if (!monitor.SupportsVolume) return "该显示器不支持音量控制。";
                    code = DisplayControlCatalog.VcpVolume; maximum = monitor.VolumeVcpMax; break;
                default: return "不支持的显示器设置。";
            }
            if (monitor.IsInternal)
            {
                if (setting != "brightness") return "内置显示器仅支持亮度控制。";
                if (!WmiBrightness.SetBrightness(monitor.InstanceName, value, out var wmiError))
                    return wmiError;
            }
            else
            {
                maximum = maximum > 0 ? maximum : 100;
                var raw = (uint)Math.Clamp(Math.Round(value * maximum / 100.0), 0, maximum);
                if (!DdcNative.SetVcp(monitor.Handle, code, raw, out var error))
                    return $"设置{DisplayControlCatalog.SettingDisplayName(setting)}失败（DDC/CI 错误 {error}）。";
            }
            lock (_sync)
            {
                switch (setting)
                {
                    case "brightness": monitor.Brightness = value; monitor.HasBrightness = true; break;
                    case "contrast": monitor.Contrast = value; monitor.HasContrast = true; break;
                    case "volume": monitor.Volume = value; monitor.HasVolume = true; break;
                }
                SaveMonitorState(monitor.Id, setting, value);
            }
            ScheduleStateSave();
            return null;
        }
        finally { _hardwareGate.Release(); }
    }

    private async Task<string?> SetDiscreteCoreAsync(DisplayMonitorRuntime monitor, string setting, int value)
    {
        await _hardwareGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (!_monitors.Contains(monitor)) return "显示器已断开。";
            if (monitor.IsInternal) return "内置显示器不支持该设置。";
            byte code;
            switch (setting)
            {
                case "inputSource":
                    if (!monitor.SupportsInputSource) return "该显示器不支持输入源切换。";
                    code = DisplayControlCatalog.VcpInputSource; break;
                case "colorTemperature":
                    if (!monitor.SupportsColorTemperature) return "该显示器不支持色温切换。";
                    code = DisplayControlCatalog.VcpColorPreset; break;
                case "powerState":
                    if (!monitor.SupportsPowerState) return "该显示器不支持电源状态控制。";
                    code = DisplayControlCatalog.VcpPowerMode; break;
                default: return "不支持的显示器设置。";
            }
            if (!monitor.HasChoice(code, value)) return "当前显示器没有提供该选项，请重新扫描。";
            if (!DdcNative.SetVcp(monitor.Handle, code, (uint)value, out var error))
                return $"设置{DisplayControlCatalog.SettingDisplayName(setting)}失败（DDC/CI 错误 {error}）。";
            lock (_sync)
            {
                switch (setting)
                {
                    case "inputSource": monitor.InputSource = value; break;
                    case "colorTemperature": monitor.ColorTemperature = value; SaveMonitorState(monitor.Id, "colorTemperature", value); break;
                    case "powerState": monitor.PowerState = value; break;
                }
            }
            if (setting == "colorTemperature") ScheduleStateSave();
            return null;
        }
        finally { _hardwareGate.Release(); }
    }

    private async Task<string?> SetRefreshCoreAsync(DisplayMonitorRuntime monitor, int refreshRate)
    {
        if (!monitor.SupportsRefreshRate) return "当前分辨率没有其他刷新率可选。";
        if (monitor.SharesDisplaySource) return "复制显示时无法单独修改刷新率。";
        if (!monitor.IsDisplaySourceVerified) return "尚未读取完整显示拓扑，暂时无法修改刷新率。";
        await _hardwareGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (!_monitors.Contains(monitor)) return "显示器已断开。";
            if (!monitor.RefreshRates.Contains(refreshRate)) return $"当前分辨率不支持 {refreshRate} Hz。";
            var error = DisplaySettingsNative.SetRefreshRate(monitor.GdiDeviceName, refreshRate);
            if (error is not null) return error;
            lock (_sync)
            {
                monitor.RefreshRate = refreshRate;
                SaveMonitorState(monitor.Id, "refreshRate", refreshRate);
            }
            ScheduleStateSave();
            return null;
        }
        finally { _hardwareGate.Release(); }
    }

    private async Task<string?> SetOrientationCoreAsync(DisplayMonitorRuntime monitor, int orientation)
    {
        if (orientation is < 0 or > 3) return "无效的旋转角度。";
        await _hardwareGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (!_monitors.Contains(monitor)) return "显示器已断开。";
            var error = DisplaySettingsNative.SetRotation(monitor.GdiDeviceName, orientation);
            if (error is not null) return error;
            lock (_sync)
            {
                foreach (var item in _monitors)
                {
                    if (!string.Equals(item.GdiDeviceName, monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase)) continue;
                    var current = DisplaySettingsNative.GetCurrentOrientation(item.GdiDeviceName);
                    if (current >= 0) item.Orientation = current;
                }
            }
            return null;
        }
        finally { _hardwareGate.Release(); }
    }

    private async Task<string?> SetLinkedBrightnessCoreAsync(int value)
    {
        value = Math.Clamp(value, 0, 100);
        var config = CurrentConfig();
        List<DisplayMonitorRuntime> targets;
        lock (_sync)
            targets = _monitors
                .Where(monitor => monitor.SupportsBrightness &&
                    !(config.FindMonitor(monitor.Id)?.IsHidden ?? false) &&
                    !config.IsExcluded(monitor.Id))
                .OrderBy(monitor => monitor.MonitorNumber)
                .ToList();
        string? lastError = null;
        foreach (var monitor in targets)
        {
            var error = await SetPercentageCoreAsync(monitor, "brightness", value).ConfigureAwait(false);
            if (error is not null) lastError = error;
        }
        return targets.Count == 0 ? "没有参与联动亮度的显示器。" : lastError;
    }

    private DisplayMonitorRuntime? FindMonitor(string id)
    {
        lock (_sync)
            return _monitors.FirstOrDefault(monitor => string.Equals(monitor.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    // ---- configuration mutation ---------------------------------------------

    private async Task SaveConfigAsync(Action<DisplayControlSettings> mutate)
    {
        Exception? failure = null;
        await _runOnUi(() =>
        {
            try
            {
                var updated = _getSettings().Clone();
                updated.DisplayControl ??= new DisplayControlSettings();
                mutate(updated.DisplayControl);
                updated.DisplayControl.Normalize();
                if (!_saveSettings(updated)) throw new IOException("无法保存显示器控制设置。");
            }
            catch (Exception error) { failure = error; }
        }).ConfigureAwait(false);
        if (failure is not null) throw failure;
    }

    private async Task<string?> SetOptionAsync(string option, JsonElement payload)
    {
        await SaveConfigAsync(config =>
        {
            switch (option)
            {
                case "monitorRefreshDelaySeconds":
                    config.MonitorRefreshDelaySeconds = ReadInt(payload, "value", config.MonitorRefreshDelaySeconds); break;
                case "maxCompatibilityMode":
                    config.MaxCompatibilityMode = ReadBool(payload, "value", config.MaxCompatibilityMode); break;
                case "restoreSettingsOnStartup":
                    config.RestoreSettingsOnStartup = ReadBool(payload, "value", config.RestoreSettingsOnStartup); break;
                case "showProfileSwitcher":
                    config.ShowProfileSwitcher = ReadBool(payload, "value", config.ShowProfileSwitcher); break;
                case "showIdentifyMonitorsButton":
                    config.ShowIdentifyMonitorsButton = ReadBool(payload, "value", config.ShowIdentifyMonitorsButton); break;
                case "linkedLevelsActive":
                    config.LinkedLevelsActive = ReadBool(payload, "value", config.LinkedLevelsActive); break;
                default: throw new ArgumentException("不支持的显示器控制选项。");
            }
        }).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> SetMonitorOptionAsync(string monitorId, string option, JsonElement payload)
    {
        await SaveConfigAsync(config =>
        {
            var pref = config.FindMonitor(monitorId);
            if (pref is null)
            {
                var monitor = FindMonitor(monitorId);
                pref = new DisplayMonitorPreference
                {
                    Id = monitorId,
                    Name = monitor?.Name ?? "",
                    MonitorNumber = monitor?.MonitorNumber ?? 0,
                    EnableContrast = monitor?.SupportsContrast ?? false,
                    EnableVolume = monitor?.SupportsVolume ?? false,
                };
                config.Monitors.Add(pref);
            }
            switch (option)
            {
                case "isHidden": pref.IsHidden = ReadBool(payload, "value", pref.IsHidden); break;
                case "enableContrast": pref.EnableContrast = ReadBool(payload, "value", pref.EnableContrast); break;
                case "enableVolume": pref.EnableVolume = ReadBool(payload, "value", pref.EnableVolume); break;
                case "enableInputSource": pref.EnableInputSource = ReadBool(payload, "value", pref.EnableInputSource); break;
                case "enableRotation": pref.EnableRotation = ReadBool(payload, "value", pref.EnableRotation); break;
                case "enableRefreshRate": pref.EnableRefreshRate = ReadBool(payload, "value", pref.EnableRefreshRate); break;
                case "enableColorTemperature": pref.EnableColorTemperature = ReadBool(payload, "value", pref.EnableColorTemperature); break;
                case "enablePowerState": pref.EnablePowerState = ReadBool(payload, "value", pref.EnablePowerState); break;
                default: throw new ArgumentException("不支持的显示器选项。");
            }
        }).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> SetMonitorExcludedAsync(string monitorId, bool excluded)
    {
        var monitor = FindMonitor(monitorId);
        if (monitor is null) return "找不到该显示器。";
        var wasLinked = CurrentConfig().LinkedLevelsActive;
        int masterValue = 0;
        var hasMaster = false;
        if (!excluded && wasLinked)
        {
            var config = CurrentConfig();
            lock (_sync)
            {
                var first = _monitors
                    .Where(item => item.SupportsBrightness && !config.IsExcluded(item.Id) &&
                        !string.Equals(item.Id, monitorId, StringComparison.OrdinalIgnoreCase) &&
                        !(config.FindMonitor(item.Id)?.IsHidden ?? false))
                    .OrderBy(item => item.MonitorNumber)
                    .FirstOrDefault();
                if (first is not null) { masterValue = first.Brightness; hasMaster = true; }
            }
        }
        await SaveConfigAsync(config =>
        {
            if (excluded)
            {
                if (!config.ExcludedFromSyncMonitorIds.Contains(monitorId, StringComparer.OrdinalIgnoreCase))
                    config.ExcludedFromSyncMonitorIds.Add(monitorId);
            }
            else config.ExcludedFromSyncMonitorIds.RemoveAll(id =>
                string.Equals(id, monitorId, StringComparison.OrdinalIgnoreCase));
        }).ConfigureAwait(false);
        if (!excluded && wasLinked && hasMaster)
            return await Task.Run(() => SetPercentageCoreAsync(monitor, "brightness", masterValue)).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> SaveProfileAsync(JsonElement payload)
    {
        var id = TryInt(payload, "id", out var profileId) ? profileId : 0;
        var name = (ReadText(payload, "name") ?? "").Trim();
        if (name.Length == 0) return "配置名称不能为空。";
        var settings = new List<DisplayProfileMonitorSetting>();
        if (payload.TryGetProperty("monitorSettings", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var monitorId = ReadText(item, "monitorId") ?? "";
                if (monitorId.Length == 0) continue;
                var setting = new DisplayProfileMonitorSetting
                {
                    MonitorId = monitorId,
                    Brightness = ReadNullableInt(item, "brightness"),
                    Contrast = ReadNullableInt(item, "contrast"),
                    Volume = ReadNullableInt(item, "volume"),
                    ColorTemperatureVcp = ReadNullableInt(item, "colorTemperature"),
                };
                if (setting.Brightness is null && setting.Contrast is null && setting.Volume is null &&
                    setting.ColorTemperatureVcp is null) continue;
                settings.Add(setting);
            }
        }
        if (settings.Count == 0) return "请至少为一个显示器勾选一项设置。";
        await SaveConfigAsync(config =>
        {
            var existing = config.Profiles.FirstOrDefault(profile => profile.Id == id);
            if (existing is null)
            {
                var profile = new DisplayProfile
                {
                    Id = 0, Name = name, MonitorSettings = settings,
                    CreatedDate = DateTimeOffset.UtcNow, LastModified = DateTimeOffset.UtcNow,
                };
                config.Profiles.Add(profile);
            }
            else
            {
                existing.Name = name;
                existing.MonitorSettings = settings;
                existing.LastModified = DateTimeOffset.UtcNow;
            }
        }).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> DeleteProfileAsync(int id)
    {
        var existed = CurrentConfig().Profiles.Any(profile => profile.Id == id);
        if (!existed) return "配置不存在。";
        await SaveConfigAsync(config => config.Profiles.RemoveAll(profile => profile.Id == id)).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> MoveProfileAsync(JsonElement payload)
    {
        var id = ReadInt(payload, "id", 0);
        var direction = ReadInt(payload, "direction", 0);
        await SaveConfigAsync(config =>
        {
            var index = config.Profiles.FindIndex(profile => profile.Id == id);
            if (index < 0) return;
            var target = index + (direction < 0 ? -1 : 1);
            if (target < 0 || target >= config.Profiles.Count) return;
            (config.Profiles[index], config.Profiles[target]) = (config.Profiles[target], config.Profiles[index]);
        }).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> ApplyProfileCoreAsync(int profileId)
    {
        DisplayProfile? profile;
        lock (_sync) profile = _config.Profiles.FirstOrDefault(item => item.Id == profileId)?.Clone();
        if (profile is null) return "配置不存在。";
        var config = CurrentConfig();
        int requested = 0, applied = 0, failures = 0;
        foreach (var setting in profile.MonitorSettings)
        {
            requested += (setting.Brightness.HasValue ? 1 : 0) + (setting.Contrast.HasValue ? 1 : 0) +
                (setting.Volume.HasValue ? 1 : 0) + (setting.ColorTemperatureVcp.HasValue ? 1 : 0);
            var monitor = FindMonitor(setting.MonitorId);
            if (monitor is null) continue;
            var pref = config.FindMonitor(monitor.Id);
            if (pref is null || pref.IsHidden) continue;
            if (setting.Brightness is int brightness && monitor.SupportsBrightness)
                Record(await SetPercentageCoreAsync(monitor, "brightness", brightness).ConfigureAwait(false));
            if (setting.Contrast is int contrast && pref.EnableContrast && monitor.SupportsContrast)
                Record(await SetPercentageCoreAsync(monitor, "contrast", contrast).ConfigureAwait(false));
            if (setting.Volume is int volume && pref.EnableVolume && monitor.SupportsVolume)
                Record(await SetPercentageCoreAsync(monitor, "volume", volume).ConfigureAwait(false));
            if (setting.ColorTemperatureVcp is int color && pref.EnableColorTemperature &&
                monitor.SupportsColorTemperature && monitor.HasChoice(DisplayControlCatalog.VcpColorPreset, color))
                Record(await SetDiscreteCoreAsync(monitor, "colorTemperature", color).ConfigureAwait(false));
        }
        if (applied == 0)
            return failures > 0 ? "配置未应用，显示器写入失败。" : "配置未应用，请检查显示器连接、可用选项和控制开关。";
        if (config.LinkedLevelsActive)
            await SaveConfigAsync(settings => settings.LinkedLevelsActive = false).ConfigureAwait(false);
        var skipped = requested - applied - failures;
        lock (_sync)
            _status = applied == requested ? "已应用配置：" + profile.Name :
                $"已应用 {applied} 项，跳过 {skipped} 项，失败 {failures} 项。";
        return null;

        void Record(string? error)
        {
            if (error is null) applied++;
            else failures++;
        }
    }

    private async Task<string?> SaveVcpMappingAsync(JsonElement payload)
    {
        var index = TryInt(payload, "index", out var mappingIndex) ? mappingIndex : -1;
        var code = ReadInt(payload, "vcpCode", -1);
        var value = ReadInt(payload, "value", -1);
        var name = (ReadText(payload, "customName") ?? "").Trim();
        var applyToAll = ReadBool(payload, "applyToAll", true);
        var targetMonitorId = (ReadText(payload, "targetMonitorId") ?? "").Trim();
        if (code is not (DisplayControlCatalog.VcpColorPreset or DisplayControlCatalog.VcpInputSource))
            return "自定义名称仅支持色温预设（0x14）和输入源（0x60）。";
        if (value is < 0 or > 0xFFFF) return "VCP 值无效。";
        if (name.Length is 0 or > DisplayControlSettings.MaximumCustomNameLength) return "名称长度需为 1–40 个字符。";
        if (!applyToAll && targetMonitorId.Length == 0) return "请选择目标显示器。";
        await SaveConfigAsync(config =>
        {
            var mapping = new CustomVcpMapping
            {
                VcpCode = code, Value = value, CustomName = name, ApplyToAll = applyToAll,
                TargetMonitorId = applyToAll ? "" : targetMonitorId,
            };
            if (index >= 0 && index < config.CustomVcpMappings.Count)
                config.CustomVcpMappings[index] = mapping;
            else config.CustomVcpMappings.Add(mapping);
        }).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> DeleteVcpMappingAsync(int index)
    {
        if (index < 0 || index >= CurrentConfig().CustomVcpMappings.Count) return "映射不存在。";
        await SaveConfigAsync(config =>
        {
            if (index < config.CustomVcpMappings.Count) config.CustomVcpMappings.RemoveAt(index);
        }).ConfigureAwait(false);
        return null;
    }

    private void ClearCrashBlocked()
    {
        lock (_sync)
        {
            _state.CrashBlockedEdids.Clear();
            SaveStateNowLocked();
        }
    }

    private void IdentifyMonitors()
    {
        var config = CurrentConfig();
        List<(string GdiDeviceName, int Number)> targets;
        lock (_sync)
            targets = _monitors
                .Where(monitor => !(config.FindMonitor(monitor.Id)?.IsHidden ?? false) &&
                    !string.IsNullOrEmpty(monitor.GdiDeviceName))
                .OrderBy(monitor => monitor.MonitorNumber)
                .Select(monitor => (monitor.GdiDeviceName, monitor.MonitorNumber))
                .ToList();
        if (targets.Count == 0) return;
        _ = _runOnUi(() => { DisplayIdentifyOverlay.Show(targets); });
    }

    // ---- command entry points ------------------------------------------------

    internal async Task<object> ExecuteCardCommandAsync(JsonElement payload, CancellationToken token)
    {
        var action = ReadText(payload, "action") ?? "";
        string? error = null;
        switch (action)
        {
            case "refresh":
                await EnsureDiscovery(wait: true, token).ConfigureAwait(false);
                break;
            case "identify":
                IdentifyMonitors();
                break;
            case "setBrightness":
            case "setContrast":
            case "setVolume":
            {
                var monitorId = ReadText(payload, "monitorId") ?? "";
                var value = ReadInt(payload, "value", -1);
                if (value is < 0 or > 100) error = "数值超出范围。";
                else
                {
                    var setting = action[3..].ToLowerInvariant();
                    error = await Task.Run(async () =>
                    {
                        var monitor = FindMonitor(monitorId);
                        return monitor is null ? "找不到该显示器。" :
                            await SetPercentageCoreAsync(monitor, setting, value).ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                }
                break;
            }
            case "setLinkedBrightness":
            {
                var value = ReadInt(payload, "value", -1);
                if (value is < 0 or > 100) error = "数值超出范围。";
                else error = await Task.Run(() => SetLinkedBrightnessCoreAsync(value), token).ConfigureAwait(false);
                break;
            }
            case "setDiscrete":
            {
                var monitorId = ReadText(payload, "monitorId") ?? "";
                var setting = ReadText(payload, "setting") ?? "";
                var value = ReadInt(payload, "value", -1);
                if (value < 0) error = "数值超出范围。";
                else if (setting == "orientation")
                {
                    error = await Task.Run(async () =>
                    {
                        var monitor = FindMonitor(monitorId);
                        return monitor is null ? "找不到该显示器。" :
                            await SetOrientationCoreAsync(monitor, value).ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                }
                else if (setting == "refreshRate")
                {
                    error = await Task.Run(async () =>
                    {
                        var monitor = FindMonitor(monitorId);
                        return monitor is null ? "找不到该显示器。" :
                            await SetRefreshCoreAsync(monitor, value).ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                }
                else
                {
                    error = await Task.Run(async () =>
                    {
                        var monitor = FindMonitor(monitorId);
                        return monitor is null ? "找不到该显示器。" :
                            await SetDiscreteCoreAsync(monitor, setting, value).ConfigureAwait(false);
                    }, token).ConfigureAwait(false);
                }
                break;
            }
            case "setOption":
                if (ReadText(payload, "option") != "linkedLevelsActive") throw new ArgumentException("不支持的显示器卡片选项。");
                error = await SetOptionAsync("linkedLevelsActive", payload).ConfigureAwait(false);
                break;
            case "setMonitorExcluded":
            {
                var monitorId = ReadText(payload, "monitorId") ?? "";
                var excluded = ReadBool(payload, "excluded", false);
                error = await SetMonitorExcludedAsync(monitorId, excluded).ConfigureAwait(false);
                break;
            }
            case "applyProfile":
            {
                var profileId = ReadInt(payload, "profileId", 0);
                error = await Task.Run(() => ApplyProfileCoreAsync(profileId), token).ConfigureAwait(false);
                break;
            }
            default:
                throw new ArgumentException("不支持的显示器卡片操作。");
        }
        if (error is not null)
        {
            lock (_sync) _status = error;
        }
        else if (action.StartsWith("set", StringComparison.Ordinal) && action is not ("setOption" or "setMonitorExcluded"))
        {
            lock (_sync) _status = "";
        }
        Publish();
        return BuildCardSnapshot();
    }

    internal async Task<object> ExecuteUiCommandAsync(JsonElement payload, CancellationToken token)
    {
        var action = ReadText(payload, "action") ?? "";
        string? error = null;
        switch (action)
        {
            case "getState":
                break;
            case "refresh":
                await EnsureDiscovery(wait: true, token).ConfigureAwait(false);
                break;
            case "identify":
                IdentifyMonitors();
                break;
            case "setOption":
                var option = ReadText(payload, "option") ?? "";
                error = await SetOptionAsync(option, payload).ConfigureAwait(false);
                if (option == "maxCompatibilityMode") await RescanAfterChangeAsync(token).ConfigureAwait(false);
                break;
            case "setMonitorOption":
                error = await SetMonitorOptionAsync(ReadText(payload, "monitorId") ?? "",
                    ReadText(payload, "option") ?? "", payload).ConfigureAwait(false);
                break;
            case "setMonitorExcluded":
                error = await SetMonitorExcludedAsync(ReadText(payload, "monitorId") ?? "",
                    ReadBool(payload, "excluded", false)).ConfigureAwait(false);
                break;
            case "saveProfile":
                error = await SaveProfileAsync(payload).ConfigureAwait(false);
                break;
            case "deleteProfile":
                error = await DeleteProfileAsync(ReadInt(payload, "profileId", 0)).ConfigureAwait(false);
                break;
            case "moveProfile":
                error = await MoveProfileAsync(payload).ConfigureAwait(false);
                break;
            case "applyProfile":
                error = await Task.Run(() => ApplyProfileCoreAsync(ReadInt(payload, "profileId", 0)), token).ConfigureAwait(false);
                break;
            case "saveVcpMapping":
                error = await SaveVcpMappingAsync(payload).ConfigureAwait(false);
                break;
            case "deleteVcpMapping":
                error = await DeleteVcpMappingAsync(ReadInt(payload, "index", -1)).ConfigureAwait(false);
                break;
            case "clearCrashBlocked":
                ClearCrashBlocked();
                await RescanAfterChangeAsync(token).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException("不支持的显示器设置操作。");
        }
        if (error is not null) throw new InvalidOperationException(error);
        if (action is not ("getState" or "refresh")) Publish();
        return BuildUiState();
    }

    // ---- snapshots -----------------------------------------------------------

    internal object BuildCardSnapshot()
    {
        lock (_sync)
        {
            var revision = Revision;
            if (_cardSnapshot is not null && _cardRevision == revision) return _cardSnapshot;
            var config = _config;
            var visible = _monitors
                .Where(monitor => !(config.FindMonitor(monitor.Id)?.IsHidden ?? false))
                .OrderBy(monitor => monitor.MonitorNumber)
                .ToList();
            var brightnessCapable = visible.Where(monitor => monitor.SupportsBrightness).ToList();
            var linkedTargets = brightnessCapable.Where(monitor => !config.IsExcluded(monitor.Id)).ToList();
            var excluded = brightnessCapable.Count - linkedTargets.Count;
            var linkedAvailable = brightnessCapable.Count >= 2;
            var linked = config.LinkedLevelsActive && linkedAvailable;
            var linkedBrightness = linkedTargets.Count > 0 ? linkedTargets[0].Brightness :
                brightnessCapable.Count > 0 ? brightnessCapable[0].Brightness : 0;
            var mappings = CustomMappingTuples(config);
            var snapshot = new
            {
                revision,
                status = _status,
                refreshing = _refreshing,
                linked,
                linkedAvailable,
                linkedBrightness,
                linkedCount = linkedTargets.Count,
                excludedCount = excluded,
                showProfileSwitcher = config.ShowProfileSwitcher,
                showIdentify = config.ShowIdentifyMonitorsButton,
                profiles = config.Profiles.Select(profile => new { id = profile.Id, name = profile.Name }).ToArray(),
                monitors = visible.Select(monitor => DescribeCardMonitor(monitor, config, linked, mappings)).ToArray(),
            };
            _cardRevision = revision;
            return _cardSnapshot = snapshot;
        }
    }

    private static object DescribeCardMonitor(DisplayMonitorRuntime monitor, DisplayControlSettings config,
        bool linked, List<(byte VcpCode, int Value, string Name, bool ApplyToAll, string TargetMonitorId)> mappings)
    {
        var pref = config.FindMonitor(monitor.Id);
        var excluded = config.IsExcluded(monitor.Id);
        var showContrast = pref?.EnableContrast == true && monitor.SupportsContrast;
        var showVolume = pref?.EnableVolume == true && monitor.SupportsVolume;
        var showInput = pref?.EnableInputSource == true && monitor.SupportsInputSource &&
            monitor.HasChoices(DisplayControlCatalog.VcpInputSource);
        var showRotation = pref?.EnableRotation == true && monitor.SupportsRotation;
        var showRefresh = pref?.EnableRefreshRate == true && monitor.CanChangeRefreshRate;
        var showColor = pref?.EnableColorTemperature == true && monitor.SupportsColorTemperature &&
            monitor.HasChoices(DisplayControlCatalog.VcpColorPreset);
        var showPower = pref?.EnablePowerState == true && monitor.SupportsPowerState &&
            monitor.HasChoices(DisplayControlCatalog.VcpPowerMode);
        var inputOptions = OptionPayload(monitor.Capabilities, DisplayControlCatalog.VcpInputSource, monitor.Id, mappings);
        var colorOptions = OptionPayload(monitor.Capabilities, DisplayControlCatalog.VcpColorPreset, monitor.Id, mappings);
        var powerOptions = OptionPayload(monitor.Capabilities, DisplayControlCatalog.VcpPowerMode, monitor.Id, mappings);
        return new
        {
            id = monitor.Id,
            number = monitor.MonitorNumber,
            name = monitor.Name,
            communication = monitor.CommunicationMethod,
            supportsBrightness = monitor.SupportsBrightness,
            supportsContrast = monitor.SupportsContrast,
            supportsVolume = monitor.SupportsVolume,
            supportsInputSource = monitor.SupportsInputSource,
            supportsRotation = monitor.SupportsRotation,
            supportsRefreshRate = monitor.SupportsRefreshRate,
            supportsColorTemperature = monitor.SupportsColorTemperature,
            supportsPowerState = monitor.SupportsPowerState,
            showBrightness = monitor.SupportsBrightness,
            showContrast,
            showVolume,
            showInputSource = showInput,
            showRotation,
            showRefreshRate = showRefresh,
            showColorTemperature = showColor,
            showPowerState = showPower,
            brightness = monitor.Brightness,
            contrast = monitor.Contrast,
            volume = monitor.Volume,
            hasBrightness = monitor.HasBrightness,
            hasContrast = monitor.HasContrast,
            hasVolume = monitor.HasVolume,
            inputSource = monitor.InputSource,
            inputSourceLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpInputSource,
                monitor.InputSource, mappings, monitor.Id),
            inputSources = inputOptions,
            colorTemperature = monitor.ColorTemperature,
            colorTemperatureLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpColorPreset,
                monitor.ColorTemperature, mappings, monitor.Id),
            colorTemperatures = colorOptions,
            powerState = monitor.PowerState,
            powerStateLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpPowerMode,
                monitor.PowerState, mappings, monitor.Id),
            powerStates = powerOptions,
            orientation = monitor.Orientation,
            refreshRate = monitor.RefreshRate,
            refreshRates = monitor.RefreshRates.ToArray(),
            excludedFromSync = excluded,
            brightnessLinked = linked && monitor.SupportsBrightness && !excluded,
            sharesDisplaySource = monitor.SharesDisplaySource,
        };
    }

    private static object[] OptionPayload(VcpCapabilities capabilities, byte code, string monitorId,
        List<(byte VcpCode, int Value, string Name, bool ApplyToAll, string TargetMonitorId)> mappings)
    {
        var values = capabilities.GetSupportedValues(code);
        if (values is null || values.Count == 0) return [];
        return values.Select(value => new
        {
            value,
            label = DisplayControlCatalog.ValueName(code, value, mappings, monitorId),
        }).Cast<object>().ToArray();
    }

    internal object BuildUiState()
    {
        lock (_sync)
        {
            var config = _config;
            var monitors = _monitors.OrderBy(monitor => monitor.MonitorNumber).ToList();
            var visible = monitors.Where(monitor => !(config.FindMonitor(monitor.Id)?.IsHidden ?? false)).ToList();
            var brightness = visible.Where(monitor => monitor.SupportsBrightness).ToList();
            var linkedTargets = brightness.Where(monitor => !config.IsExcluded(monitor.Id)).ToList();
            var mappings = CustomMappingTuples(config);
            return new
            {
                revision = Interlocked.Read(ref _revision),
                status = _status,
                refreshing = _refreshing,
                options = new
                {
                    monitorRefreshDelaySeconds = config.MonitorRefreshDelaySeconds,
                    maxCompatibilityMode = config.MaxCompatibilityMode,
                    restoreSettingsOnStartup = config.RestoreSettingsOnStartup,
                    showProfileSwitcher = config.ShowProfileSwitcher,
                    showIdentifyMonitorsButton = config.ShowIdentifyMonitorsButton,
                    linkedLevelsActive = config.LinkedLevelsActive,
                    excludedFromSyncMonitorIds = config.ExcludedFromSyncMonitorIds.ToArray(),
                    crashBlockedEdids = _state.CrashBlockedEdids.ToArray(),
                },
                linkedAvailable = brightness.Count >= 2,
                linkedCount = linkedTargets.Count,
                excludedCount = brightness.Count - linkedTargets.Count,
                linkedBrightness = linkedTargets.Count > 0 ? linkedTargets[0].Brightness : 0,
                monitors = monitors.Select(monitor => DescribeUiMonitor(monitor, config, mappings)).ToArray(),
                profiles = config.Profiles.Select(profile => new
                {
                    id = profile.Id,
                    name = profile.Name,
                    createdDate = profile.CreatedDate,
                    lastModified = profile.LastModified,
                    monitorSettings = profile.MonitorSettings.Select(setting => new
                    {
                        monitorId = setting.MonitorId,
                        monitorName = monitors.FirstOrDefault(monitor =>
                            string.Equals(monitor.Id, setting.MonitorId, StringComparison.OrdinalIgnoreCase))?.Name
                            ?? config.FindMonitor(setting.MonitorId)?.Name ?? "已断开的显示器",
                        brightness = setting.Brightness,
                        contrast = setting.Contrast,
                        volume = setting.Volume,
                        colorTemperature = setting.ColorTemperatureVcp,
                    }).ToArray(),
                }).ToArray(),
                customVcpMappings = config.CustomVcpMappings.Select(mapping => new
                {
                    vcpCode = mapping.VcpCode,
                    value = mapping.Value,
                    customName = mapping.CustomName,
                    applyToAll = mapping.ApplyToAll,
                    targetMonitorId = mapping.TargetMonitorId,
                    targetMonitorName = mapping.ApplyToAll ? "" :
                        config.FindMonitor(mapping.TargetMonitorId)?.Name ?? "未知显示器",
                }).ToArray(),
            };
        }
    }

    private static object DescribeUiMonitor(DisplayMonitorRuntime monitor, DisplayControlSettings config,
        List<(byte VcpCode, int Value, string Name, bool ApplyToAll, string TargetMonitorId)> mappings)
    {
        var pref = config.FindMonitor(monitor.Id);
        return new
        {
            id = monitor.Id,
            number = monitor.MonitorNumber,
            name = monitor.Name,
            gdiDeviceName = monitor.GdiDeviceName,
            communicationMethod = monitor.CommunicationMethod,
            isInternal = monitor.IsInternal,
            canSelectInputSource = monitor.HasChoices(DisplayControlCatalog.VcpInputSource),
            canSelectPowerState = monitor.HasChoices(DisplayControlCatalog.VcpPowerMode),
            canSelectColorTemperature = monitor.HasChoices(DisplayControlCatalog.VcpColorPreset),
            isHidden = pref?.IsHidden ?? false,
            supportsBrightness = monitor.SupportsBrightness,
            supportsContrast = monitor.SupportsContrast,
            supportsVolume = monitor.SupportsVolume,
            supportsInputSource = monitor.SupportsInputSource,
            supportsRotation = monitor.SupportsRotation,
            supportsRefreshRate = monitor.SupportsRefreshRate,
            supportsColorTemperature = monitor.SupportsColorTemperature,
            supportsPowerState = monitor.SupportsPowerState,
            enableContrast = pref?.EnableContrast ?? false,
            enableVolume = pref?.EnableVolume ?? false,
            enableInputSource = pref?.EnableInputSource ?? false,
            enableRotation = pref?.EnableRotation ?? false,
            enableRefreshRate = pref?.EnableRefreshRate ?? false,
            enableColorTemperature = pref?.EnableColorTemperature ?? false,
            enablePowerState = pref?.EnablePowerState ?? false,
            excludedFromSync = config.IsExcluded(monitor.Id),
            brightness = monitor.Brightness,
            contrast = monitor.Contrast,
            volume = monitor.Volume,
            hasBrightness = monitor.HasBrightness,
            hasContrast = monitor.HasContrast,
            hasVolume = monitor.HasVolume,
            colorTemperature = monitor.ColorTemperature,
            colorTemperatureLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpColorPreset,
                monitor.ColorTemperature, mappings, monitor.Id),
            inputSource = monitor.InputSource,
            inputSourceLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpInputSource,
                monitor.InputSource, mappings, monitor.Id),
            powerState = monitor.PowerState,
            powerStateLabel = DisplayControlCatalog.ValueName(DisplayControlCatalog.VcpPowerMode,
                monitor.PowerState, mappings, monitor.Id),
            orientation = monitor.Orientation,
            orientationLabel = DisplayControlCatalog.OrientationName(monitor.Orientation),
            refreshRate = monitor.RefreshRate,
            refreshRates = monitor.RefreshRates.ToArray(),
            sharesDisplaySource = monitor.SharesDisplaySource,
            isDisplaySourceVerified = monitor.IsDisplaySourceVerified,
            capabilities = new
            {
                raw = monitor.CapabilitiesRaw,
                model = monitor.Capabilities.Model,
                type = monitor.Capabilities.Type,
                protocol = monitor.Capabilities.Protocol,
                mccsVersion = monitor.Capabilities.MccsVersion,
                codes = monitor.Capabilities.GetSortedVcpCodes().Select(code => new
                {
                    code = code.FormattedCode,
                    codeValue = (int)code.Code,
                    title = code.FormattedTitle,
                    continuous = code.IsContinuous,
                    values = code.SupportedValues.Select(value => new
                    {
                        value = $"0x{value:X2}",
                        valueNumber = value,
                        name = DisplayControlCatalog.ValueName(code.Code, value, mappings, monitor.Id),
                    }).ToArray(),
                }).ToArray(),
            },
        };
    }

    private static List<(byte VcpCode, int Value, string Name, bool ApplyToAll, string TargetMonitorId)>
        CustomMappingTuples(DisplayControlSettings config) =>
        config.CustomVcpMappings
            .Where(mapping => mapping.VcpCode is >= 0 and <= 255)
            .Select(mapping => ((byte)mapping.VcpCode, mapping.Value, mapping.CustomName,
                mapping.ApplyToAll, mapping.TargetMonitorId))
            .ToList();

    // ---- persisted hardware state -------------------------------------------

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return;
            var json = File.ReadAllText(_statePath);
            var loaded = JsonSerializer.Deserialize<DisplayControlState>(json);
            if (loaded is null) return;
            loaded.Normalize();
            _state = loaded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn("Display state load failed: " + error.GetType().Name);
            _state = new DisplayControlState();
        }
    }

    private void SaveStateNowLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_state, new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.Write(_statePath, stream => stream.Write(bytes));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Display state save failed: " + error.GetType().Name);
        }
    }

    private void ScheduleStateSave()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _stateSaveScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(2000, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            Interlocked.Exchange(ref _stateSaveScheduled, 0);
            if (_disposed) return;
            lock (_sync) SaveStateNowLocked();
        });
    }

    private void SaveMonitorState(string monitorId, string setting, int value)
    {
        if (!_state.Monitors.TryGetValue(monitorId, out var state))
            _state.Monitors[monitorId] = state = new DisplayMonitorSavedState();
        switch (setting)
        {
            case "brightness": state.Brightness = value; break;
            case "contrast": state.Contrast = value; break;
            case "volume": state.Volume = value; break;
            case "colorTemperature": state.ColorTemperature = value; break;
            case "refreshRate": state.RefreshRate = value; break;
        }
    }

    private Dictionary<string, KnownGoodVcpFeature> GetKnownGood(string monitorId)
    {
        lock (_sync)
        {
            if (!_state.Monitors.TryGetValue(monitorId, out var state) || state.KnownGood is null) return [];
            return state.KnownGood.ToDictionary(pair => pair.Key,
                pair => new KnownGoodVcpFeature
                {
                    Code = pair.Value.Code, Current = pair.Value.Current, Maximum = pair.Value.Maximum,
                }, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void StoreKnownGood(string monitorId, Dictionary<string, KnownGoodVcpFeature> knownGood)
    {
        if (knownGood.Count == 0) return;
        bool changed;
        lock (_sync)
        {
            if (!_state.Monitors.TryGetValue(monitorId, out var state))
                _state.Monitors[monitorId] = state = new DisplayMonitorSavedState();
            state.KnownGood ??= new(StringComparer.OrdinalIgnoreCase);
            changed = false;
            foreach (var pair in knownGood)
            {
                if (state.KnownGood.TryGetValue(pair.Key, out var existing) &&
                    existing.Current == pair.Value.Current && existing.Maximum == pair.Value.Maximum) continue;
                state.KnownGood[pair.Key] = pair.Value;
                changed = true;
            }
        }
        if (changed) ScheduleStateSave();
    }

    // ---- crash guard ---------------------------------------------------------

    private string ProbeMarkerPath(string edid)
    {
        var safe = new string(edid.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return Path.Combine(_markerDirectory, $"display-probe-{safe}.lock");
    }

    private void TryWriteMarker(string path, string edid)
    {
        try
        {
            Directory.CreateDirectory(_markerDirectory);
            File.WriteAllText(path, edid);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Display probe marker unavailable: " + error.GetType().Name);
        }
    }

    private static void TryDeleteMarker(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void RecoverCrashMarkers()
    {
        try
        {
            if (!Directory.Exists(_markerDirectory)) return;
            var changed = false;
            foreach (var path in Directory.GetFiles(_markerDirectory, "display-probe-*.lock"))
            {
                var edid = Path.GetFileNameWithoutExtension(path)["display-probe-".Length..].ToUpperInvariant();
                try { if (File.ReadAllText(path).Trim() is { Length: > 0 } content) edid = content.Trim().ToUpperInvariant(); }
                catch { }
                if (edid.Length > 0 && !_state.CrashBlockedEdids.Contains(edid, StringComparer.Ordinal))
                {
                    _state.CrashBlockedEdids.Add(edid);
                    changed = true;
                }
                TryDeleteMarker(path);
            }
            if (changed)
            {
                Log.Warn("Display control skipped a monitor after an interrupted DDC/CI probe.");
                lock (_sync) SaveStateNowLocked();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Display probe recovery failed: " + error.GetType().Name);
        }
    }

    // ---- JSON helpers --------------------------------------------------------

    private static string? ReadText(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryInt(JsonElement payload, string name, out int result)
    {
        result = 0;
        return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }

    private static int ReadInt(JsonElement payload, string name, int fallback = 0) =>
        TryInt(payload, name, out var value) ? value : fallback;

    private static int? ReadNullableInt(JsonElement payload, string name) =>
        TryInt(payload, name, out var value) ? value : null;

    private static bool ReadBool(JsonElement payload, string name, bool fallback = false)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_systemEventsSubscribed)
        {
            try
            {
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch { }
        }
        lock (_discoveryLock)
        {
            _rescanDelay?.Cancel();
            _rescanDelay?.Dispose();
            _rescanDelay = null;
        }
        _stop.Cancel();
        lock (_sync)
        {
            SaveStateNowLocked();
            foreach (var monitor in _monitors)
                if (monitor.Handle != IntPtr.Zero) DdcNative.Destroy(monitor.Handle);
            _monitors.Clear();
        }
        _hardwareGate.Dispose();
        _stop.Dispose();
    }

    private sealed class DisplayMonitorRuntime
    {
        public string Id = "";
        public string Name = "";
        public string GdiDeviceName = "";
        public string CommunicationMethod = "DDC/CI";
        public string InstanceName = "";
        public int MonitorNumber;
        public bool IsInternal;
        public IntPtr Handle;
        public string CapabilitiesRaw = "";
        public VcpCapabilities Capabilities = VcpCapabilities.Empty;
        public bool CanChangeRefreshRate => SupportsRefreshRate && IsDisplaySourceVerified && !SharesDisplaySource;
        public bool HasChoice(byte code, int value) => Capabilities.GetSupportedValues(code)?.Contains(value) == true;
        public bool HasChoices(byte code) => Capabilities.GetSupportedValues(code) is { Count: > 0 };
        public bool IsDisplaySourceVerified;
        public bool SharesDisplaySource;
        public bool SupportsBrightness;
        public bool SupportsContrast;
        public bool SupportsVolume;
        public bool SupportsInputSource;
        public bool SupportsRotation;
        public bool SupportsRefreshRate;
        public bool SupportsColorTemperature;
        public bool SupportsPowerState;
        public int BrightnessVcpMax = 100;
        public int ContrastVcpMax = 100;
        public int VolumeVcpMax = 100;
        public int Brightness = 50;
        public int Contrast = 50;
        public int Volume = 50;
        public bool HasBrightness;
        public bool HasContrast;
        public bool HasVolume;
        public int ColorTemperature = 0x05;
        public int InputSource;
        public int PowerState = 0x01;
        public int Orientation;
        public int RefreshRate = -1;
        public List<int> RefreshRates = [];
    }
}
