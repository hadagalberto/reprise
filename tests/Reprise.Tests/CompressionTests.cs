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
    public async Task LegacyEncodedRequestMatchesByItsDecodedJsonValue()
    {
        // RFC 9110 §8.4 describes Content-Encoding as a coding applied to the
        // representation. Decode this hand-written v1 request from the BCL gzip fixture.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4
        byte[] encoded = Encode("""{"input":"one","model":"example"}"""u8.ToArray(), "gzip");
        using var cassette = new TestCassette();
        Directory.CreateDirectory(Path.GetDirectoryName(cassette.Pathname)!);
        string legacy = $$"""
            {"formatVersion":1,"exchanges":[{"request":{"method":"POST","url":"{{Address}}","headers":{},"contentHeaders":{"Content-Type":["application/json"],"Content-Encoding":["gzip"]},"body":{"kind":"base64","base64":"{{Convert.ToBase64String(encoded)}}"} },
            "response":{"statusCode":200,"version":"1.1","reasonPhrase":"OK","headers":{},"contentHeaders":{},"trailers":{},"body":{"kind":"text","text":"cached legacy response"} } }]}
            """;
        await File.WriteAllTextAsync(cassette.Pathname, legacy, Token);

        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay, (_, _) =>
            throw new InvalidOperationException("Legacy replay must stay offline."));
        using var wrong = new StringContent("""{"model":"example","input":"wrong"}""", Encoding.UTF8, "application/json");
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.PostAsync(new Uri(Address), wrong, Token));
        using var matching = new StringContent("""{ "model": "example", "input": "one" }""", Encoding.UTF8, "application/json");
        using var response = await replay.PostAsync(new Uri(Address), matching, Token);
        Assert.Equal("cached legacy response", await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(legacy, await File.ReadAllTextAsync(cassette.Pathname, Token));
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

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public void TruncatedCodingCannotBecomeAnIdentityCodedRecording(string coding)
    {
        // RFC 1952 §2.3.1 and RFC 1950 §2.2 require trailers. RFC 7932 §9.2 requires a
        // complete last meta-block. Removing the final byte means the member is incomplete.
        // https://www.rfc-editor.org/rfc/rfc1952.html#section-2.3.1
        // https://www.rfc-editor.org/rfc/rfc1950.html#section-2.2
        // https://www.rfc-editor.org/rfc/rfc7932.html#section-9.2
        var plain = "synthetic payload"u8.ToArray();
        var complete = Encode(plain, coding);
        var headers = new Dictionary<string, string[]> { ["Content-Encoding"] = [coding] };
        Assert.True(ContentCoding.TryDecode(complete, headers, out var decoded));
        Assert.Equal(plain, decoded);
        byte[] truncated = complete[..^1];
        Assert.False(ContentCoding.TryDecode(truncated, headers, out var opaque));
        Assert.Equal(truncated, opaque);
    }

    [Fact]
    public void ConcatenatedGzipMembersDecodeInOrder()
    {
        // RFC 1952 §2.2 defines a gzip file as a sequence of independently encoded members.
        // https://www.rfc-editor.org/rfc/rfc1952.html#section-2.2
        byte[] encoded = [.. Encode("first"u8.ToArray(), "gzip"), .. Encode("second"u8.ToArray(), "gzip")];
        Assert.True(ContentCoding.TryDecode(encoded, new() { ["Content-Encoding"] = ["gzip"] }, out var decoded));
        Assert.Equal("firstsecond"u8.ToArray(), decoded);
    }

    [Fact]
    public void ExpansionBudgetKeepsOpaqueDataOrOmitsItWhenRulesApply()
    {
        // The audit sets a 64 MiB per-layer output limit. The independent compressor sends
        // that many bytes plus one, without allocating the expanded fixture in the test.
        using var buffer = new MemoryStream();
        using (var encoder = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            var block = new byte[64 * 1024];
            for (int i = 0; i < 1024; i++)
            {
                encoder.Write(block);
            }
            encoder.WriteByte(0);
        }
        byte[] encoded = buffer.ToArray();
        static Dictionary<string, string[]> Headers() => new() { ["Content-Encoding"] = ["gzip"] };
        Assert.False(ContentCoding.TryDecode(encoded, Headers(), out var opaque));
        Assert.Same(encoded, opaque);
        var headers = Headers();
        Assert.Empty(new CassetteProtection(new RedactionOptions { BodyRegexPatterns = ["secret"] }).ProtectBody(encoded, headers));
        Assert.Empty(headers);
    }

    [Fact]
    public void CommaCombinedIdentityCodingsDoNotPreventBodyRedaction()
    {
        // RFC 9110 §§5.2 and 8.4: the same list can be supplied in a combined field or
        // as multiple field lines. The reserved identity token denotes no encoding.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4
        var headers = new Dictionary<string, string[]>
        {
            ["Content-Encoding"] = ["identity, identity"],
            ["Content-Type"] = ["application/json"],
        };
        byte[] json = """{"value":"synthetic-secret"}"""u8.ToArray();
        var protection = new CassetteProtection(new RedactionOptions { BodyJsonPaths = ["$.value"] });
        byte[] safe = protection.ProtectBody(json, headers);
        Assert.Equal("[REDACTED]", JsonElement.Parse(safe).GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void DecoderBoundsTheNumberOfLayers(int layers, bool accepted)
    {
        // Each list entry in RFC 9110 §8.4 requires a separate decoder. The project
        // caps that work at eight layers, including when each layer is small.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4
        string coding = string.Join(", ", Enumerable.Repeat("gzip", layers));
        byte[] plain = "sample"u8.ToArray();
        byte[] encoded = Encode(plain, coding);
        Assert.Equal(accepted, ContentCoding.TryDecode(encoded, new() { ["Content-Encoding"] = [coding] }, out var result));
        Assert.Equal(accepted ? plain : encoded, result);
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
