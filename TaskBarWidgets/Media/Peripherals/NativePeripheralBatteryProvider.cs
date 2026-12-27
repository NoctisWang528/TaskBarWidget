using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TaskBarWidgets.Media.Peripherals;

// HID metadata and vendor I/O can block inside a driver. Only this owned helper
// may be terminated on timeout; the desktop host and users' applications aren't touched.
internal sealed class NativePeripheralBatteryProvider(string applicationRoot, bool vigilWatt = false) : IPeripheralBatteryProvider, IPeripheralBatteryIdle, IPeripheralBatteryRetirements
{
    private const int MaximumLineCharacters = 1024 * 1024;
    private readonly string _executable = vigilWatt ? Path.Combine(applicationRoot, "Media", "PeripheralHost", "TaskBarWidgets.PeripheralHost.exe")
        : Path.Combine(applicationRoot, "TaskBarWidgets.PeripheralProbe.exe");
    private string[] _excludedPaths = [];
    internal string[] ClaimedPaths { get; private set; } = [];
    internal JsonElement[] Diagnostics { get; private set; } = [];
    internal bool HasLiveProcess => _process is { HasExited: false };
    internal void ExcludePaths(IEnumerable<string> paths) => _excludedPaths = paths.Select(p => p.ToLowerInvariant()).Distinct().Take(4096).ToArray();
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Dictionary<string, string> _identities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _queryIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hostRoutes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PeripheralDeviceSnapshot> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _initializations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _quarantine = new(StringComparer.Ordinal);
    private string? _inProgress;
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _process;
    private Task? _drainErrors;
    private int _requestId;
    private bool _disposed;
    private bool _stopping;
    private volatile bool _vendorExtensions;
    private DateTimeOffset _lastUse;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public event Action? DevicesChanged { add { } remove { } }
    public IReadOnlySet<string> RetiredDeviceIds { get; private set; } = new HashSet<string>(StringComparer.Ordinal);

    internal void Configure(PeripheralBatterySettings settings) => _vendorExtensions = settings.VendorExtensionsEnabled;

    public Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken cancellationToken) =>
        QueryAsync("discover", [], _vendorExtensions, cancellationToken);

    public Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> deviceIds,
        PeripheralBatterySettings settings, CancellationToken cancellationToken) =>
        QueryAsync("read", deviceIds, settings.VendorExtensionsEnabled, cancellationToken);

    private async Task<IReadOnlyList<PeripheralDeviceSnapshot>> QueryAsync(string operation,
        IEnumerable<string> ids, bool vendorExtensions, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _serial.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (operation == "read" && !ids.Any()) return [];
            var requested = vigilWatt && operation == "read" ? ResolveHostIds(ids) : null;
            if (requested is { Count: 0 }) return [];
            if (!File.Exists(_executable)) throw new FileNotFoundException("外设采集组件缺失。", _executable);
            var expired = _quarantine.Where(p => p.Value <= DateTimeOffset.UtcNow).Select(p => p.Key).ToArray();
            foreach (var identity in expired) _quarantine.Remove(identity);
            var started = StartProcess();
            if (vigilWatt && (started || expired.Length != 0 || operation == "discover")) _hostRoutes.Clear();
            if (!vigilWatt && (started || expired.Length != 0) && operation == "read")
                await ExecuteAsync("discover", [], vendorExtensions, linked.Token).ConfigureAwait(false);
            var result = requested is null
                ? await ExecuteAsync(operation, ids, vendorExtensions, linked.Token).ConfigureAwait(false)
                : await ReadHostAsync(requested, vendorExtensions, linked.Token).ConfigureAwait(false);
            if (operation == "discover" && !vigilWatt)
            {
                var receivers = result.Where(d => d.Source is "hidpp20" or "razer-dock" &&
                    _identities.TryGetValue(d.Id, out var key) && !key.Contains("|unit=", StringComparison.Ordinal)).ToArray();
                var receiverIds = receivers.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
                var devices = result.Where(d => !receiverIds.Contains(d.Id)).ToDictionary(d => d.Id, StringComparer.Ordinal);
                foreach (var receiver in receivers)
                {
                    var parent = _identities[receiver.Id];
                    // A receiver proves presence, not whether every paired unit is
                    // awake. Keep its known units stale until they answer again.
                    foreach (var cached in _known.Values.Where(d => d.Source == receiver.Source &&
                        _identities.TryGetValue(d.Id, out var key) && IsReceiverChild(receiver.Source, parent, key)))
                        devices.TryAdd(cached.Id, cached with { State = "unavailable", Stale = true });
                    if (!receiver.CanRead) continue;
                    var units = await ExecuteAsync("identify", [receiver.Id], vendorExtensions, linked.Token).ConfigureAwait(false);
                    foreach (var unit in units.Where(d => d.Source == receiver.Source &&
                        _identities.TryGetValue(d.Id, out var key) && IsReceiverChild(receiver.Source, parent, key))) devices[unit.Id] = unit;
                }
                result = devices.Values.ToArray();
            }
            _lastUse = DateTimeOffset.UtcNow;
            ScheduleIdle();
            return result;
        }
        catch (OperationCanceledException) when (!linked.IsCancellationRequested)
        {
            QuarantineInProgress();
            await StopProcessAsync().ConfigureAwait(false);
            throw new TimeoutException("外设采集超时，已回收采集进程。");
        }
        catch
        { await StopProcessAsync().ConfigureAwait(false); throw; }
        finally { _serial.Release(); }
    }

    private void QuarantineInProgress()
    {
        if (!string.IsNullOrEmpty(_inProgress) && _quarantine.Count < 256)
            _quarantine[_inProgress] = DateTimeOffset.UtcNow.AddMinutes(15);
    }

    // Empty deviceIds means full discovery to PeripheralHost. Resolve aliases
    // before launch and require a known child query for cold recovery.
    private Dictionary<string, string> ResolveHostIds(IEnumerable<string> ids)
    {
        var requested = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!_identities.TryGetValue(id, out var identity)) continue;
            var canonical = _queryIds.ContainsKey(id) ? id : PeripheralIdentity.FromKey(identity);
            if (_identities.GetValueOrDefault(canonical) != identity) continue;
            if (_queryIds.ContainsKey(canonical) || _hostRoutes.Contains(canonical) && HasLiveProcess)
                requested.TryAdd(canonical, id);
        }
        return requested;
    }

    private async Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadHostAsync(
        Dictionary<string, string> requested, bool vendorExtensions, CancellationToken token)
    {
        // A restarted host only knows the slots requested since that restart.
        var missing = requested.Keys.Where(id => !_hostRoutes.Contains(id) && _queryIds.ContainsKey(id)).ToArray();
        var result = new List<PeripheralDeviceSnapshot>();
        if (missing.Length != 0)
        {
            // HostEngine polls during discovery. Only this call's bounded recovery
            // can satisfy a read. A separate DiscoverAsync has no cycle guarantee.
            var since = DateTimeOffset.UtcNow;
            var found = await ExecuteAsync("discover", missing, vendorExtensions, token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            result.AddRange(found.Where(d => d is { State: "online", Stale: false, CanRead: true } &&
                d.UpdatedAt >= since && d.UpdatedAt <= now &&
                d.Batteries.Any(b => b.Percentage is >= 0 and <= 100)));
        }
        var remaining = requested.Keys.Except(result.Select(d => d.Id), StringComparer.Ordinal).ToArray();
        if (remaining.Length != 0)
        {
            try { result.AddRange(await ExecuteAsync("read", remaining, vendorExtensions, token).ConfigureAwait(false)); }
            catch (Exception error) when (result.Count != 0 &&
                error is IOException or InvalidDataException or JsonException or OperationCanceledException)
            {
                // Keep this cycle's verified readings. The service backs off missing IDs.
                token.ThrowIfCancellationRequested();
                if (error is OperationCanceledException) QuarantineInProgress();
                await StopProcessAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var reason = error is OperationCanceledException ? nameof(TimeoutException) : error.GetType().Name;
                Diagnostics = Diagnostics.Prepend(JsonSerializer.SerializeToElement(
                    new { protocol = "vigil-watt", state = "failed", reason })).Take(512).ToArray();
            }
        }
        return result.Select(d => requested[d.Id] == d.Id ? d : d with { Id = requested[d.Id] }).ToArray();
    }

    private async Task<IReadOnlyList<PeripheralDeviceSnapshot>> ExecuteAsync(string operation,
        IEnumerable<string> ids, bool vendorExtensions, CancellationToken token)
    {
            _inProgress = null;
            var requestId = ++_requestId;
            var selectedIds = ids.Where(_identities.ContainsKey).ToArray();
            var selected = selectedIds.Select(id => _identities[id]).ToArray();
            var recovery = vigilWatt && operation == "discover" && selected.Length != 0;
            var request = JsonSerializer.Serialize(new { version = 1, requestId, operation, deviceIds = selected,
                queryIds = selectedIds.Where(_queryIds.ContainsKey).Select(id => _queryIds[id]).ToArray(),
                vendorExtensionsEnabled = vendorExtensions, attemptedInitializations = _initializations.ToArray(),
                excludedIdentities = _quarantine.Keys.Concat(_excludedPaths).ToArray(), excludedPaths = _excludedPaths }, Json);
            // Progress messages make it possible to distinguish a bad interface;
            // they never extend the total budget indefinitely.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            var budget = selectedIds.Sum(id => _known.GetValueOrDefault(id)?.Source switch
                { "hidpp20" => 20, "razer-dock" => 30, "langtu-t98-status" => 7, _ => 5 });
            timeout.CancelAfter(TimeSpan.FromSeconds(operation == "discover" ? (vigilWatt ? 60 : 15) : Math.Clamp(budget, 8, 60)));
            await _process!.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            ProbeReply? reply;
            while (true)
            {
                var line = await ReadBoundedLineAsync(_process.StandardOutput, timeout.Token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var wireVersion) || wireVersion != 1 ||
                    !root.TryGetProperty("requestId", out var correlation) || !correlation.TryGetInt32(out var correlatedId) || correlatedId != requestId)
                    throw new InvalidDataException("外设采集响应不匹配。");
                if (root.TryGetProperty("event", out var eventName))
                {
                    if (eventName.GetString() == "initialized" && root.TryGetProperty("identity", out var initialized))
                        RememberInitialization(initialized.GetString());
                    if (eventName.GetString() == "progress" && root.TryGetProperty("identity", out var progress))
                        _inProgress = progress.GetString() is { Length: > 0 and <= 4096 } identity ? identity : null;
                    continue;
                }
                reply = JsonSerializer.Deserialize<ProbeReply>(line, Json);
                if (reply is null || reply.Version != 1 || reply.RequestId != requestId)
                    throw new InvalidDataException("外设采集响应不匹配。");
                break;
            }
            // Bounded discovery reports claims only for the requested paths.
            var additionalRoutes = recovery && _hostRoutes.Count != 0;
            if (vigilWatt) ClaimedPaths = (reply.ClaimedPaths ?? []).Where(p => p is { Length: > 0 and <= 4096 })
                .Union(additionalRoutes ? ClaimedPaths : [], StringComparer.OrdinalIgnoreCase).Take(4096).ToArray();
            var diagnostics = (reply.Diagnostics ?? []).Where(d => d.ValueKind == JsonValueKind.Object).Take(512).Select(d => d.Clone()).ToArray();
            Diagnostics = operation == "discover" && !additionalRoutes ? diagnostics : Diagnostics.Concat(diagnostics)
                .GroupBy(d => d.TryGetProperty("path", out var path) ? path.ToString() : d.ToString(), StringComparer.OrdinalIgnoreCase)
                .Take(512).Select(group => JsonSerializer.SerializeToElement(group.SelectMany(d => d.EnumerateObject())
                    .GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Last().Value.Clone()), Json)).ToArray();
            foreach (var key in reply.Initialized ?? []) RememberInitialization(key);
            if (!string.IsNullOrWhiteSpace(reply.Error) && (reply.Devices?.Length ?? 0) == 0)
                throw new IOException("外设采集失败。" + reply.Error[..Math.Min(160, reply.Error.Length)]);
            var result = new List<PeripheralDeviceSnapshot>();
            foreach (var item in (reply.Devices ?? []).Take(256))
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Identity) || item.Identity.Length > 1024 || string.IsNullOrWhiteSpace(item.Name)) continue;
                if (operation == "identify" && !selectedIds.Any(selectedId =>
                    _known.GetValueOrDefault(selectedId)?.Source == item.Source &&
                    IsReceiverChild(item.Source, _identities[selectedId], item.Identity))) continue;
                if ((operation == "read" || recovery) && !selected.Contains(item.Identity, StringComparer.Ordinal)) continue;
                var id = PeripheralIdentity.FromKey(item.Identity);
                if (recovery && (item.QueryId != _queryIds.GetValueOrDefault(id) ||
                    item.Source != _known.GetValueOrDefault(id)?.Source || !string.IsNullOrEmpty(reply.Error))) continue;
                if (!_identities.ContainsKey(id) && _identities.Count >= 1024)
                {
                    var retired = _identities.Keys.First(key => !_known.ContainsKey(key));
                    _identities.Remove(retired);
                    _queryIds.Remove(retired);
                }
                _identities[id] = item.Identity;
                if (vigilWatt)
                {
                    _hostRoutes.Add(id);
                    if (item.QueryId is { Length: > 0 and <= 1024 }) _queryIds[id] = item.QueryId;
                    else if (operation == "discover") _queryIds.Remove(id);
                }
                var legacyIds = new List<string>(4);
                foreach (var key in (item.LegacyIdentities ?? []).Take(4))
                {
                    if (string.IsNullOrWhiteSpace(key) || key.Length > 1024) continue;
                    var alias = PeripheralIdentity.FromKey(key);
                    if (alias == id || legacyIds.Contains(alias)) continue;
                    if (_identities.TryGetValue(alias, out var target) ? target != item.Identity : _identities.Count >= 1024) continue;
                    _identities[alias] = item.Identity;
                    legacyIds.Add(alias);
                }
                if (operation == "read")
                    id = selectedIds.FirstOrDefault(selectedId => _identities.GetValueOrDefault(selectedId) == item.Identity) ?? id;
                var name = item.Name;
                var modelIdentity = item.Source == "rog_omni_keyboard" && item.ModelIdentityConfirmed &&
                    item.State is "online" or "unavailable" && IsOmniModelIdentity(item.Identity, item.ModelIdentity)
                    ? item.ModelIdentity : null;
                var modelIdentityConfirmed = modelIdentity is not null;
                var freshReading = item.State == "online" && !item.Stale &&
                    (item.Batteries ?? []).Any(b => b.Percentage is >= 0 and <= 100);
                // The native Omni reader supplies a specific name only after proving
                // its paired model. A new valid but unmapped model deliberately resets
                // this to neutral; discovery/failed reads must not erase the last name.
                if (item.Source == "rog_omni_keyboard" && !modelIdentityConfirmed &&
                    (operation == "discover" || !freshReading) && _known.TryGetValue(id, out var previous) &&
                    previous.Source == item.Source)
                {
                    modelIdentity = previous.ModelIdentity;
                    if (name == "ROG Omni keyboard" && previous.Name != "ROG Omni keyboard") name = previous.Name;
                }
                var device = new PeripheralDeviceSnapshot { Id = id, Name = name, Kind = item.Kind,
                    Brand = PeripheralIdentity.Brand(item.Name, item.Identity, item.Source),
                    LegacyIds = legacyIds.ToArray(), Identity = vigilWatt ? item.IdentityEvidence :
                        NativeEvidence(item.Identity, item.IdentityEvidence),
                    NameQuality = item.NameQuality, KindQuality = item.KindQuality,
                    Connection = item.Connection, State = item.State, CanRead = item.CanRead,
                    Batteries = item.Batteries ?? [], UpdatedAt = item.UpdatedAt,
                    Stale = item.State != "online" || item.Stale, Source = item.Source, Compatibility = item.Compatibility,
                    ModelIdentity = modelIdentity, ModelIdentityConfirmed = modelIdentityConfirmed };
                result.Add(device);
                _known.Remove(id); _known[id] = device;
                if (_known.Count > 256) _known.Remove(_known.Keys.First());
            }
            if (operation == "discover" && string.IsNullOrEmpty(reply.Error))
            {
                RetiredDeviceIds = (reply.RetiredIdentities ?? []).Where(IsRetiredRogReceiverIdentity)
                    .Take(256).Select(PeripheralIdentity.FromKey).ToHashSet(StringComparer.Ordinal);
                foreach (var retired in RetiredDeviceIds) { _known.Remove(retired); _identities.Remove(retired); _queryIds.Remove(retired); }
            }
            if (operation == "discover" && !recovery && _quarantine.Count != 0)
            {
                // Quarantined interfaces weren't inspected; their absence is not
                // evidence of a physical disconnect. A complete later discovery resolves it.
                var found = result.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
                result.AddRange(_known.Values.Where(d => !found.Contains(d.Id)).Select(d => d with { State = "unavailable", Stale = true }));
            }
            return result;
    }

    // SelectUnique adds the path only while duplicate keys are present.
    // Keep the full channel key (including PID), never the receiver's unit.
    internal static PeripheralIdentityEvidence? NativeEvidence(string identity, PeripheralIdentityEvidence? evidence)
    {
        const string prefix = "hid:v1|serial=";
        if (evidence is null || string.IsNullOrWhiteSpace(evidence.EndpointPath) ||
            !string.IsNullOrEmpty(evidence.UnitId) || !string.IsNullOrEmpty(evidence.UnitScope) ||
            identity.Contains("|unit=", StringComparison.Ordinal) ||
            !identity.StartsWith(prefix, StringComparison.Ordinal) || identity.IndexOf('|', prefix.Length) <= prefix.Length)
            return evidence;

        const string suffix = "|endpoint=";
        var endpoint = identity.IndexOf(suffix, StringComparison.Ordinal);
        if (endpoint >= 0 && string.IsNullOrWhiteSpace(identity[(endpoint + suffix.Length)..])) return evidence;
        return evidence with
        {
            NativeSerialId = PeripheralIdentity.FromKey(endpoint < 0 ? identity : identity[..endpoint]),
            SerialCollision = endpoint >= 0
        };
    }

    private void RememberInitialization(string? identity)
    {
        if (identity is { Length: > 0 and <= 1024 } && _initializations.Count < 4096) _initializations.Add(identity);
    }

    internal static bool IsHidppChild(string parent, string identity)
    {
        var prefix = parent + "|unit=";
        if (!identity.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var unit = identity[prefix.Length..];
        return unit.Length == 27 && unit[8..15] == "|model=" && unit[..8] is not ("00000000" or "ffffffff") &&
            unit[15..] != "000000000000" && (unit[..8] + unit[15..]).All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    private static bool IsReceiverChild(string source, string parent, string identity) => source switch
    {
        "hidpp20" => IsHidppChild(parent, identity),
        "razer-dock" => IsRazerDockChild(parent, identity),
        _ => false
    };

    internal static bool IsRazerDockChild(string parent, string identity)
    {
        var prefix = parent + "|unit=pid=00e3;serial=";
        if (!identity.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var hex = identity[prefix.Length..];
        if (hex.Length is < 8 or > 44 || hex.Length % 2 != 0 ||
            !hex.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        var serial = Encoding.ASCII.GetString(Convert.FromHexString(hex));
        return serial.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z') &&
            !serial.All(c => c == serial[0]) && !serial.StartsWith("UNKWN", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsRetiredRogReceiverIdentity(string identity)
    {
        const string suffix = "|vid=0b05|pid=1ace|mi=2|usage=ff01:0001|channel=rog-report3";
        if (identity is null || identity.Length > 1024 || !identity.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var transport = identity[..^suffix.Length];
        const string serialPrefix = "hid:v1|serial=", containerPrefix = "hid:v1|container=";
        if (transport.StartsWith(serialPrefix, StringComparison.Ordinal))
        {
            var serial = transport[serialPrefix.Length..];
            return serial.Length is >= 2 and <= 256 && serial.Length % 2 == 0 &&
                serial.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        }
        return transport.StartsWith(containerPrefix, StringComparison.Ordinal) &&
            Guid.TryParse(transport[containerPrefix.Length..], out _);
    }

    internal static bool IsOmniModelIdentity(string identity, string? model)
    {
        if (model is null) return false;
        // These are protocol-confirmed paired PIDs, not receiver USB IDs or names.
        var supported = identity.Contains("|vid=0b05|pid=1ace|", StringComparison.Ordinal)
            ? new[] { 0x1a85, 0x1b42, 0x1cf1, 0x1ab0, 0x1b7a, 0x1b06 }
            : identity.Contains("|vid=0b05|pid=1ad0|", StringComparison.Ordinal)
                ? new[] { 0x1c12, 0x1a85, 0x1b42, 0x1c25, 0x1cf1, 0x1da4 } : [];
        return supported.Any(pid => model == pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private bool StartProcess()
    {
        if (_stopping && _process is { HasExited: false }) throw new IOException("外设采集组件仍在退出，稍后重试。");
        if (_process is { HasExited: false }) return false;
        _process?.Dispose();
        _stopping = false;
        var start = new ProcessStartInfo(_executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(_executable)! };
        start.ArgumentList.Add("--parent-pid"); start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _process = Process.Start(start) ?? throw new IOException("无法启动外设采集组件。");
        // Drain bounded chunks rather than collecting unbounded device diagnostics.
        _drainErrors = DrainAsync(_process.StandardError);
        return true;
    }

    private async Task StopProcessAsync()
    {
        var process = _process;
        if (process is null) return;
        _stopping = true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!process.HasExited)
            {
                // Close the pipe without a synchronous StreamWriter flush into a
                // stalled reader. A retiring worker blocks replacement until it exits.
                process.StandardInput.BaseStream.Dispose();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); }
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            if (_drainErrors is not null) await _drainErrors.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        finally
        {
            if (process.HasExited)
            { process.Dispose(); _process = null; _drainErrors = null; _stopping = false; }
        }
    }

    private System.Threading.Timer? _idleStop;
    private void ScheduleIdle()
    {
        _idleStop ??= new System.Threading.Timer(_ => _ = StopIfIdleAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _idleStop.Change(TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
    }

    private async Task StopIfIdleAsync()
    {
        if (!await _serial.WaitAsync(0).ConfigureAwait(false)) return;
        try { if (!_disposed && DateTimeOffset.UtcNow - _lastUse >= TimeSpan.FromSeconds(89)) await StopProcessAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        { Trace.WriteLine("Peripheral idle cleanup: " + error.GetType().Name); }
        finally { _serial.Release(); }
    }

    private static async Task DrainAsync(StreamReader reader)
    {
        try { var buffer = new char[1024]; while (await reader.ReadAsync(buffer).ConfigureAwait(false) != 0) { } }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    internal static async Task<string> ReadBoundedLineAsync(StreamReader reader, CancellationToken token)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (true)
        {
            if (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) == 0) throw new EndOfStreamException();
            if (buffer[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= MaximumLineCharacters) throw new InvalidDataException("外设采集响应过大。");
            line.Append(buffer[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _serial.WaitAsync().ConfigureAwait(false);
        try { if (_disposed) return; _disposed = true; _idleStop?.Dispose(); await StopProcessAsync().ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    public async Task SuspendAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try { _idleStop?.Change(Timeout.Infinite, Timeout.Infinite); await StopProcessAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        { Trace.WriteLine("Peripheral demand cleanup: " + error.GetType().Name); }
        finally { _serial.Release(); }
    }

    private sealed record ProbeReply
    {
        public int Version { get; init; }
        public int RequestId { get; init; }
        public ProbeDevice[] Devices { get; init; } = [];
        public string[]? Initialized { get; init; }
        public string[]? RetiredIdentities { get; init; }
        public string[]? ClaimedPaths { get; init; }
        public JsonElement[]? Diagnostics { get; init; }
        public string Error { get; init; } = "";
    }
    private sealed record ProbeDevice
    {
        public string Identity { get; init; } = "";
        public string QueryId { get; init; } = "";
        public string[]? LegacyIdentities { get; init; }
        public PeripheralIdentityEvidence? IdentityEvidence { get; init; }
        public int NameQuality { get; init; }
        public int KindQuality { get; init; }
        public string Name { get; init; } = "";
        public string Kind { get; init; } = "unknown";
        public string Connection { get; init; } = "usb-2.4g";
        public string State { get; init; } = "unavailable";
        public PeripheralBatteryReading[] Batteries { get; init; } = [];
        public DateTimeOffset? UpdatedAt { get; init; }
        public bool Stale { get; init; }
        public bool CanRead { get; init; }
        public string Source { get; init; } = "hid";
        public string Compatibility { get; init; } = "implemented";
        public bool ModelIdentityConfirmed { get; init; }
        public string? ModelIdentity { get; init; }
    }
}
