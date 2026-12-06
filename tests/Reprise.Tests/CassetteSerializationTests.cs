using System.Text.Json;
using Xunit;

namespace Reprise.Tests;

public sealed class CassetteSerializationTests
{
    // Hand-written cassette v1 vector. RFC 8259 permits differing whitespace and
    // escapes, but an explicit JSON null differs from an omitted property.
    // https://www.rfc-editor.org/rfc/rfc8259.html#section-3
    //
    // SSE dispatches "one" with ID "7" and retry delay 150, then U+FFFD
    // for the byte FF in the second data field. That frame keeps its original bytes.
    // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
    // The NDJSON record is JSON null and the following blank line has no JSON value.
    // https://github.com/ndjson/ndjson-spec#3-functional-specification
    // RFC 4648 maps the octets 0, 1 and 2 to AAEC. Grouping the bytes of
    // "data: " followed by FF 0A 0A into six-bit indices gives ZGF0YTog/woK.
    // https://www.rfc-editor.org/rfc/rfc4648.html#section-4
    private const string CassetteJson = """
        {
          "formatVersion": 1,
          "exchanges": [
            {
              "request": {
                "method": "POST",
                "url": "https://api.example.test/events",
                "headers": { "X-Synthetic": ["one", "two"] },
                "contentHeaders": { "Content-Type": ["application/json"] },
                "body": { "kind": "json", "json": null }
              },
              "response": {
                "statusCode": 200,
                "version": "2.0",
                "reasonPhrase": null,
                "headers": {},
                "contentHeaders": { "Content-Type": ["text/event-stream"] },
                "trailers": { "X-Finish": ["complete"] },
                "body": {
                  "kind": "sse",
                  "sse": [
                    {
                      "wire": "id: 7\r\nretry: 150\nevent: update\ndata: one\n\n",
                      "event": "update",
                      "data": "one",
                      "id": "7",
                      "retry": "150"
                    },
                    {
                      "base64": "ZGF0YTog/woK",
                      "event": "message",
                      "data": "\uFFFD",
                      "id": "7"
                    }
                  ]
                }
              }
            },
            {
              "request": {
                "method": "POST",
                "url": "https://api.example.test/lines",
                "headers": {},
                "contentHeaders": { "Content-Type": ["application/octet-stream"] },
                "body": { "kind": "base64", "base64": "AAEC" }
              },
              "response": {
                "statusCode": 200,
                "version": "1.1",
                "reasonPhrase": "OK",
                "headers": {},
                "contentHeaders": { "Content-Type": ["application/x-ndjson"] },
                "trailers": {},
                "body": { "kind": "ndjson", "ndjson": [{ "wire": "null\r\n", "json": null }, { "wire": "\n" }] }
              }
            },
            {
              "request": {
                "method": "GET",
                "url": "https://api.example.test/text",
                "headers": {},
                "contentHeaders": {}
              },
              "response": {
                "statusCode": 200,
                "version": "1.1",
                "reasonPhrase": "OK",
                "headers": {},
                "contentHeaders": { "Content-Type": ["text/plain"] },
                "trailers": {},
                "body": { "kind": "text", "text": "synthetic\n" }
              }
            }
          ]
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeneratedSerializerPreservesCassetteV1Payloads(bool writeToStream)
    {
        using var file = new TestCassette();
        WriteFixture(file, CassetteJson);
        var exchanges = CassetteStore.Read(file.Pathname);
        Assert.Equal(3, exchanges.Length);

        // A fresh context starts stream serialization in metadata mode. The
        // non-stream overload can exercise the optimized writer immediately.
        // https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation#jsonserializer-methods-that-use-source-generation
        var context = new CassetteJsonContext(new JsonSerializerOptions(CassetteJsonContext.Default.Options));
        var cassette = new Cassette(1, exchanges);
        using var stream = new MemoryStream();
        byte[] json;
        if (writeToStream)
        {
            JsonSerializer.Serialize(stream, cassette, context.Cassette);
            json = stream.ToArray();
        }
        else
        {
            json = JsonSerializer.SerializeToUtf8Bytes(cassette, context.Cassette);
        }

        using var expected = JsonDocument.Parse(CassetteJson);
        using var actual = JsonDocument.Parse(json);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), actual.RootElement.GetRawText());
    }

    [Theory]
    [InlineData("""{ "kind": "base64", "base64": "??==" }""")]
    [InlineData("""{ "kind": "json", "json": null, "text": "extra payload" }""")]
    [InlineData("""{ "kind": "text", "base64": "AAEC" }""")]
    [InlineData("""{ "kind": "unknown", "text": "synthetic" }""")]
    [InlineData("""{ "kind": "json", "json": null, "unexpected": null }""")]
    [InlineData("""{ "kind": "sse", "sse": [{ "wire": "data: one\n\n", "base64": "AAEC" }] }""")]
    [InlineData("""{ "kind": "sse", "sse": [{}] }""")]
    [InlineData("""{ "kind": "sse", "sse": [{ "wire": "data: one\n\n", "event": "message" }] }""")]
    [InlineData("""{ "kind": "sse", "sse": [{ "wire": "retry: 1\n\n", "retry": "-1" }] }""")]
    [InlineData("""{ "kind": "ndjson", "ndjson": [{ "wire": "null" }] }""")]
    [InlineData("""{ "kind": "ndjson", "ndjson": [{ "wire": "null\nnull\n" }] }""")]
    [InlineData("""{ "kind": "ndjson", "ndjson": [{ "wire": "invalid\n" }] }""")]
    public void CassetteReaderRejectsInvalidBodyRepresentations(string invalidBody)
    {
        // Cassette v1 requires one payload matching its kind and one wire
        // representation per SSE frame. Unknown properties are rejected.
        // '?' is outside the RFC 4648 base64 alphabet.
        // https://www.rfc-editor.org/rfc/rfc4648.html#section-4
        // A nonblank NDJSON item is one LF-terminated JSON value: https://github.com/ndjson/ndjson-spec#3-functional-specification
        using var file = new TestCassette();
        WriteFixture(file, CassetteJson.Replace("""{ "kind": "json", "json": null }""", invalidBody, StringComparison.Ordinal));

        Assert.Throws<InvalidDataException>(() => CassetteStore.Read(file.Pathname));
    }

    [Theory]
    [InlineData("\"POST\"", "\"POST BAD\"")]
    [InlineData("\"2.0\"", "\" 2.0 \"")]
    public void CassetteReaderRejectsInvalidHttpMetadata(string before, string after)
    {
        // RFC 9110 §9.1 requires a token for the method. The v1 schema allows only
        // decimal version components separated by literal dots.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-9.1
        using var file = new TestCassette();
        WriteFixture(file, CassetteJson.Replace(before, after, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => CassetteStore.Read(file.Pathname));
    }

    [Fact]
    public void ReplayReportsTheUnsupportedVersionAndEscapesThePath()
    {
        // The v1 schema fixes formatVersion at 1. Unicode UAX #9 defines U+202E
        // as a directional override, so it must appear visibly escaped in the error.
        // https://www.unicode.org/reports/tr9/#Directional_Formatting_Characters
        using var file = new TestCassette();
        string directory = Path.GetDirectoryName(file.Pathname)!;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "future\u202e.json");
        File.WriteAllText(path, """{"formatVersion":2,"exchanges":[]}""");
        var error = Assert.Throws<InvalidDataException>(() => new RepriseHandler(path,
            new RepriseOptions { Mode = RepriseMode.Replay }));
        Assert.Contains("version 2", error.Message, StringComparison.Ordinal);
        Assert.Contains("version 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("future\\u202E.json", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\u202e', error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CassetteReaderRejectsInvalidUtf8InProviderJson(bool propertyName)
    {
        // RFC 8259 §8.1 requires UTF-8. FF cannot occur in UTF-8, including inside
        // a JSON string accepted lazily by System.Text.Json.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-8.1
        using var file = new TestCassette();
        const string body = """{ "kind": "json", "json": null }""";
        string json = CassetteJson.Replace(body, propertyName
            ? """{ "kind": "json", "json": {"~":1} }"""
            : """{ "kind": "json", "json": "~" }""", StringComparison.Ordinal);
        WriteFixture(file, json);
        byte[] bytes = File.ReadAllBytes(file.Pathname);
        bytes[Array.IndexOf(bytes, (byte)'~')] = 0xff;
        File.WriteAllBytes(file.Pathname, bytes);

        Assert.Throws<InvalidDataException>(() => CassetteStore.Read(file.Pathname));
    }

    [Theory]
    [InlineData(@"\r")]
    [InlineData(@"\n")]
    [InlineData(@"\u0000")]
    public void CassetteReaderRejectsProhibitedOctetsInHeaderValues(string jsonEscape)
    {
        // RFC 9110 §5.5 requires recipients to reject CR, LF and NUL in field values
        // or replace them with SP before processing or forwarding.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-5.5
        using var file = new TestCassette();
        WriteFixture(file, CassetteJson.Replace("\"X-Finish\": [\"complete\"]",
            "\"X-Finish\": [\"complete" + jsonEscape + " extra\"]", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => CassetteStore.Read(file.Pathname));
    }

    private static void WriteFixture(TestCassette file, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file.Pathname)!);
        File.WriteAllText(file.Pathname, json);
    }
}
