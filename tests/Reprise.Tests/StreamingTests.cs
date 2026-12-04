using System.Text;
using System.Text.Json;
using FsCheck.Xunit;
using Xunit;

namespace Reprise.Tests;

public sealed class StreamingTests
{
    // WHATWG HTML §9.2.5–6: https://html.spec.whatwg.org/multipage/server-sent-events.html
    [Fact]
    public void ParsesDispatchWithMixedDelimitersAndPersistentIds()
    {
        byte[] wire = Encoding.UTF8.GetBytes(
            "\uFEFF: heartbeat\r\r" +
            "id: synthetic\r\nevent: update\rdata:  one\ndata:two\r\nretry: 000150\n\n" +
            "id: bad\0id\nData: ignored\nretry: +1\nretry: ١\nretry:\ndata\n\n" +
            "id\nevent: discarded\n\n" +
            "data\ndata\r\r" +
            "data: unfinished\n");

        var frames = SseCodec.Parse(wire);
        Assert.Equal(6, frames.Length);
        Assert.Null(frames[0].Data);
        Assert.Equal(("update", " one\ntwo", "synthetic", "150"),
            (frames[1].Event, frames[1].Data, frames[1].Id, frames[1].Retry));
        Assert.Equal(("message", "", "synthetic", null),
            (frames[2].Event, frames[2].Data, frames[2].Id, frames[2].Retry));
        Assert.Null(frames[3].Event);
        Assert.Equal("", frames[3].Id);
        Assert.Equal("\n", frames[4].Data);
        Assert.Equal("", frames[4].Id);
        Assert.Null(frames[5].Data);
        Assert.Equal(wire, SseCodec.Serialize(frames));
    }

    [Fact]
    public void PreservesMalformedUtf8AndDecodesWithReplacement()
    {
        // WHATWG HTML invokes UTF-8 decode with replacement. 0xFF is never a valid UTF-8 byte.
        byte[] wire = [.. "data:"u8, 0xff, .. "\n\n"u8];
        var frame = Assert.Single(SseCodec.Parse(wire));
        Assert.Equal("\uFFFD", frame.Data);
        Assert.Equal(wire, SseCodec.Serialize([frame]));
    }

    [Fact]
    public void DoesNotTruncateArbitraryLengthRetryValues()
    {
        // A retry delay is a decimal integer, with no width limit in WHATWG §9.2.6.
        var frame = Assert.Single(SseCodec.Parse("retry: 00018446744073709551616\n\n"u8));
        Assert.Equal("18446744073709551616", frame.Retry);
    }

    [Property(MaxTest = 250)]
    public bool ValidSseRoundTrips(byte[] choices, bool includeBom)
    {
        // The fixture generator uses the WHATWG ABNF. The input bytes and the
        // independent list of dispatched values are the oracles, including empty data.
        var wire = new StringBuilder(includeBom ? "\uFEFF" : "");
        var expected = new List<string>();
        string[] endings = ["\r\n", "\n", "\r"];
        foreach (var choice in choices)
        {
            var ending = endings[choice % endings.Length];
            var value = $"μ:{choice} 🚀";
            wire.Append(':').Append(value).Append(ending);
            wire.Append("ignore: field").Append(ending);
            wire.Append("data: ").Append(value).Append(ending);
            wire.Append("data").Append(ending).Append(ending);
            expected.Add(value + "\n");
        }

        byte[] bytes = Encoding.UTF8.GetBytes(wire.ToString());
        var frames = SseCodec.Parse(bytes);
        return expected.SequenceEqual(frames.Where(frame => frame.Data is not null).Select(frame => frame.Data))
            && bytes.AsSpan().SequenceEqual(SseCodec.Serialize(frames));
    }

    [Fact]
    public void NdjsonIncludesBlankLinesAndPreservesWire()
    {
        // NDJSON §3: https://github.com/ndjson/ndjson-spec#3-functional-specification
        byte[] wire = "{ \"value\": 3 }\r\n\nnull\n[1,2]\n"u8.ToArray();
        var lines = NdjsonCodec.Parse(wire);
        Assert.Equal(4, lines.Length);
        Assert.Equal(3, lines[0].Json.GetProperty("value").GetInt32());
        Assert.Equal(JsonValueKind.Undefined, lines[1].Json.ValueKind);
        Assert.Equal(JsonValueKind.Null, lines[2].Json.ValueKind);
        Assert.Equal(2, lines[3].Json[1].GetInt32());
        Assert.Equal(wire, NdjsonCodec.Serialize(lines));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{bad}\n")]
    [InlineData("{\r \"x\": 1}\n")]
    [InlineData("true false\n")]
    public void NdjsonRejectsInvalidRecords(string wire)
    {
        // The NDJSON specification requires one JSON value on each nonempty line and an LF terminator.
        Assert.ThrowsAny<JsonException>(() => NdjsonCodec.Parse(Encoding.UTF8.GetBytes(wire)));
    }
}
