using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using TaskBarWidgets.Contracts;

namespace TaskBarWidgets.UI;

public sealed class UiConnection : IDisposable
{
    public const int MaximumMessageBytes = JsonPipeFrame.MaximumMessageBytes;
    private const int MaximumPendingRequests = 64;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _requestSlots = new(MaximumPendingRequests, MaximumPendingRequests);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private NamedPipeClientStream? _pipe;
    private Task? _receiveTask;
    private int _started;
    private int _disposed;

    public UiConnection(string pipeName) => _pipeName = pipeName;
    public bool IsConnected => Volatile.Read(ref _pipe)?.IsConnected == true;
    public event Action<JsonElement>? EventReceived;
    public event Action<bool>? ConnectionChanged;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) == 0) _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    public async Task<JsonElement> RequestAsync(string action, object? payload = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(action)) throw new ArgumentException("An action is required.", nameof(action));
        if (!await _requestSlots.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new IOException("Too many pending UI commands.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(action is "settingsCommand" or "storageCommand" or "configureAiUsage" or "displayCommand" ? 90 : 15));
            var id = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = JsonPipeFrame.Encode(new { version = 1, type = "command", action, requestId = id, payload },
                "UI command exceeds 4 MiB.");
            await _writer.WaitAsync(timeout.Token).ConfigureAwait(false);
            NamedPipeClientStream? pipe = null;
            var writing = false;
            try
            {
                pipe = Volatile.Read(ref _pipe);
                if (pipe?.IsConnected != true) throw new IOException("The media backend is disconnected.");
                _pending[id] = completion;
                writing = true;
                await frame.WriteAsync(pipe, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                _pending.TryRemove(id, out _);
                // A cancelled/failed write may leave a partial JSON frame; reconnect before sending again.
                if (writing) pipe?.Dispose();
                throw;
            }
            finally { _writer.Release(); }
            try { return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
            finally { _pending.TryRemove(id, out _); }
        }
        finally { _requestSlots.Release(); }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(2000, _lifetime.Token).ConfigureAwait(false);
                Volatile.Write(ref _pipe, pipe);
                ConnectionChanged?.Invoke(true);
                await ReadMessagesAsync(pipe, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
            finally
            {
                Volatile.Write(ref _pipe, null);
                foreach (var request in _pending)
                    if (_pending.TryRemove(request.Key, out var completion)) completion.TrySetException(new IOException("The media backend disconnected."));
                ConnectionChanged?.Invoke(false);
            }
            try { await Task.Delay(500, _lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReadMessagesAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frames = JsonPipeFrame.ReadAsync(stream, "UI event exceeds 4 MiB.", cancellationToken);
        await foreach (var frame in frames.ConfigureAwait(false))
        {
            if (frame.Bytes.IsEmpty) continue;
            using var document = JsonDocument.Parse(frame.Bytes);
            var root = document.RootElement;
            var action = JsonPipeFrame.ReadAction(root, requireCommandType: false);
            if (action is null) continue;
            if (action == "uiResult" && root.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String)
            {
                if (!_pending.TryRemove(id.GetString()!, out var completion)) continue;
                if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True)
                    completion.TrySetResult(root.TryGetProperty("payload", out var payload) ? payload.Clone() : JsonSerializer.SerializeToElement<object?>(null));
                else
                    completion.TrySetException(new InvalidOperationException(root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : "UI command failed."));
            }
            else EventReceived?.Invoke(root.Clone());
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        Volatile.Read(ref _pipe)?.Dispose();
        // The receive loop owns the stream and completes outstanding requests on exit.
    }
}
