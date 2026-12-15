using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class NativeCardBridgeTests
{
    [Fact]
    public async Task BlockedHistoryDoesNotHoldAudioOrCorruptConcurrentSnapshotAndErrorReplies()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var historyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var name = "TaskBarWidgets.Cards.test." + Guid.NewGuid().ToString("N");
        await using var bridge = new NativeCardBridge(name, _ => Task.FromResult<object>(new { connected = true }),
            async (request, _, token) =>
            {
                var action = request.GetProperty("action").GetString();
                if (action == "getTrafficHistory")
                {
                    historyStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                if (action == "getAudio") return new { revision = 1, outputs = Array.Empty<object>() };
                throw new ArgumentException("expected rejection");
            });
        bridge.Start();
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        async Task Send(string id, string action)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, type = "command", action = "cardRequest", requestId = id,
                payload = new { action, payload = new { } } });
            await pipe.WriteAsync(bytes, timeout.Token);
            await pipe.WriteAsync(new byte[] { 10 }, timeout.Token);
            await pipe.FlushAsync(timeout.Token);
        }
        await Send("traffic1", "getTrafficHistory");
        await historyStarted.Task.WaitAsync(timeout.Token);
        await Send("audio1", "getAudio");
        await Send("misc1", "openSettings");
        for (var index = 0; index < 100; index++) bridge.PublishSnapshot();
        var received = new HashSet<string>();
        while (received.Count < 2)
        {
            var line = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            using var json = JsonDocument.Parse(line!);
            var root = json.RootElement;
            if (root.GetProperty("action").GetString() != "cardReply") continue;
            var id = root.GetProperty("requestId").GetString()!;
            received.Add(id);
            Assert.Equal(id == "audio1", root.GetProperty("success").GetBoolean());
            if (id == "misc1") Assert.Equal("expected rejection", root.GetProperty("error").GetString());
        }
        // Disposing the bridge cancels the blocked history instead of waiting for it.
        await bridge.DisposeAsync().AsTask().WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task WriterSharesDeltasBetweenSnapshotsAndDirectRepliesAndResetsOnReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var name = "TaskBarWidgets.Cards.artwork." + Guid.NewGuid().ToString("N");
        var controls = new MediaControlPayload(new MediaControlState("Title", "", "", 0, 0, false, false,
            false, false, false, [new("qq", "QQ")]), "cover", _ => "icon");
        var snapshot = new CardSnapshotBuilder(new()).Build(new(), controls, null, null, null, connected: true);
        await using var bridge = new NativeCardBridge(name, _ => Task.FromResult<object>(snapshot),
            (request, _, _) => Task.FromResult<object?>(request.GetProperty("action").GetString() == "getState"
                ? snapshot : snapshot.media));
        bridge.Start();
        for (var connection = 0; connection < 2; connection++)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            async Task<JsonElement> Read(string action)
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                using var doc = JsonDocument.Parse(Assert.IsType<string>(line));
                Assert.Equal(action, doc.RootElement.GetProperty("action").GetString());
                return doc.RootElement.Clone();
            }
            async Task<JsonElement> Request(string action, bool delta)
            {
                var command = new { version = 1, type = "command", action = "cardRequest", requestId = action,
                    payload = new { action, payload = new { artworkDelta = delta } } };
                await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n"), timeout.Token);
                var reply = await Read("cardReply");
                Assert.True(reply.GetProperty("success").GetBoolean());
                var payload = reply.GetProperty("payload");
                return action == "getState" ? payload.GetProperty("media") : payload;
            }
            await Read("cardReady");
            var initial = (await Read("cardSnapshot")).GetProperty("payload").GetProperty("media");
            Assert.Equal("cover", initial.GetProperty("coverDataUrl").GetString());
            Assert.Equal("icon", initial.GetProperty("sources")[0].GetProperty("iconDataUrl").GetString());
            Assert.Equal("cover", (await Request("mediaCommand", false)).GetProperty("coverDataUrl").GetString());
            var direct = await Request("mediaCommand", true);
            Assert.False(direct.TryGetProperty("coverDataUrl", out _));
            Assert.False(direct.GetProperty("sources")[0].TryGetProperty("iconDataUrl", out _));
            var nested = await Request("getState", true);
            Assert.False(nested.TryGetProperty("coverDataUrl", out _));
            Assert.False(nested.GetProperty("sources")[0].TryGetProperty("iconDataUrl", out _));
        }
    }
}
