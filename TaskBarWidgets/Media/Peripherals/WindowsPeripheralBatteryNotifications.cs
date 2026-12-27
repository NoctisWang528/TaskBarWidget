namespace TaskBarWidgets.Media.Peripherals;

internal sealed partial class WindowsPeripheralBatteryProvider
{
    private readonly object _notificationSync = new();
    private readonly Func<long> _ticks;
    private readonly Dictionary<string, BasState> _leases = new(StringComparer.Ordinal);
    private HashSet<string> _demand = new(StringComparer.Ordinal);
    private readonly Func<WindowsPeripheralNode, WindowsPeripheralLifetime, CancellationToken, Task<IWindowsBasBatteryLease?>> _openBas;
    public event Action<PeripheralDeviceSnapshot>? ReadingChanged;
    internal Task CleanupCompletion => _lifetime.Completion;

    private sealed class BasState(string id, string path, PeripheralDeviceSnapshot snapshot)
    {
        internal readonly string Id = id, Path = path;
        internal readonly CancellationTokenSource Stop = new();
        // Subscribed values stay current until notification or disconnection.
        // A polled characteristic must be read successfully again each round.
        private readonly Dictionary<string, (int? Value, DateTimeOffset? At, bool Polled)> _values = new(StringComparer.Ordinal);
        internal PeripheralDeviceSnapshot Snapshot = snapshot;

        internal void Register(string key) => _values.TryAdd(key, default);

        internal void BeginPoll()
        {
            if (!_values.Values.Any(sample => sample.Polled)) return;
            foreach (var (key, sample) in _values)
                if (sample.Polled) _values[key] = default;
            Rebuild();
        }

        internal bool Accept(string key, int percentage, bool notification)
        {
            if (!_values.TryGetValue(key, out var current)) return false;
            if (!notification && current is { Value: not null, Polled: false }) return false;
            _values[key] = (percentage, DateTimeOffset.UtcNow, !notification);
            Rebuild();
            return true;
        }

        private void Rebuild()
        {
            Snapshot = Snapshot with
            {
                Batteries = WindowsPeripheralIdentity.Roles(_values.Select(p =>
                    (p.Key, new PeripheralBatteryReading { Percentage = p.Value.Value }))),
                UpdatedAt = _values.Values.Max(sample => sample.At), Stale = false, State = "online",
                Source = "bluetooth-bas", CanRead = true
            };
        }
        internal IWindowsBasBatteryLease? Lease;
        internal bool Active = true;
        internal int Retired;
        internal int SubscriptionFailures;
        internal long RetryAt;
        internal Task Cancellation = Task.CompletedTask;
        internal void Release()
        {
            try
            {
                try { Cancellation.GetAwaiter().GetResult(); } catch { }
                Lease?.Dispose();
            }
            finally { Lease = null; Stop.Dispose(); }
        }
    }

    public Task SetDemandAsync(IReadOnlySet<string> deviceIds, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = deviceIds.Where(PeripheralIdentity.IsValid).Take(256).ToHashSet(StringComparer.Ordinal);
        BasState[] removed;
        lock (_notificationSync)
        {
            _demand = wanted;
            removed = _leases.Values.Where(s => !wanted.Contains(s.Id)).ToArray();
            foreach (var state in removed) { state.Active = false; _leases.Remove(state.Id); }
        }
        foreach (var state in removed) Retire(state);
        // Empty demand must detach immediately, even if a native cancellation is quarantined.
        if (wanted.Count == 0) return Task.CompletedTask;
        return Setup();

        async Task Setup()
        {
            try { await ReconcileAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (Exception ex) when (Recoverable(ex) || ex is TimeoutException) { }
        }

        Task<bool> ReconcileAsync() => _lifetime.Run(async token =>
        {
            var nodes = await _catalog.GetAsync(token).ConfigureAwait(false);
            var groups = Groups(nodes);
            ReconcileLeases(groups);
            foreach (var id in wanted)
            {
                token.ThrowIfCancellationRequested();
                if (!groups.TryGetValue(id, out var group) || !group.Any(IsBatteryCandidate)) continue;
                var node = group.FirstOrDefault(IsConnectedBle);
                if (node is null || !_known.TryGetValue(id, out var known)) continue;
                BasState state;
                lock (_notificationSync)
                {
                    if (_disposed || !_demand.Contains(id) || _leases.ContainsKey(id)) continue;
                    // Keep history in _known. Only samples accepted by this lease can suppress fallback.
                    state = new(id, node.Path, known with
                    {
                        Source = "bluetooth-bas", Compatibility = "implemented", State = "online",
                        Batteries = [], UpdatedAt = null, Stale = false
                    });
                    _leases.Add(id, state);
                }
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, state.Stop.Token);
                    var lease = await _openBas(node, _lifetime, linked.Token).ConfigureAwait(false);
                    lock (_notificationSync)
                    {
                        state.Lease = lease; // The retirement owner also owns a late factory result.
                        if (lease is not null)
                            foreach (var key in lease.BatteryKeys) state.Register(key);
                    }
                    if (lease is null || !IsCurrent(state)) { Remove(state); continue; }
                    lease.BatteryChanged += (key, percentage) => Accept(state, key, percentage, true);
                    lease.Invalidated += () => Invalidated(state);
                    if (!IsCurrent(state)) { Remove(state); continue; }
                    await Subscribe(state, lease, linked.Token).ConfigureAwait(false);
                    if (!IsCurrent(state) || !lease.Connected) Remove(state);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { Remove(state); }
                catch (Exception ex) when (Recoverable(ex)) { Remove(state); }
                catch { Remove(state); throw; }
            }
            return true;
        }, cancellationToken);
    }

    private bool IsCurrent(BasState state)
    {
        lock (_notificationSync) return !_disposed && state.Active && _demand.Contains(state.Id) &&
            _leases.TryGetValue(state.Id, out var current) && ReferenceEquals(current, state);
    }

    private void Remove(BasState state)
    {
        lock (_notificationSync)
        {
            state.Active = false;
            if (_leases.TryGetValue(state.Id, out var current) && ReferenceEquals(current, state)) _leases.Remove(state.Id);
        }
        Retire(state);
    }

    private void Retire(BasState state)
    {
        if (Interlocked.Exchange(ref state.Retired, 1) != 0) return;
        state.Lease?.Deactivate();
        // Only managed token registrations execute here; native Cancel is independently retained.
        state.Cancellation = state.Stop.CancelAsync();
        _ = _lifetime.Retire(state.Release);
    }

    private static bool IsConnectedBle(WindowsPeripheralNode node) =>
        node.BluetoothLE && node.Connected == true && node.Present;

    private void ReconcileLeases(IReadOnlyDictionary<string, WindowsPeripheralNode[]> groups)
    {
        // A path can change owners when a sibling supplies the address or Windows reuses the path.
        BasState[] removed;
        lock (_notificationSync)
        {
            removed = _leases.Values.Where(s => !groups.TryGetValue(s.Id, out var group) ||
                !group.Any(IsBatteryCandidate) || !group.Any(n => n.Path == s.Path && IsConnectedBle(n))).ToArray();
            foreach (var state in removed) { state.Active = false; _leases.Remove(state.Id); }
        }
        foreach (var state in removed)
        {
            Retire(state);
            Emit(state.Snapshot with { State = "disconnected", Stale = state.Snapshot.UpdatedAt.HasValue });
        }
    }

    private void Invalidated(BasState state)
    {
        if (!IsCurrent(state)) return;
        var connected = state.Lease?.Connected == true;
        Remove(state);
        Emit(state.Snapshot with { State = connected ? "unavailable" : "disconnected", Stale = state.Snapshot.UpdatedAt.HasValue });
        Changed();
    }

    private void Accept(BasState state, string key, int percentage, bool publish)
    {
        if (percentage is < 0 or > 100) return;
        PeripheralDeviceSnapshot snapshot;
        lock (_notificationSync)
        {
            if (!IsCurrent(state) || state.Lease?.Connected != true || !state.Accept(key, percentage, publish)) return;
            snapshot = state.Snapshot;
        }
        if (publish) Emit(snapshot);
    }

    private void Emit(PeripheralDeviceSnapshot snapshot)
    {
        if (_disposed) return;
        try { ReadingChanged?.Invoke(snapshot); } catch { }
    }

    // Serialized by WindowsPeripheralLifetime. Retry during a requested read
    // only, never from a timer or after the user has left the page.
    private async Task Subscribe(BasState state, IWindowsBasBatteryLease lease, CancellationToken token)
    {
        await lease.SubscribeAsync(token).ConfigureAwait(false);
        if (!lease.NeedsSubscription) return;
        state.SubscriptionFailures = Math.Min(PeripheralPollSchedule.FailureLimit, state.SubscriptionFailures + 1);
        state.RetryAt = _ticks() + 1000L * PeripheralPollSchedule.DelaySeconds(state.SubscriptionFailures);
    }

    private async Task<PeripheralDeviceSnapshot?> ReadLease(string id, CancellationToken token)
    {
        BasState? state;
        lock (_notificationSync) _leases.TryGetValue(id, out state);
        if (state?.Lease is null || !IsCurrent(state) || !state.Lease.Connected) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, state.Stop.Token);
        lock (_notificationSync) state.BeginPoll();
        if (state.SubscriptionFailures > 0 && _ticks() >= state.RetryAt && state.Lease.NeedsSubscription)
            await Subscribe(state, state.Lease, linked.Token).ConfigureAwait(false);
        if (state.Lease.HasFallback)
        {
            var readings = await state.Lease.ReadFallbackAsync(linked.Token).ConfigureAwait(false);
            foreach (var (key, reading) in readings)
                if (reading.Percentage.HasValue) Accept(state, key, reading.Percentage.Value, false);
        }
        return CurrentBasReading(id);
    }

    private PeripheralDeviceSnapshot? CurrentBasReading(string id)
    {
        lock (_notificationSync)
            return _leases.TryGetValue(id, out var state) && IsCurrent(state) && state.Lease?.Connected == true &&
                state.Snapshot.HasReading ? state.Snapshot : null;
    }

    private void StopNotifications()
    {
        BasState[] states;
        lock (_notificationSync)
        {
            _demand.Clear();
            states = _leases.Values.ToArray();
            foreach (var state in states) state.Active = false;
            _leases.Clear();
        }
        foreach (var state in states) Retire(state);
    }
}
