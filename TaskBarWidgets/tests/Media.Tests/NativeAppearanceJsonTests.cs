using System.IO;
using System.Text.Json;
using TaskBarWidgets.Media.Integration;
using Xunit;
using Xunit.Abstractions;

namespace TaskBarWidgets.Media.Tests;

public sealed class NativeAppearanceJsonTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("""{"字":["🎵",{"x":"a/b"}]}""", """{ "\u5b57": ["\uD83C\uDFB5", {"x":"a\/b"}] }""", true)]
    [InlineData("""{"a":1,"b":2}""", """{"b":2,"a":1}""", false)]
    [InlineData("""{"a":1,"a":2}""", """{"a":2}""", false)]
    [InlineData("""{"a":1}""", """{"a":1.0}""", false)]
    [InlineData("""{"a":1e+3}""", """{"a":1E3}""", false)]
    [InlineData("""{"a":0}""", """{"a":-0}""", false)]
    [InlineData("""{"a":[true,null,2]}""", """{"a":[true,2,null]}""", false)]
    [InlineData("{}", " { } ", true)]
    [InlineData("null", "null", true)]
    [InlineData("null", "{}", false)]
    [InlineData("[1,2]", "[1, 2]", false)]
    [InlineData("\"a\"", "\"\\u0061\"", false)]
    public void ComparisonPreservesWireSemantics(string a, string b, bool expected)
    {
        using var left = JsonDocument.Parse(a);
        using var right = JsonDocument.Parse(b);
        Assert.Equal(expected, NativeAppearanceJson.Equivalent(left.RootElement, right.RootElement));
        Assert.Equal(expected, NativeAppearanceJson.Equivalent(right.RootElement, left.RootElement));
    }

    [Fact]
    public void LargeInputDoesNotCorruptLaterComparisons()
    {
        var text = new string('x', 16384);
        using var left = JsonDocument.Parse($$"""{"name":"{{text}}a"}""");
        using var right = JsonDocument.Parse($$"""{"name":"{{text}}b"}""");
        Assert.False(NativeAppearanceJson.Equivalent(left.RootElement, right.RootElement));
        Assert.True(NativeAppearanceJson.Equivalent(right.RootElement, right.RootElement.Clone()));
        Assert.True(NativeAppearanceJson.Equivalent(NativeAppearanceJson.Empty, NativeAppearanceJson.Normalize(default)));
        Assert.False(NativeAppearanceJson.Equivalent(default, NativeAppearanceJson.Empty));
    }

    [Fact]
    public void RepeatedObjectComparisonAllocatesLessThanTwoSerializedCopies()
    {
        using var a = JsonDocument.Parse("""{"fontFamily":"宋体","style":{"size":12,"colors":["#123",null]}}""");
        using var b = JsonDocument.Parse("""{ "fontFamily":"\u5B8B\u4F53", "style":{"size":12,"colors":["#123",null]} }""");

        long Measure(Func<JsonElement, JsonElement, bool> compare)
        {
            for (var i = 0; i < 32; i++) compare(a.RootElement, b.RootElement);
            const int iterations = 512;
            var equal = true;
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++) equal &= compare(a.RootElement, b.RootElement);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.True(equal);
            return allocated / iterations;
        }

        var previous = Measure((left, right) => Serialize(left).AsSpan().SequenceEqual(Serialize(right)));
        var current = Measure(NativeAppearanceJson.Equivalent);
        output.WriteLine($"B/comparison {previous} -> {current}");
        Assert.True(current < previous / 4);
    }

    private static byte[] Serialize(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream)) value.WriteTo(writer);
        return stream.ToArray();
    }
}
