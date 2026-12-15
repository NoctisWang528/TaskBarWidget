using System.IO;
using System.Text.Json;

namespace TaskBarWidgets.Media.Integration;

internal static class AiUsageResponse
{
    internal const int MaxBytes = 4 * 1024 * 1024;

    internal static async Task<JsonDocument> ReadJsonAsync(Stream input, CancellationToken token, Func<Exception> tooLarge)
    {
        using var body = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (body.Length + read > MaxBytes) throw tooLarge();
            body.Write(chunk, 0, read);
        }

        // JsonDocument retains the written slice. This private array is never reused or pooled.
        return JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length));
    }
}
