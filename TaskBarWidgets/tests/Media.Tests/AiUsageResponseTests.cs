using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;

namespace TaskBarWidgets.Media.Tests;

public sealed class AiUsageResponseTests
{
    private const int Limit = 4 * 1024 * 1024;

    private static Task<JsonDocument> ReadAsync(Stream stream, CancellationToken token = default) =>
        AiUsageResponse.ReadJsonAsync(stream, token, static () => new InvalidDataException());

    private static MemoryStream PaddedJson(int size)
    {
        var bytes = new byte[size];
        Array.Fill(bytes, (byte)' ');
        "{}"u8.CopyTo(bytes);
        return new MemoryStream(bytes);
    }

    [Fact]
    public async Task ExactByteLimitIsAcceptedButEvenTrailingWhitespaceCounts()
    {
        using var exact = PaddedJson(Limit);
        using var document = await ReadAsync(exact);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);

        using var extra = PaddedJson(Limit + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(extra));
    }

    [Fact]
    public async Task ShortReadsPreserveSplitUtf8AndOnlyParseWrittenBytes()
    {
        using var input = new SingleByteStream("\"用量\""u8.ToArray());
        using var document = await ReadAsync(input);
        Assert.Equal("用量", document.RootElement.GetString());
    }

    [Fact]
    public async Task CancellationAndMalformedJsonRemainDistinct()
    {
        using var input = new MemoryStream("{"u8.ToArray());
        var token = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(input, token));
        Assert.Equal(token, error.CancellationToken);
        await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync(input));
    }

    [Fact]
    public async Task GeminiChecksDeclaredAndActualSizeWithTheSameFailure()
    {
        using var declared = new HttpResponseMessage { Content = new StringContent("{}") };
        declared.Content.Headers.ContentLength = Limit + 1;
        var headerError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GeminiApiUsageReader.ReadJsonAsync(declared, CancellationToken.None));

        using var actual = new HttpResponseMessage { Content = new StreamContent(PaddedJson(Limit + 1)) };
        actual.Content.Headers.ContentLength = 2;
        var bodyError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GeminiApiUsageReader.ReadJsonAsync(actual, CancellationToken.None));
        Assert.Equal("监控响应过大，未显示截断的数据。", headerError.Message);
        Assert.Equal(headerError.Message, bodyError.Message);
    }

    [Fact]
    public async Task GeminiRejectsHttpErrorsBeforeLengthAndOmitsRawDiagnostics()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
        { Content = new StringContent("private-body"), ReasonPhrase = "private-reason" };
        response.Content.Headers.ContentLength = Limit + 1;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            GeminiApiUsageReader.ReadJsonAsync(response, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain("private-", error.Message);
    }

    private sealed class SingleByteStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }
}
