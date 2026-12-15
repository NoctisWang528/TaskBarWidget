using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TaskBarWidgets.Contracts;

// Version 1 Media, Cards and settings messages are UTF-8 JSON delimited by LF.
// The payload limit excludes LF. UpdateDebug has its own, smaller wire limits.
internal readonly struct JsonPipeFrame
{
    internal const int MaximumMessageBytes = 4 * 1024 * 1024;
    private static readonly byte[] Newline = [(byte)'\n'];

    private JsonPipeFrame(ReadOnlyMemory<byte> bytes) => Bytes = bytes;
    internal ReadOnlyMemory<byte> Bytes { get; }

    // Encoding precedes admission to the UI writer. Oversized local requests
    // must not disrupt a healthy connection or enter the pending request map.
    internal static JsonPipeFrame Encode(object value, string tooLarge)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaximumMessageBytes) throw new InvalidDataException(tooLarge);
        return new JsonPipeFrame(bytes);
    }

    internal async ValueTask WriteAsync(Stream pipe, CancellationToken token)
    {
        await pipe.WriteAsync(Bytes, token).ConfigureAwait(false);
        await pipe.WriteAsync(Newline, token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
    }

    // Each line borrows the read buffer until the next iteration. Parse here
    // in the consumer's loop and clone only values that outlive the iteration.
    // Consumers decide whether empty or malformed lines end their session.
    internal static async IAsyncEnumerable<JsonPipeFrame> ReadAsync(Stream pipe, string tooLarge,
        [EnumeratorCancellation] CancellationToken token)
    {
        const int chunkSize = 8192;
        var buffer = new byte[chunkSize];
        var pending = 0;
        while (true)
        {
            // Leave room to distinguish an exact-size message followed by LF
            // from an oversized unterminated message.
            if (pending == buffer.Length)
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaximumMessageBytes + 1));
            var count = await pipe.ReadAsync(buffer.AsMemory(pending, Math.Min(chunkSize, buffer.Length - pending)), token)
                .ConfigureAwait(false);
            if (count == 0) yield break; // EOF discards an incomplete frame.

            var end = pending + count;
            var start = 0;
            var search = pending; // Bytes already read contain no LF.
            while (search < end)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', search, end - search);
                if (newline < 0) break;
                yield return new JsonPipeFrame(buffer.AsMemory(start, newline - start));
                start = search = newline + 1;
            }

            pending = end - start;
            if (pending > MaximumMessageBytes) throw new InvalidDataException(tooLarge);
            if (start != 0 && pending != 0) Buffer.BlockCopy(buffer, start, buffer, 0, pending);
        }
    }

    // Legacy UI events and uiResult replies may have no command type.
    internal static string? ReadAction(JsonElement root, bool requireCommandType)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number != 1 ||
            !root.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String) return null;
        if (requireCommandType && (!root.TryGetProperty("type", out var type) ||
            type.ValueKind != JsonValueKind.String || !type.ValueEquals("command"))) return null;
        return action.GetString();
    }
}
