using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Reprise.Tests;

// RFC 9110 §8.4.1 registers the content codings that a recipient decodes in reverse order of
// their listing: "gzip" (RFC 1952, with "x-gzip" as an alias), "deflate" (the RFC 1950 zlib
// format) and, through the IANA registry, "br" (RFC 7932). The compressors below are the oracle.
// https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4.1
// https://www.iana.org/assignments/http-parameters/http-parameters.xhtml#content-coding
public sealed class CompressionTests
{
    private const string Address = "https://api.example.test/v1/chat/completions";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("gzip")]
    [InlineData("x-gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("gzip, br")]
    [InlineData("deflate,identity")]
    public async Task CompressedBodiesAreDecodedBeforeRedactionAndReplayDecoded(string coding)
    {
        string secret = "SyntheticMark" + "0123" + "End";
        string json = "{\"text\":\"hello\",\"nested\":{\"value\":\"" + secret + "\"}}";
        byte[] compressed = Encode(Encoding.UTF8.GetBytes(json), coding);
        using var cassette = new TestCassette();
        var rules = new RedactionOptions { BodyRegexPatterns = ["SyntheticMark[0-9]+End"] };
        using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(Compressed(compressed, coding))),
        }))
        {
            // The live caller still receives the provider's encoded bytes.
            using var live = await record.PostAsync(new Uri(Address), Compressed(compressed, coding).Content, Token);
            Assert.Equal(compressed, await live.Content.ReadAsByteArrayAsync(Token));
        }

        string disk = await File.ReadAllTextAsync(cassette.Pathname, Token);
        Assert.DoesNotContain(secret, disk, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(compressed), disk, StringComparison.Ordinal);
        var exchange = JsonElement.Parse(disk).GetProperty("exchanges")[0];
        foreach (string side in new[] { "request", "response" })
        {
            var saved = exchange.GetProperty(side);
            Assert.False(saved.GetProperty("contentHeaders").TryGetProperty("Content-Encoding", out _));
            Assert.Equal("json", saved.GetProperty("body").GetProperty("kind").GetString());
            Assert.Equal("[REDACTED]", saved.GetProperty("body").GetProperty("json").GetProperty("nested").GetProperty("value").GetString());
        }

        // The replayed response is the sanitized identity-coded body, which HttpClient consumers read without decoding.
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
        using var response = await replay.PostAsync(new Uri(Address), Compressed(compressed, coding).Content, Token);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        var replayed = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(Token));
        Assert.Equal("hello", replayed.GetProperty("text").GetString());
        Assert.Equal("[REDACTED]", replayed.GetProperty("nested").GetProperty("value").GetString());
    }

    [Fact]
    public async Task CompressedJsonRequestsMatchByValue()
    {
        // Two gzip encodings of equivalent JSON differ in bytes, but they denote the same request.
        using var cassette = new TestCassette();
        byte[] first = Encode("{\"model\":\"m\",\"input\":\"one\"}"u8.ToArray(), "gzip", CompressionLevel.Fastest);
        byte[] second = Encode("{ \"input\": \"one\", \"model\": \"m\" }"u8.ToArray(), "gzip", CompressionLevel.SmallestSize);
        Assert.NotEqual(first, second);
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(HandlerTests.Reply("recorded"))))
        {
            using var response = await record.PostAsync(new Uri(Address), Compressed(first, "gzip").Content, Token);
            Assert.Equal("recorded", await response.Content.ReadAsStringAsync(Token));
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var replayed = await replay.PostAsync(new Uri(Address), Compressed(second, "gzip").Content, Token);
        Assert.Equal("recorded", await replayed.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task LegacyEncodedRecordingsReplayUnchangedUnlessARuleApplies()
    {
        // A cassette written before decoding stored the gzip bytes. Without a matching rule,
        // loading it keeps the provider's encoding. A matching rule rewrites the decoded body.
        byte[] compressed = Encode("{\"value\":\"legacy-secret\"}"u8.ToArray(), "gzip");
        using var cassette = new TestCassette();
        Directory.CreateDirectory(Path.GetDirectoryName(cassette.Pathname)!);
        string legacy = """{"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://api.example.test/v1","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":"OK","headers":{},"contentHeaders":{"Content-Type":["application/json"],"Content-Encoding":["gzip"]},"trailers":{},"body":{"kind":"base64","base64":"""
            + JsonSerializer.Serialize(Convert.ToBase64String(compressed)) + "}}}]}";
        await File.WriteAllTextAsync(cassette.Pathname, legacy, Token);

        using (var replay = HandlerTests.Create(cassette, RepriseMode.Replay))
        using (var response = await replay.GetAsync(new Uri("https://api.example.test/v1"), Token))
        {
            Assert.Equal(["gzip"], response.Content.Headers.ContentEncoding);
            Assert.Equal(compressed, await response.Content.ReadAsByteArrayAsync(Token));
        }

        var rules = new RedactionOptions { BodyJsonPaths = ["$.value"] };
        using (var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules })))
        using (var response = await replay.GetAsync(new Uri("https://api.example.test/v1"), Token))
        {
            Assert.Empty(response.Content.Headers.ContentEncoding);
            Assert.Equal("""{"value":"[REDACTED]"}""", await response.Content.ReadAsStringAsync(Token));
        }

        string directory = Path.GetDirectoryName(cassette.Pathname)!;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, Reprise.Cli.CliApplication.Run(["redact", "--check", directory, "--pattern", "unrelated-[0-9]+"], output, error));
        Assert.Equal(3, Reprise.Cli.CliApplication.Run(["redact", "--check", directory, "--pattern", "legacy-secret"], output, error));
    }

    [Fact]
    public async Task UnsupportedOrMalformedEncodingsStillFailClosed()
    {
        // A body that cannot be decoded cannot be inspected, so body rules omit it.
        byte[] plain = Encoding.UTF8.GetBytes("{\"value\":\"synthetic-secret\"}");
        // The last row has a valid outer gzip layer around bytes that are not Brotli data.
        foreach (var (coding, body) in new[]
        {
            ("gzip", plain), ("deflate", plain), ("br", plain), ("compress", plain), ("br, gzip", Encode(plain, "gzip")),
        })
        {
            using var cassette = new TestCassette();
            var rules = new RedactionOptions { BodyRegexPatterns = ["synthetic-secret"] };
            using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
            {
                InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(Compressed(body, coding))),
            }))
            {
                Assert.Equal(body, await record.GetByteArrayAsync(new Uri(Address), Token));
            }
            string disk = await File.ReadAllTextAsync(cassette.Pathname, Token);
            Assert.DoesNotContain("synthetic-secret", disk, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(body), disk, StringComparison.Ordinal);
        }
    }

    private static HttpResponseMessage Compressed(byte[] bytes, string coding)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Encoding", coding));
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] Encode(byte[] bytes, string coding, CompressionLevel level = CompressionLevel.Optimal)
    {
        foreach (string name in coding.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            using var output = new MemoryStream();
            using (Stream encoder = name switch
            {
                "gzip" or "x-gzip" => new GZipStream(output, level, leaveOpen: true),
                "deflate" => new ZLibStream(output, level, leaveOpen: true),
                "br" => new BrotliStream(output, level, leaveOpen: true),
                "identity" => new MemoryStream(),
                _ => throw new ArgumentOutOfRangeException(nameof(coding)),
            })
            {
                if (name == "identity")
                {
                    continue;
                }
                encoder.Write(bytes);
            }
            bytes = output.ToArray();
        }
        return bytes;
    }
}
