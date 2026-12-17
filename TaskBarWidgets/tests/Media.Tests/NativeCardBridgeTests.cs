using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using TaskBarWidgets.Media.Peripherals;
using TaskbarLyrics.App;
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
    public async Task OnlyNegotiatedPushesCanReuseUnchangedCardSections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var name = "TaskBarWidgets.Cards.sections." + Guid.NewGuid().ToString("N");
        var settings = new AppSettings();
        var builder = new CardSnapshotBuilder(settings);
        var controls = new MediaControlPayload(new MediaControlState("Title", "", "", 0, 0, false, false,
            false, false, false, []), "", _ => "");
        var history = TrafficHistoryRange.Parse(JsonSerializer.SerializeToElement(new {
            today = "2026-12-17", weeks = 14, weeksBack = 0, days = Array.Empty<object>()
        })).Window(14, 0);
        builder.SetTraffic(history);
        builder.SetWeather(JsonSerializer.SerializeToElement(new { revision = 1 }));
        var ai = new AiUsageSnapshot("ready", null, null, [],
            Enumerable.Range(0, 84).Select(day => new AiUsageTokenDay(
                new DateOnly(2026, 9, 25).AddDays(day).ToString("yyyy-MM-dd"), day * 100)).ToArray(), 1000, 500);
        var peripherals = new PeripheralBatterySnapshot { Revision = 1 };
        object Snapshot() => builder.Build(settings, controls, null, null, null, true, peripherals, ai);
        await using var bridge = new NativeCardBridge(name, _ => Task.FromResult(Snapshot()),
            (_, _, _) => Task.FromResult<object?>(Snapshot()));
        bridge.Start();
        for (var connection = 0; connection < 2; ++connection)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token);
            using var reader = new StreamReader(pipe, leaveOpen: true);
            async Task<JsonElement> Read(string action)
            {
                using var doc = JsonDocument.Parse((await reader.ReadLineAsync(timeout.Token))!);
                Assert.Equal(action, doc.RootElement.GetProperty("action").GetString());
                return doc.RootElement.TryGetProperty("payload", out var payload) ? payload.Clone() : default;
            }
            async Task<JsonElement> Push()
            {
                bridge.PublishSnapshot();
                return await Read("cardSnapshot");
            }
            async Task RequestFull()
            {
                var command = new { version = 1, type = "command", action = "cardRequest", requestId = "full",
                    payload = new { action = "getState", payload = new { sectionDelta = true } } };
                await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command) + "\n"), timeout.Token);
                Assert.Equal(98, (await Read("cardReply")).GetProperty("traffic").GetProperty("days").GetArrayLength());
            }
            await Read("cardReady");
            Assert.Equal(98, (await Read("cardSnapshot")).GetProperty("traffic").GetProperty("days").GetArrayLength());
            Assert.Equal(84, (await Push()).GetProperty("aiUsage").GetProperty("days").GetArrayLength());
            await RequestFull();
            var full = await Push();
            Assert.Equal(98, full.GetProperty("traffic").GetProperty("days").GetArrayLength());
            var next = await Push();
            foreach (var key in new[] { "quickCards", "traffic", "weather", "peripheralBattery", "aiUsage" })
                Assert.Equal(JsonValueKind.Null, next.GetProperty(key).ValueKind);
            Assert.True(next.GetProperty("media").GetProperty("revision").GetInt64() > full.GetProperty("media").GetProperty("revision").GetInt64());
            var fullBytes = System.Text.Encoding.UTF8.GetByteCount(full.GetRawText());
            var nextBytes = System.Text.Encoding.UTF8.GetByteCount(next.GetRawText());
            Console.WriteLine($"Card sections, first={fullBytes} bytes, repeated={nextBytes} bytes.");
            Assert.True(nextBytes * 3 < fullBytes);
            builder.SetTraffic(history);
            peripherals = peripherals with { Revision = peripherals.Revision + 1 };
            var changed = await Push();
            Assert.Equal(builder.TrafficRevision, changed.GetProperty("traffic").GetProperty("revision").GetInt64());
            Assert.Equal(peripherals.Revision, changed.GetProperty("peripheralBattery").GetProperty("revision").GetInt64());
            Assert.Equal(JsonValueKind.Null, changed.GetProperty("aiUsage").ValueKind);
            ai = ai with { Revision = ai.Revision + 1 };
            builder.SetConfiguration(settings);
            builder.SetWeather(JsonSerializer.SerializeToElement(new { revision = connection + 2 }));
            changed = await Push();
            Assert.Equal(ai.Revision, changed.GetProperty("aiUsage").GetProperty("revision").GetInt64());
            Assert.Equal(JsonValueKind.Object, changed.GetProperty("quickCards").ValueKind);
            Assert.Equal(JsonValueKind.Object, changed.GetProperty("weather").ValueKind);
            Assert.Equal(JsonValueKind.Null, changed.GetProperty("traffic").ValueKind);
            await RequestFull();
        }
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
