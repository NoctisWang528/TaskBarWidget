using System.Globalization;
using Windows.Foundation;

namespace TaskBarWidgets.Media.Peripherals;

internal sealed record WindowsPeripheralNode(
    string Path, string Name, Guid Container, string? Address, string InstanceId,
    string[] HardwareIds, string Kind, bool Present, bool? Connected, bool BluetoothLE,
    bool Bluetooth, object? Battery, bool Pnp = true, bool BatteryService = false,
    bool BatteryProfile = false);

internal static class WindowsPeripheralIdentity
{
    internal static string? Address(string? value)
    {
        if (value is null) return null;
        var compact = value.Replace(":", "").Replace("-", "").Trim();
        return compact.Length == 12 && compact.All(Uri.IsHexDigit) && compact != "000000000000" &&
            !compact.All(c => c is 'f' or 'F')
            ? compact.ToLowerInvariant() : null;
    }

    // Missing containers have no address. A null entry means conflicting targets.
    internal static Func<WindowsPeripheralNode, string?> KeySelector(IReadOnlyList<WindowsPeripheralNode> nodes)
    {
        var addresses = new Dictionary<Guid, string?>();
        foreach (var node in nodes)
        {
            if (!node.Present || node.Container == Guid.Empty || Address(node.Address) is not { } address) continue;
            if (!addresses.TryAdd(node.Container, address) && addresses[node.Container] != address)
                addresses[node.Container] = null;
        }
        return node =>
        {
            var address = Address(node.Address);
            if (address is null && node.Container != Guid.Empty &&
                addresses.TryGetValue(node.Container, out address) && address is null) return null;
            return address is not null ? "bluetooth:" + address
                : node.Container != Guid.Empty ? "container:" + node.Container.ToString("D") : null;
        };
    }

    internal static PeripheralIdentityEvidence Evidence(IReadOnlyList<WindowsPeripheralNode> group)
    {
        var present = group.Where(n => n.Present).ToArray();
        var addresses = present.Select(n => Address(n.Address)).Where(a => a is not null).Distinct().ToArray();
        var containers = present.Select(n => n.Container).Where(c => c != Guid.Empty).Distinct().ToArray();
        if (addresses.Length > 1 || addresses.Length == 0 && containers.Length > 1) return new();

        var address = addresses.SingleOrDefault();
        var bluetooth = present.Where(n => n.Bluetooth && !n.Pnp && !HardwarePath(n.Path) &&
            (Address(n.Address) is not null || n.BluetoothLE && n.BatteryProfile))
            .OrderBy(n => n.Path, StringComparer.Ordinal).FirstOrDefault();
        // A container can lend its address to a sibling for grouping, but that
        // alone cannot tie the sibling's HID collection to the Bluetooth target.
        var batteries = present.Where(n => n.Connected != false && (Percentage(n.Battery).HasValue || n.BatteryService) &&
            Address(n.Address) == address && (bluetooth is null || address is not null || n.Bluetooth))
            .OrderBy(n => n.Path, StringComparer.Ordinal).ThenBy(n => n.InstanceId, StringComparer.Ordinal).ToArray();
        var first = batteries.FirstOrDefault(n => UsablePrimary(n.Path)) ?? batteries.FirstOrDefault();
        var primary = first?.Path ?? bluetooth?.Path ?? "";
        if (!UsablePrimary(primary)) primary = "";

        // Without a target address even two battery nodes may belong to distinct
        // units on a receiver. Keep only paths attested by the same PnP instance.
        var instance = first is not null && FullHidPath(first.InstanceId) ? first.InstanceId : null;
        var seen = new HashSet<string>(StringComparer.Ordinal) { PeripheralIdentityResolver.NormalizeEndpointPath(primary) };
        var paths = batteries.Where(n => address is not null || ReferenceEquals(n, first) ||
                string.Equals(n.InstanceId, instance, StringComparison.OrdinalIgnoreCase))
            .SelectMany(n => new[] { n.Path, n.InstanceId })
            .Where(FullHidPath).Order(StringComparer.Ordinal)
            .Where(p => seen.Add(PeripheralIdentityResolver.NormalizeEndpointPath(p)))
            .Take(7).ToArray();
        return new()
        {
            ContainerId = containers.Length == 1 ? containers[0].ToString("D") : "",
            BluetoothAddress = address ?? "",
            ContainerIsDevice = bluetooth is not null,
            EndpointPath = primary,
            AdditionalEndpointPaths = paths
        };
    }

    private static bool UsablePrimary(string path) => path.Length is > 0 and <= 1024 &&
        path.Trim() == path && !path.Any(char.IsControl) && (!HardwarePath(path) || FullHidPath(path));

    private static bool HardwarePath(string path) =>
        path.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) || path.StartsWith("HID#", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase) || path.StartsWith("USB#", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal);

    private static bool FullHidPath(string path)
    {
        if (path.Length is 0 or > 1024 || path.Any(char.IsWhiteSpace) || path.Any(char.IsControl)) return false;
        if (path.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase))
            return !path.Contains('#') && path.Split('\\') is [_, { Length: > 0 }, { Length: > 0 }];
        if (!path.StartsWith(@"\\?\HID#", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(@"\??\HID#", StringComparison.OrdinalIgnoreCase)) return false;
        return !path.AsSpan(4).Contains('\\') &&
            path.Split('#') is [_, { Length: > 0 }, { Length: > 0 } instance, var interfaceClass] &&
            !Guid.TryParse(instance, out _) &&
            interfaceClass.Equals("{4d1e55b2-f16f-11cf-88cb-001111000030}", StringComparison.OrdinalIgnoreCase);
    }

    internal static int? Percentage(object? value) => value switch
    {
        byte n when n <= 100 => n,
        ushort n when n <= 100 => n,
        uint n when n <= 100 => (int)n,
        int n when n is >= 0 and <= 100 => n,
        _ => null
    };

    internal static PeripheralBatteryReading? Capacity(int? remaining, int? full, bool? charging)
    {
        if (remaining is >= 0 && full is > 0 && remaining <= full)
            return new() { Percentage = (int)Math.Round(100d * remaining.Value / full.Value), Charging = charging };
        return charging == true ? new() { Charging = true } : null;
    }

    // Stable attribute/node ordering only labels batteries; it is never a device identity.
    internal static PeripheralBatteryReading[] Roles(IEnumerable<(string Key, PeripheralBatteryReading Reading)> values)
    {
        var ordered = values.OrderBy(v => v.Key, StringComparer.Ordinal).ToArray();
        return ordered.Select((v, i) => v.Reading with
        {
            Role = !string.IsNullOrWhiteSpace(v.Reading.Role) && v.Reading.Role is not ("main" or "unknown")
                ? v.Reading.Role : ordered.Length == 1 ? "main" : "battery" + (i + 1).ToString(CultureInfo.InvariantCulture)
        }).ToArray();
    }
}

internal static class WindowsPeripheralHistory
{
    internal static void Remember(Dictionary<string, PeripheralDeviceSnapshot> known,
        PeripheralDeviceSnapshot device, IReadOnlySet<string> present)
    {
        if (!known.ContainsKey(device.Id) && known.Count >= 256)
        {
            var victim = known.Values.OrderBy(d => d.State == "disconnected" ? 0 : !present.Contains(d.Id) ? 1 : 2)
                .ThenBy(d => d.UpdatedAt).First();
            if (!present.Contains(device.Id) && present.Contains(victim.Id) && victim.State != "disconnected") return;
            known.Remove(victim.Id);
        }
        known[device.Id] = device;
    }

    internal static PeripheralDeviceSnapshot[] CurrentFirst(IEnumerable<PeripheralDeviceSnapshot> devices, IReadOnlySet<string> present) =>
        devices.OrderByDescending(d => present.Contains(d.Id)).ThenBy(d => d.State == "disconnected").Take(256).ToArray();
}

// One serialized I/O owner. Cancellation may outlive a public call; no replacement
// I/O is admitted until that owner and its native cancellation/cleanup have settled.
internal sealed class WindowsPeripheralLifetime
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly HashSet<Task> _calls = [];
    private readonly Queue<Action> _retired = [];
    private readonly TimeSpan _shutdownBudget;
    private Task _pending = Task.CompletedTask;
    private Task _cleanup = Task.CompletedTask;
    private Task _blockedCall = Task.CompletedTask;
    private Task _completion = Task.CompletedTask;
    private Task? _dispose;
    private bool _disposed;
    private bool _cleanupRunning;

    internal WindowsPeripheralLifetime(TimeSpan? shutdownBudget = null) =>
        _shutdownBudget = shutdownBudget ?? TimeSpan.FromSeconds(2);
    internal Task Completion { get { lock (_sync) return _completion; } }
    internal bool Quarantined { get { lock (_sync) return !_pending.IsCompleted || !_blockedCall.IsCompleted; } }

    internal Task WaitNative(CancellationToken token)
    {
        lock (_sync) return _pending.WaitAsync(token);
    }

    internal Task<T> Run<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pending.IsCompleted || !_blockedCall.IsCompleted)
                return Task.FromException<T>(new TimeoutException("Windows peripheral I/O is still settling."));
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            linked.CancelAfter(TimeSpan.FromSeconds(30));
            var callToken = linked.Token;
            var cleanup = _cleanup;
            var task = Task.Run(async () =>
            {
                try
                {
                    await cleanup.WaitAsync(callToken).ConfigureAwait(false);
                    await _gate.WaitAsync(callToken).ConfigureAwait(false);
                    try
                    {
                        await WaitNative(callToken).ConfigureAwait(false);
                        callToken.ThrowIfCancellationRequested();
                        return await action(callToken).ConfigureAwait(false);
                    }
                    finally { _gate.Release(); }
                }
                finally { linked.Dispose(); }
            });
            _calls.Add(task);
            _ = task.ContinueWith(t => { _ = t.Exception; lock (_sync) _calls.Remove(t); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return BoundCall();

            async Task<T> BoundCall()
            {
                try { return await task.WaitAsync(callToken).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    lock (_sync) if (!task.IsCompleted) _blockedCall = task;
                    throw;
                }
            }
        }
    }

    // Factories prevent starting a native operation before an older cancellation settles.
    internal async Task<T> Await<T>(Func<IAsyncOperation<T>> start, CancellationToken token, Action<T>? disposeLate = null)
    {
        await WaitNative(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var operation = start();
        var task = operation.AsTask();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var result = await task.WaitAsync(deadline.Token).ConfigureAwait(false);
            operation.Close();
            return result;
        }
        catch
        {
            // Cancel can itself enter a driver. There is only one cancellation task,
            // and the provider stays quarantined until it AND the result have settled.
            var cancel = Task.Run(() => { try { operation.Cancel(); } catch { } });
            var drain = Drain();
            lock (_sync) _pending = drain;
            throw;

            async Task Drain()
            {
                try
                {
                    try { var result = await task.ConfigureAwait(false); disposeLate?.Invoke(result); }
                    catch { }
                    await cancel.ConfigureAwait(false);
                }
                finally { try { operation.Close(); } catch { } }
            }
        }
    }

    // Retain handles until their in-flight operation settles. One cleanup owner,
    // no per-handle retry threads and no disposal of objects still used by native I/O.
    internal Task Retire(Action release)
    {
        lock (_sync)
        {
            _retired.Enqueue(release);
            if (!_cleanupRunning) { _cleanupRunning = true; _cleanup = Task.Run(CleanRetired); }
            return _cleanup;
        }
    }

    private async Task CleanRetired()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                Task pending;
                lock (_sync) pending = _pending;
                await pending.ConfigureAwait(false);
                Action[] releases;
                lock (_sync)
                {
                    if (_retired.Count == 0) { _cleanupRunning = false; return; }
                    releases = _retired.ToArray();
                    _retired.Clear();
                }
                foreach (var release in releases) { try { release(); } catch { } }
            }
        }
        finally { _gate.Release(); }
    }

    internal ValueTask DisposeAsync(Func<Task> stop)
    {
        lock (_sync)
        {
            if (_dispose is not null) return new(_dispose);
            _disposed = true;
            _completion = Task.Run(async () =>
            {
                // Stop event producers immediately, independently of a poisoned I/O owner.
                var stopping = Task.Run(stop);
                await _shutdown.CancelAsync().ConfigureAwait(false);
                Task[] calls;
                lock (_sync) calls = _calls.ToArray();
                try { await Task.WhenAll(calls).ConfigureAwait(false); } catch { }
                Task pending;
                lock (_sync) pending = _pending;
                await pending.ConfigureAwait(false);
                await stopping.ConfigureAwait(false);
                while (true)
                {
                    Task cleanup;
                    lock (_sync) cleanup = _cleanup;
                    await cleanup.ConfigureAwait(false);
                    lock (_sync)
                    {
                        if (ReferenceEquals(cleanup, _cleanup) && !_cleanupRunning && _retired.Count == 0) break;
                        if (!_cleanupRunning)
                        {
                            _cleanupRunning = true;
                            _cleanup = Task.Run(CleanRetired);
                        }
                    }
                }
                _shutdown.Dispose();
                _gate.Dispose();
            });
            _ = _completion.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
            _dispose = BoundShutdown(_completion);
            return new(_dispose);
        }
    }

    private async Task BoundShutdown(Task completion)
    {
        try { await completion.WaitAsync(_shutdownBudget).ConfigureAwait(false); }
        catch (TimeoutException) { } // The single retained completion owns all late cleanup.
    }
}
