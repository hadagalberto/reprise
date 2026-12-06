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

    [Fact]
    public async Task PersistentIdsCannotAmplifyCassetteSizePerEvent()
    {
        // WHATWG SSE §9.2.6 keeps the last event ID across events. It appears just once
        // on the wire below. Duplicating 32 KiB on each of 32 events exceeds 1 MiB.
        // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        using var cassette = new TestCassette();
        string wire = "id: " + new string('x', 32 * 1024) + "\n" + string.Concat(Enumerable.Repeat("data: x\n\n", 32));
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply(wire, "text/event-stream"))))
        {
            Assert.Equal(wire, await HandlerTests.GetAsync(record));
        }
        // The stored body can keep the original wire in v1 base64, which uses four
        // characters per three octets. Allow ample space for the cassette metadata.
        Assert.True(new FileInfo(cassette.Pathname).Length < 2 * wire.Length);
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal(wire, await HandlerTests.GetAsync(replay));
    }

    [Property(MaxTest = 250, Replay = "103,307")]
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

    private static readonly string[] SseLines =
    [
        "", "", "data: μ 🚀", "data", "data:", "data:  two spaces", "data:x:y", "Data: case-sensitive", "event: update", "event",
        "event:", "id: one", "id", "id: bad\0id", "retry: 0012", "retry:7", "retry: 12a", "retry:", "retry: -1", ": comment",
        ":", "unknown: value", "field-without-colon",
    ];

    [Property(MaxTest = 500, Replay = "709,811")]
    public bool ParsedFieldsMatchAReferenceWhatwgParser(byte[] choices, bool includeBom)
    {
        // The oracle below is a direct transcription of the WHATWG "Interpreting an event stream"
        // steps over decoded text: https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        // Lines from a fixed vocabulary cover every field rule and are joined by CR, LF or CRLF.
        // A CR ending followed by an LF-terminated blank line forms one CRLF ending, as the spec requires.
        var wire = new StringBuilder(includeBom ? "﻿" : "");
        string[] endings = ["\n", "\r", "\r\n"];
        foreach (byte choice in choices)
        {
            wire.Append(SseLines[choice % SseLines.Length]).Append(endings[choice / SseLines.Length % endings.Length]);
        }
        if (choices.Length % 3 == 0)
        {
            wire.Append("data: unterminated");
        }

        string text = wire.ToString();
        var frames = SseCodec.Parse(Encoding.UTF8.GetBytes(text));
        var (events, retries) = ReferenceParse(text);
        var actualEvents = frames.Where(frame => frame.Data is not null).Select(frame => (frame.Event!, frame.Data!, frame.Id!));
        var actualRetries = frames.Select(frame => frame.Retry).Where(retry => retry is not null).Select(retry => retry!);
        return events.SequenceEqual(actualEvents) && retries.SequenceEqual(actualRetries) &&
            Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(SseCodec.Serialize(frames));
    }

    private static (List<(string Type, string Data, string Id)> Events, List<string> Retries) ReferenceParse(string text)
    {
        var events = new List<(string, string, string)>();
        var retries = new List<string>();
        string data = "", type = "", idBuffer = "";
        string? blockRetry = null;
        int position = text.StartsWith('﻿') ? 1 : 0;
        while (true)
        {
            // Lines end with CRLF, a lone LF or a lone CR. An unterminated final line is not a line.
            int end = text.IndexOfAny(['\r', '\n'], position);
            if (end < 0)
            {
                break;
            }
            string line = text[position..end];
            position = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
            if (line.Length == 0)
            {
                // Dispatch: the last event ID becomes the ID buffer, then an empty data buffer fires nothing.
                if (blockRetry is not null)
                {
                    retries.Add(blockRetry);
                    blockRetry = null;
                }
                if (data.Length != 0)
                {
                    events.Add((type.Length == 0 ? "message" : type, data[..^1], idBuffer));
                }
                data = "";
                type = "";
                continue;
            }
            if (line[0] == ':')
            {
                continue;
            }
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }
            switch (field)
            {
                case "event":
                    type = value;
                    break;
                case "data":
                    data += value + "\n";
                    break;
                case "id" when !value.Contains('\0', StringComparison.Ordinal):
                    idBuffer = value;
                    break;
                // An empty value is not treated as a reconnection time, as in browsers.
                case "retry" when value.Length != 0 && value.All(char.IsAsciiDigit):
                    blockRetry = value.TrimStart('0') is { Length: > 0 } digits ? digits : "0";
                    break;
            }
        }
        if (blockRetry is not null)
        {
            retries.Add(blockRetry);
        }
        return (events, retries);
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
    [InlineData("\"\\uD800\"\n")]
    public void NdjsonRejectsInvalidRecords(string wire)
    {
        // The NDJSON specification requires one JSON value on each nonempty line and an LF terminator.
        Assert.ThrowsAny<JsonException>(() => NdjsonCodec.Parse(Encoding.UTF8.GetBytes(wire)));
    }
}
