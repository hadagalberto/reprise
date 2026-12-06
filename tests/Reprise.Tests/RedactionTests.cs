using System.Net;
using System.Text;
using System.Text.Json;
using FsCheck.Xunit;
using Xunit;

namespace Reprise.Tests;

public sealed class RedactionTests
{
    [Fact]
    public async Task RedactsBothJoinedAndConcatenatedSecretsInTheSameSseEvent()
    {
        // WHATWG HTML §9.2.6 joins each event's data lines with LF. An application can also
        // concatenate those lines, so both forms covered by the documented rules must be safe.
        // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        const string wire = "data: standalone-secret\r\ndata: divided-\rdata: secret\n\n";
        var endpoint = new Uri(Address);
        var rules = new RedactionOptions { BodyRegexPatterns = ["standalone-secret|divided-secret"] };
        using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(wire, "text/event-stream"))),
        }))
        {
            Assert.Equal(wire, await record.GetStringAsync(endpoint, token));
        }
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain("standalone-secret", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("divided-", disk, StringComparison.Ordinal);
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal("data: [REDACTED]\n\n", await replay.GetStringAsync(endpoint, token));
    }

    [Theory]
    [InlineData("Pw", "^\\?$", "W1JFREFDVEVEXQ")]
    [InlineData("Pz8", "^\\?\\?$", "W1JFREFDVEVEXQ")]
    [InlineData("Pw==", "^\\?$", "W1JFREFDVEVEXQ==")]
    public void RedactsSingleAndTwoByteBase64Values(string encoded, string pattern, string safe)
    {
        // RFC 4648 §§4–5: '?' and '??' encode to Pw== and Pz8=, and base64url can omit padding.
        // The UTF-8 bytes of [REDACTED] encode to W1JFREFDVEVEXQ==.
        // https://www.rfc-editor.org/rfc/rfc4648.html#section-5
        var rules = new RedactionOptions { BodyRegexPatterns = [pattern] };
        var redactor = new Redactor(rules);
        var mediaType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        string result = Encoding.UTF8.GetString(redactor.Body(Encoding.UTF8.GetBytes($$"""{"value":"{{encoded}}"}"""), mediaType, encoded: false));
        Assert.Equal(safe, JsonElement.Parse(result).GetProperty("value").GetString());
    }

    [Fact]
    public void ARegexMatchOnTheEncodedValueCannotHideADecodedMatch()
    {
        // RFC 4648 §4 encodes the bytes ABC as QUJD, then starts a new 24-bit group.
        // Masking the first group must not leave the subsequent encoded secret intact.
        // https://www.rfc-editor.org/rfc/rfc4648.html#section-4
        const string secret = "synthetic-decoded-secret";
        const string prefix = "QUJD";
        string suffix = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        var redactor = new Redactor(new RedactionOptions { BodyRegexPatterns = [prefix, secret] });
        var type = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        byte[] body = Encoding.UTF8.GetBytes($$"""{"value":"{{prefix}}{{suffix}}"}""");
        Assert.Equal("[REDACTED]", JsonElement.Parse(redactor.Body(body, type, encoded: false)).GetProperty("value").GetString());
    }

    [Fact]
    public void RegexTimeoutOmitsTheUninspectedBody()
    {
        // .NET documents a RegexMatchTimeoutException for bounded backtracking.
        // https://learn.microsoft.com/dotnet/standard/base-types/backtracking-in-regular-expressions#limit-the-size-of-input
        // The assertion concerns the fallback bytes, independent of elapsed wall-clock time.
        var redactor = new Redactor(new RedactionOptions { BodyRegexPatterns = ["^(a+)+$"] });
        var type = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        byte[] body = Encoding.UTF8.GetBytes(new string('a', 4096) + "!");
        Assert.Empty(redactor.Body(body, type, encoded: false));
    }
    private const string Address = "https://api.example.test/v1";
    private const string Mask = "[REDACTED]";

    [Fact]
    public async Task BuiltInCredentialNamesAndUrlUserInformationStayOffDisk()
    {
        // The documented built-ins are the contract. Credential values are masked
        // after decoding the name, and RFC 9110 excludes userinfo from HTTP targets.
        // https://url.spec.whatwg.org/#concept-urlencoded-parser
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-4.2.4
        // RFC 3986 §6.2.2.2 permits normalization of escaped unreserved characters in URLs.
        // https://www.rfc-editor.org/rfc/rfc3986.html#section-6.2.2.2
        string[] headers = ["Authorization", "Proxy-Authorization", "Cookie", "x-api-key", "api-key", "x-goog-api-key",
            "x-stainless-api-key", "OpenAI-Organization", "OpenAI-Organization-Id", "OpenAI-Project", "OpenAI-Project-Id",
            "Anthropic-Organization", "Anthropic-Organization-Id", "Anthropic-Workspace", "Anthropic-Workspace-Id",
            "Anthropic-Project", "Anthropic-Project-Id"];
        string[] keys = ["key", "api_key", "api-key", "apikey", "access_token", "refresh_token", "id_token",
            "token", "password", "client_secret", "sig", "signature"];
        const string formType = "application/x-www-form-urlencoded";
        const string secret = "synthetic-sentinel";
        string queryAndForm = string.Join('&', keys.Select(key => key.ToUpperInvariant() + "=" + secret)) + "&ke%79=" + secret + "&keep=ok";
        string masked = queryAndForm.Replace(secret, "%5BREDACTED%5D", StringComparison.Ordinal);
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        using var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply(queryAndForm, formType)));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri("https://synthetic-user:synthetic-password@api.example.test/v1?" + queryAndForm + "#synthetic-fragment"))
        {
            Content = Content(Utf8(queryAndForm), formType),
        };
        foreach (string header in headers)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(header.ToLowerInvariant(), secret));
        }

        using var response = await record.SendAsync(request, token);
        Assert.Equal(queryAndForm, await response.Content.ReadAsStringAsync(token));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        foreach (string original in new[] { secret, "synthetic-user", "synthetic-password", "synthetic-fragment" })
        {
            Assert.DoesNotContain(original, disk, StringComparison.Ordinal);
        }
        var exchange = JsonElement.Parse(disk).GetProperty("exchanges")[0];
        var recordedRequest = exchange.GetProperty("request");
        Assert.Empty(recordedRequest.GetProperty("headers").EnumerateObject());
        Assert.Equal(Address + "?" + masked.Replace("ke%79=", "key=", StringComparison.Ordinal), recordedRequest.GetProperty("url").GetString());
        Assert.Equal(masked, recordedRequest.GetProperty("body").GetProperty("text").GetString());
        Assert.Equal(masked, exchange.GetProperty("response").GetProperty("body").GetProperty("text").GetString());
    }

    [Property(MaxTest = 50, Replay = "409,503")]
    public async Task SecretNeverReachesCassetteOrReplay(byte[] suffix)
    {
        for (int variant = 0; variant < 11; variant++)
        {
            await CheckWireRepresentation(suffix, variant);
        }
    }

    private static async Task CheckWireRepresentation(byte[] suffix, int variant)
    {
        // The input token is the oracle. Check the file, the replay, and every base64 body
        // representation. RFC 4648 §4 and §5 define the reversible encodings.
        // https://www.rfc-editor.org/rfc/rfc4648.html
        string secret = "SyntheticMark" + Convert.ToHexString(suffix) + "End";
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
        string base64Url = base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string escaped = string.Concat(secret.Select(c => $"%{(int)c:X2}"));
        string jsonEscaped = string.Concat(secret.Select(c => $"\\u{(int)c:X4}"));
        int half = secret.Length / 2;
        (string media, byte[] payload, string expected) = variant switch
        {
            0 => ("application/json", Utf8($$"""{"value":"{{jsonEscaped}}","keep":42}"""), $$"""{"value":"{{Mask}}","keep":42}"""),
            1 => ("application/octet-stream", Utf8("value=" + secret), "value=" + Mask),
            2 => ("application/octet-stream", Utf8(base64), Convert.ToBase64String(Utf8(Mask))),
            3 => ("application/x-www-form-urlencoded", Utf8("keep=a+b&value=" + escaped),
                "keep=a+b&value=%5BREDACTED%5D"),
            4 => ("text/event-stream", Utf8($"\uFEFF: {secret}\rid: {secret}\r\ndata: {secret[..half]}\rdata:{secret[half..]}\n\n"),
                $"\uFEFF: {Mask}\rid: {Mask}\r\ndata: {Mask}\n\n"),
            5 => ("application/octet-stream", [0xff, .. Utf8(secret)], ""),
            6 => ("application/x-ndjson", Utf8($$"""{"value":"{{jsonEscaped}}"}""" + "\r\n\n"), $$"""{"value":"{{Mask}}"}""" + "\r\n\n"),
            7 => ("application/json", Utf8($$"""{"copy":"{{base64Url}}"}"""),
                $$"""{"copy":"{{(base64Url.Length % 4 == 0 ? Convert.ToBase64String(Utf8(Mask)) : Convert.ToBase64String(Utf8(Mask)).TrimEnd('='))}}"}"""),
            8 => ("text/event-stream", Utf8($"data: {secret}"), $"data: {Mask}"),
            9 => ("application/octet-stream", Utf8(Convert.ToBase64String([0xff, .. Utf8(secret), 0xfe])), Convert.ToBase64String(Utf8(Mask))),
            _ => ("text/event-stream", Utf8($"data: {base64[..4]}\ndata: {base64[4..]}\n\n"), $"data: {Mask}\n\n"),
        };
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        var rules = new RedactionOptions
        {
            BodyRegexPatterns = ["SyntheticMark[0-9A-F]*End"],
            HeaderNames = ["x-internal"],
            QueryKeys = ["session"],
        };
        string target = Address + "?%73ession=" + escaped + "&SESSION=" + secret + "&keep=ok";
        using (var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules }))
        {
            handler.InnerHandler = new HandlerTests.FakeProvider(async (message, ct) =>
            {
                Assert.Contains(secret, message.RequestUri!.Query, StringComparison.Ordinal);
                Assert.Equal(secret, Assert.Single(message.Headers.GetValues("authorization")));
                Assert.Equal(payload, await message.Content!.ReadAsByteArrayAsync(ct));
                var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = Content(payload, media) };
                Assert.True(reply.Headers.TryAddWithoutValidation("Set-Cookie", "x=" + secret));
                Assert.True(reply.Content.Headers.TryAddWithoutValidation("x-internal", secret));
                Assert.True(reply.TrailingHeaders.TryAddWithoutValidation("x-api-key", secret));
                return reply;
            });
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = Content(payload, media) };
            foreach (string header in new[] { "aUtHoRiZaTiOn", "Cookie", "Api-Key", "X-Goog-Api-Key", "OpenAI-Project", "Anthropic-Organization-Id" })
            {
                Assert.True(request.Headers.TryAddWithoutValidation(header, secret));
            }
            using var response = await client.SendAsync(request, token);
            Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync(token));
        }

        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        foreach (string representation in new[] { secret, escaped, jsonEscaped, base64, base64Url, Convert.ToBase64String([0xff, .. Utf8(secret), 0xfe]) })
        {
            Assert.DoesNotContain(representation, disk, StringComparison.Ordinal);
        }
        var exchange = JsonElement.Parse(disk).GetProperty("exchanges")[0];
        var diskBody = exchange.GetProperty("request").GetProperty("body");
        if (media == "application/octet-stream")
        {
            Assert.Equal(Utf8(expected), diskBody.GetProperty("base64").GetBytesFromBase64());
        }
        Assert.Empty(exchange.GetProperty("request").GetProperty("headers").EnumerateObject());
        var saved = exchange.GetProperty("response");
        Assert.Empty(saved.GetProperty("trailers").EnumerateObject());
        Assert.False(saved.GetProperty("headers").TryGetProperty("Set-Cookie", out _));
        Assert.False(saved.GetProperty("contentHeaders").TryGetProperty("x-internal", out _));

        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
        using var next = new HttpRequestMessage(HttpMethod.Post, Address + "?session=different&SESSION=different&keep=ok")
        { Content = Content(payload, media) };
        using var result = await replay.SendAsync(next, token);
        byte[] replayBytes = await result.Content.ReadAsByteArrayAsync(token);
        string replayed = Encoding.UTF8.GetString(replayBytes);
        if (media == "application/json")
        {
            // JSON whitespace is insignificant (RFC 8259 §2).
            Assert.True(JsonElement.DeepEquals(JsonElement.Parse(expected), JsonElement.Parse(replayed)));
        }
        else
        {
            Assert.Equal(expected, replayed);
        }
        Assert.Equal(Utf8(replayed).Length, result.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task JsonPathFiltersReplaceSelectedNodesInJsonAndMultilineSse()
    {
        // RFC 9535 §§2.3.5, 2.5.2: the filter selects only private entries and the descendant
        // selector finds escaped member names and null values as well.
        // https://www.rfc-editor.org/rfc/rfc9535.html
        const string body = """{"items":[{"private":true,"value":"synthetic-secret"},{"private":false,"value":"public"}],"nested":{"tok\u0065n":null}}""";
        const string expected = """{"items":[{"private":true,"value":"[REDACTED]"},{"private":false,"value":"public"}],"nested":{"token":"[REDACTED]"}}""";
        string wire = "event: update\r\ndata: " + body.Insert(body.IndexOf(",\"nested", StringComparison.Ordinal) + 1, "\r\ndata: ") + "\r\n\r\n";
        using var cassette = new TestCassette();
        var rules = new RedactionOptions { BodyJsonPaths = ["$.items[?@.private == true].value", "$..token"] };
        using (var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules }))
        {
            handler.InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(wire, "text/event-stream")));
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Post, Address) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            using var response = client.Send(request, TestContext.Current.CancellationToken);
            Assert.Equal(wire, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        string disk = await File.ReadAllTextAsync(cassette.Pathname, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("synthetic-secret", disk, StringComparison.Ordinal);
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
        using var responseReplay = await replay.PostAsync(new Uri(Address), new StringContent(body, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        Assert.Equal("event: update\r\ndata: " + expected + "\r\n\r\n",
            await responseReplay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{\"value\":\"synthetic-secret\",\"value\":\"duplicate\"}", "application/json", false)]
    [InlineData("{\"value\":\"synthetic-secret\"", "application/json", false)]
    [InlineData("synthetic-secret", "application/octet-stream", true)]
    [InlineData("data: {\"value\":\"synthetic-secret\"\n\n", "text/event-stream", false)]
    public async Task StructuredAndEncodedBodiesFailClosed(string body, string media, bool contentEncoded)
    {
        // An unsupported representation cannot establish which bytes belong to the selected node.
        using var cassette = new TestCassette();
        var rules = new RedactionOptions { BodyJsonPaths = ["$.value"] };
        using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var response = HandlerTests.Reply(body, media);
                if (contentEncoded)
                {
                    response.Content.Headers.ContentEncoding.Add("synthetic-encoding");
                }
                return Task.FromResult(response);
            }),
        }))
        {
            Assert.Equal(body, await record.GetStringAsync(new Uri(Address), TestContext.Current.CancellationToken));
        }

        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var response = await replay.GetAsync(new Uri(Address), TestContext.Current.CancellationToken);
        string value = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(media == "text/event-stream" ? "data: [REDACTED]\n\n" : "", value);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.DoesNotContain("synthetic-secret", await File.ReadAllTextAsync(cassette.Pathname, TestContext.Current.CancellationToken),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissAndAutoRewriteSanitizeLegacyExchanges()
    {
        // A v1 cassette written before redaction deliberately contains synthetic credentials.
        using var cassette = new TestCassette();
        Directory.CreateDirectory(Path.GetDirectoryName(cassette.Pathname)!);
        const string legacy = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"POST","url":"https://synthetic-user:synthetic-pass@api.example.test/v1?key=legacy-secret#legacy-fragment","headers":{"authorization":["legacy-secret"]},"contentHeaders":{"Content-Type":["application/json"]},"body":{"kind":"json","json":{"value":"legacy-secret","keep":1}}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":"OK","headers":{},"contentHeaders":{"Content-Type":["application/json"]},"trailers":{},"body":{"kind":"json","json":{"value":"legacy-secret"}}}}]}
            """;
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(cassette.Pathname, legacy, token);
        var rules = new RedactionOptions { BodyJsonPaths = ["$.value"] };
        using (var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules })))
        {
            using var content = new StringContent("""{"value":"actual-secret","keep":2}""", Encoding.UTF8, "application/json");
            var error = await Assert.ThrowsAsync<CassetteMissException>(() => replay.PostAsync(new Uri(Address + "?key=actual-secret"), content, token));
            Assert.Contains("keep", error.Message, StringComparison.Ordinal);
            AssertClean(error.Message);
        }
        using var auto = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Auto, Redaction = rules, FailOnCi = false })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply("new fixture"))),
        });
        Assert.Equal("new fixture", await auto.GetStringAsync(new Uri(Address), token));
        AssertClean(await File.ReadAllTextAsync(cassette.Pathname, token));

        static void AssertClean(string value)
        {
            foreach (string secret in new[] { "legacy-secret", "actual-secret", "legacy-fragment", "synthetic-user", "synthetic-pass" })
            {
                Assert.DoesNotContain(secret, value, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("$[?]", null)]
    [InlineData("@.token", null)]
    [InlineData(null, "[")]
    public void InvalidRuleConfigurationFailsBeforeRecording(string? path, string? pattern)
    {
        using var cassette = new TestCassette();
        Assert.ThrowsAny<ArgumentException>(() => new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Redaction = new RedactionOptions { BodyJsonPaths = path is null ? [] : [path], BodyRegexPatterns = pattern is null ? [] : [pattern] },
        }));
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Fact]
    public async Task ScrubsUnicodeFormValuesAndPreservesOrdinaryFormFields()
    {
        // WHATWG URL §5.1 splits at '&' and the first '=', then UTF-8 decodes percent escapes
        // and treats '+' as a space. Duplicate credential fields must both be covered.
        // https://url.spec.whatwg.org/#concept-urlencoded-parser
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        const string form = "tag=%E9%9B%AA+sample&p%61ssword=secret-one&PASSWORD=secret-two&keep=%5Bdraft%5D&hidden-name=secret-three";
        const string expected = "tag=%5BREDACTED%5D&p%61ssword=%5BREDACTED%5D&PASSWORD=%5BREDACTED%5D&keep=%5Bdraft%5D&%5BREDACTED%5D=%5BREDACTED%5D";
        var rules = new RedactionOptions { BodyRegexPatterns = ["雪 sample", "hidden-name"], QueryKeys = ["hidden-name"] };
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(form, "application/x-www-form-urlencoded"))),
        });
        Assert.Equal(form, await record.GetStringAsync(new Uri(Address), token));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain("secret-one", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-two", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-three", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-name", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("%E9%9B%AA", disk, StringComparison.OrdinalIgnoreCase);
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
        Assert.Equal(expected, await replay.GetStringAsync(new Uri(Address), token));
    }

    [Fact]
    public async Task RedactionMarkerRemainsStableWhenARegexAlsoMatchesItsLetters()
    {
        // Reapplying a rule to an existing cassette must preserve the same substitute.
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        const string body = """{"name":"SYNTHETIC"}""";
        var rules = new RedactionOptions { BodyRegexPatterns = ["[A-Z]+"] };
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(body, "application/json"))),
        });
        Assert.Equal(body, await record.GetStringAsync(new Uri(Address), token));
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
        string replayed = await replay.GetStringAsync(new Uri(Address), token);
        Assert.Equal(Mask, JsonElement.Parse(replayed).GetProperty("name").GetString());
    }

    [Fact]
    public async Task RebuildsLegacyStreamMetadataFromRedactedWireBeforeAnAutoSave()
    {
        // Editing redundant parsed fields in a v1 cassette must not bypass the wire redactor.
        using var cassette = new TestCassette();
        Directory.CreateDirectory(Path.GetDirectoryName(cassette.Pathname)!);
        const string legacy = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://api.example.test/events","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{"Content-Type":["text/event-stream"]},"trailers":{},"body":{"kind":"sse","sse":[{"wire":"data: public\n\n","event":"message","id":"","data":"legacy-secret"}]}}}]}
            """;
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(cassette.Pathname, legacy, token);
        using var auto = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Auto,
            Redaction = new RedactionOptions { BodyRegexPatterns = ["legacy-secret"] },
            FailOnCi = false,
        })
        { InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply("new fixture"))) });
        Assert.Equal("new fixture", await auto.GetStringAsync(new Uri(Address), token));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain("legacy-secret", disk, StringComparison.Ordinal);
        Assert.Equal("public", JsonElement.Parse(disk).GetProperty("exchanges")[1].GetProperty("response")
            .GetProperty("body").GetProperty("sse")[0].GetProperty("data").GetString());
    }

    [Fact]
    public async Task EncodedSseIdsAreRedactedInWireAndInheritedMetadata()
    {
        // RFC 4648 §4 defines the standalone encoding. WHATWG §9.2.6 remembers an
        // accepted ID for subsequent events that omit the field.
        // https://www.rfc-editor.org/rfc/rfc4648.html#section-4
        // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        const string marker = "synthetic-private-id";
        string encoded = Convert.ToBase64String(Utf8(marker));
        string wire = $"id: {encoded}\ndata: one\n\ndata: two\n\n";
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        var rules = new RedactionOptions { BodyRegexPatterns = [marker] };
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(wire, "text/event-stream"))),
        });
        Assert.Equal(wire, await record.GetStringAsync(new Uri(Address), token));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain(encoded, disk, StringComparison.Ordinal);
        var frames = JsonElement.Parse(disk).GetProperty("exchanges")[0].GetProperty("response").GetProperty("body").GetProperty("sse");
        string safeId = Convert.ToBase64String(Utf8(Mask));
        Assert.All(frames.EnumerateArray(), frame => Assert.Equal(safeId, frame.GetProperty("id").GetString()));
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal($"id: {safeId}\ndata: one\n\ndata: two\n\n", await replay.GetStringAsync(new Uri(Address), token));
    }

    [Property(MaxTest = 48, Replay = "43,101")]
    public bool SseTextFieldsRedactBase64Variants(byte choice, bool urlSafe, bool padded)
    {
        // RFC 4648 §§4–5 define the two alphabets. Convert supplies the encoding oracle.
        // The initial "???" forces a '/' in the standard encoding for every case.
        // WHATWG SSE strips one optional space after the field colon.
        // https://www.rfc-editor.org/rfc/rfc4648.html#section-5
        // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        // The replacement differs by 12 UTF-8 bytes, so the same padding applies.
        const string secret = "synthetic-private-keys";
        string suffix = new('x', choice % 5);
        string ending = new[] { "\n", "\r", "\r\n" }[choice % 3];
        string prefix = choice % 2 == 0 ? "id: " : "event:";
        string input = Encode("???" + secret + suffix);
        string expected = Encode("???" + Mask + suffix);
        var redactor = new Redactor(new RedactionOptions { BodyRegexPatterns = [secret] });
        byte[] wire = Utf8(prefix + input + ending + "data: plain" + ending + ending);
        byte[] actual = redactor.Body(wire, new("text/event-stream"), encoded: false);
        return Utf8(prefix + expected + ending + "data: plain" + ending + ending).AsSpan().SequenceEqual(actual);

        string Encode(string value)
        {
            string result = Convert.ToBase64String(Utf8(value));
            if (urlSafe)
            {
                result = result.Replace('+', '-').Replace('/', '_');
            }
            return padded ? result : result.TrimEnd('=');
        }
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static ByteArrayContent Content(byte[] bytes, string media)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new(media);
        return content;
    }
}
