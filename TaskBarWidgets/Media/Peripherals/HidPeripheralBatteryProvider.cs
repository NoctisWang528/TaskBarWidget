using System.IO;
using System.Text.Json;

namespace TaskBarWidgets.Media.Peripherals;

// The two helpers share an ownership boundary. A failed/retiring helper must
// release its handles before an interface is assigned to another implementation.
internal sealed class HidPeripheralBatteryProvider(string applicationRoot) : IPeripheralBatteryProvider, IPeripheralBatteryIdle, IPeripheralBatteryRetirements
{
    private readonly NativePeripheralBatteryProvider _vigil = new(applicationRoot, vigilWatt: true);
    private readonly NativePeripheralBatteryProvider _native = new(applicationRoot);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HashSet<string> _vigilIds = new(StringComparer.Ordinal);
    private HashSet<string> _nativeIds = new(StringComparer.Ordinal);
    private string[] _ownedPaths = [];
    internal string[] OwnedPaths => Volatile.Read(ref _ownedPaths);
    private JsonElement[] _diagnostics = [];
    public event Action? DevicesChanged { add { } remove { } }
    public IReadOnlySet<string> RetiredDeviceIds => _native.RetiredDeviceIds;

    internal JsonElement[] Diagnostics => Volatile.Read(ref _diagnostics);
    internal void Configure(PeripheralBatterySettings settings) => _native.Configure(settings);

    public async Task<IReadOnlyList<PeripheralDeviceSnapshot>> DiscoverAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _native.SuspendAsync().ConfigureAwait(false);
            await _vigil.SuspendAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (_native.HasLiveProcess || _vigil.HasLiveProcess)
                throw new IOException("外设采集组件仍在退出，稍后重试。");
            _vigil.ExcludePaths([]);
            IReadOnlyList<PeripheralDeviceSnapshot> upstream = [];
            string? failure = null;
            try { upstream = await _vigil.DiscoverAsync(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (_vigil.HasLiveProcess) throw;
                failure = ex.GetType().Name;
            }
            token.ThrowIfCancellationRequested();
            _native.ExcludePaths(failure is null ? _vigil.ClaimedPaths : []);
            var fallback = await _native.DiscoverAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // A helper restarted by its idle timeout must not rediscover interfaces
            // already assigned to fallback until the next complete discovery pass.
            _vigil.ExcludePaths(fallback.Select(d => d.Identity?.EndpointPath ?? "").Where(p => p.Length > 0));
            var fallbackPaths = fallback.Select(d => PeripheralIdentityResolver.NormalizeEndpointPath(d.Identity?.EndpointPath)).Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal);
            var verifiedPaths = _vigil.ClaimedPaths.Select(PeripheralIdentityResolver.NormalizeEndpointPath).ToHashSet(StringComparer.Ordinal);
            upstream = upstream.Where(d => verifiedPaths.Contains(PeripheralIdentityResolver.NormalizeEndpointPath(d.Identity?.EndpointPath))
                || !fallbackPaths.Contains(PeripheralIdentityResolver.NormalizeEndpointPath(d.Identity?.EndpointPath))).ToArray();
            Volatile.Write(ref _ownedPaths, _vigil.ClaimedPaths.Concat(fallback.Select(d => d.Identity?.EndpointPath ?? "")).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            _vigilIds = upstream.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            _nativeIds = fallback.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            CaptureDiagnostics(failure);
            return upstream.Concat(fallback).ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<PeripheralDeviceSnapshot>> ReadAsync(IReadOnlySet<string> ids,
        PeripheralBatterySettings settings, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var upstream = ids.Where(_vigilIds.Contains).ToHashSet(StringComparer.Ordinal);
            var fallback = ids.Where(_nativeIds.Contains).ToHashSet(StringComparer.Ordinal);
            if (upstream.Count == 0) await _vigil.SuspendAsync().ConfigureAwait(false);
            var batch = await ReadAssignedAsync((_vigil, upstream), (_native, fallback),
                () => _native.ExcludePaths(_vigil.ClaimedPaths), settings, token).ConfigureAwait(false);
            CaptureDiagnostics(batch.VigilFailure, batch.NativeFailure);
            return batch.Devices;
        }
        finally { _gate.Release(); }
    }

    // Missing IDs are marked stale and backed off by PeripheralBatteryService.
    // A read failure neither transfers ownership nor requests rediscovery.
    internal static async Task<(IReadOnlyList<PeripheralDeviceSnapshot> Devices, string? VigilFailure, string? NativeFailure)>
        ReadAssignedAsync((IPeripheralBatteryProvider Provider, IReadOnlySet<string> Ids) vigil,
            (IPeripheralBatteryProvider Provider, IReadOnlySet<string> Ids) native,
            Action excludeClaims, PeripheralBatterySettings settings, CancellationToken token)
    {
        var result = new List<PeripheralDeviceSnapshot>();
        string? vigilFailure = null, nativeFailure = null;
        token.ThrowIfCancellationRequested();
        if (vigil.Ids.Count != 0)
        {
            try { result.AddRange(await vigil.Provider.ReadAsync(vigil.Ids, settings, token).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { vigilFailure = ex.GetType().Name; }
            // Keep claims excluded even while a failed helper is releasing handles.
            excludeClaims();
        }
        token.ThrowIfCancellationRequested();
        if (native.Ids.Count != 0)
        {
            try { result.AddRange(await native.Provider.ReadAsync(native.Ids, settings, token).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException && result.Count != 0)
            { nativeFailure = ex.GetType().Name; }
        }
        token.ThrowIfCancellationRequested();
        return (result, vigilFailure, nativeFailure);
    }

    private void CaptureDiagnostics(string? failure, string? nativeFailure = null)
    {
        var entries = _vigil.Diagnostics.Concat(_native.Diagnostics).Take(512).ToList();
        if (failure is not null) entries.Add(JsonSerializer.SerializeToElement(new { protocol = "vigil-watt", state = "failed", reason = failure }));
        if (nativeFailure is not null) entries.Add(JsonSerializer.SerializeToElement(new { protocol = "native", state = "failed", reason = nativeFailure }));
        Volatile.Write(ref _diagnostics, entries.ToArray());
    }

    public async Task SuspendAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await _vigil.SuspendAsync().ConfigureAwait(false); await _native.SuspendAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await _vigil.DisposeAsync().ConfigureAwait(false); await _native.DisposeAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
}
