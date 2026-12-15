using TaskBarWidgets.Contracts;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class PipeProtocolTests
{
    [Fact]
    public async Task MediaSkipsBadLinesAndKeepsOwnedCommandsAcrossReadBuffers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var commands = Channel.CreateUnbounded<(JsonElement Command, long Generation)>();
        var name = "TaskBarWidgets.Tests.Framing." + Guid.NewGuid().ToString("N");
        await using var server = new MediaPipeServer(name, () => MediaProtocol.Initialize(new { }), () => new { revision = 1 },
            (command, generation) => commands.Writer.WriteAsync((command, generation)).AsTask());
        server.Start();
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        Assert.NotNull(await reader.ReadLineAsync(token));
        Assert.NotNull(await reader.ReadLineAsync(token));

        const string first = "{\"version\":1,\"type\":\"command\",\"action\":\"音频\"}";
        const string second = "{\"version\":1,\"type\":\"command\",\"action\":\"next\"}";
        var bytes = Encoding.UTF8.GetBytes("\n{bad json}\n[]\r\n" + first + "\r\n" + second + "\n");
        var split = Array.FindIndex(bytes, value => value > 127) + 1;
        await pipe.WriteAsync(bytes.AsMemory(0, split), token);
        await pipe.WriteAsync(bytes.AsMemory(split), token);
        var a = await commands.Reader.ReadAsync(token);
        var b = await commands.Reader.ReadAsync(token);
        Assert.Equal(a.Generation, b.Generation);
        Assert.True(a.Generation > 0);
        Assert.Equal("音频", a.Command.GetProperty("action").GetString());
        Assert.Equal("next", b.Command.GetProperty("action").GetString());
    }

    [Fact]
    public async Task BadJsonRetiresCardGenerationBeforeReconnect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var name = "TaskBarWidgets.Cards.Framing." + Guid.NewGuid().ToString("N");
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bridge = new NativeCardBridge(name, _ => Task.FromResult<object>(new { revision = 1 }),
            (_, _, _) => Task.FromResult<object?>(null));
        bridge.VisibilityChanged += () => { if (!bridge.Connected) disconnected.TrySetResult(); };
        bridge.Start();
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        Assert.Contains("cardReady", await reader.ReadLineAsync(token));
        var previous = bridge.ConnectionGeneration;
        await pipe.WriteAsync("\n{bad json}\n"u8.ToArray(), token);
        await disconnected.Task.WaitAsync(token);
        Assert.False(bridge.IsConnectionCurrent(previous));
        using var replacement = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await replacement.ConnectAsync(token);
        using var replacementReader = new StreamReader(replacement);
        Assert.Contains("cardReady", await replacementReader.ReadLineAsync(token));
        Assert.True(bridge.ConnectionGeneration > previous);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(13)]
    [InlineData(8192)]
    public async Task FrameBoundariesDoNotDependOnReadSize(int chunkSize)
    {
        var lines = new[] { "中文", "", "a\r", new string('x', 8193), "中文", new string('z', 20037), "ok" };
        var input = Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\npartial");
        using var stream = new FragmentedStream(input, chunkSize);
        var actual = new List<string>();
        await foreach (var frame in JsonPipeFrame.ReadAsync(stream, "limit", CancellationToken.None))
            actual.Add(Encoding.UTF8.GetString(frame.Bytes.Span));
        Assert.Equal(lines, actual);
    }

    [Fact]
    public async Task ExactLimitAllowsLfButTheNextNonLfByteFailsBeforeEof()
    {
        const int limit = 4 * 1024 * 1024;
        Assert.Equal(limit, JsonPipeFrame.MaximumMessageBytes);
        var frame = JsonPipeFrame.Encode(new string('x', limit - 2), "encode"); // JSON quotes take two bytes.
        using var stream = new MemoryStream();
        await frame.WriteAsync(stream, CancellationToken.None);
        Assert.Equal(limit + 1, stream.Length);
        stream.Position = 0;
        await using var reader = JsonPipeFrame.ReadAsync(stream, "read", CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.True(reader.Current.Bytes.Span.SequenceEqual(frame.Bytes.Span));
        Assert.False(await reader.MoveNextAsync());
        Assert.Throws<InvalidDataException>(() => JsonPipeFrame.Encode(new string('x', limit - 1), "encode"));

        stream.Position = limit;
        stream.WriteByte((byte)'x');
        stream.WriteByte((byte)'\n');
        stream.Position = 0;
        await using var tooLarge = JsonPipeFrame.ReadAsync(stream, "read", CancellationToken.None).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => tooLarge.MoveNextAsync().AsTask());
        Assert.Equal("read", error.Message);
        Assert.Equal(limit + 1, stream.Position);
    }

    [Fact]
    public async Task CancellationReachesBothStreamOperations()
    {
        using var stream = new MemoryStream();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var frame = JsonPipeFrame.Encode(new { version = 1 }, "encode");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => frame.WriteAsync(stream, stop.Token).AsTask());
        await using var reader = JsonPipeFrame.ReadAsync(stream, "read", stop.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(0, stream.Length);
    }

    private sealed class FragmentedStream(byte[] bytes, int readSize) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, readSize)], cancellationToken);
    }
}
