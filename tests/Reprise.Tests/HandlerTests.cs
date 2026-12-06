using System.Net;
using System.Text;
using System.Text.Json;
using Json.Schema;
using Xunit;

namespace Reprise.Tests;

public sealed class HandlerTests
{
    [Theory]
    [InlineData(" { \"value\":\"\\uD800\" } ")]
    [InlineData(" { \"\\uD800\":1 } ")]
    public async Task LoneSurrogateEscapesAreRecordedAndMatchedAsOpaqueBytes(string body)
    {
        // RFC 8259 §8.2 warns that escaped unpaired surrogates have unpredictable behavior.
        // There is no Unicode scalar value for the escape. The valid fallback is the exact wire.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-8.2
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        var endpoint = new Uri("https://api.example.test/v1");
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply(body, "application/json"))))
        using (var reply = await record.PostAsync(endpoint, new StringContent(body, Encoding.UTF8, "application/json"), token))
        {
            Assert.Equal(body, await reply.Content.ReadAsStringAsync(token));
        }
        using var replay = Create(cassette, RepriseMode.Replay);
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.PostAsync(endpoint,
            new StringContent(body.Trim(), Encoding.UTF8, "application/json"), token));
        using var replayed = await replay.PostAsync(endpoint, new StringContent(body, Encoding.UTF8, "application/json"), token);
        Assert.Equal(body, await replayed.Content.ReadAsStringAsync(token));
    }
    private const string Address = "https://api.example.test/v1";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecordsAndReplaysHttpMetadataAndJson()
    {
        // The fake provider independently defines status, headers, and JSON value.
        using var cassette = new TestCassette();
        using (var client = Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var response = Reply("""{"output":[3,true]}""", "application/json", HttpStatusCode.Accepted);
            response.Version = HttpVersion.Version20;
            response.ReasonPhrase = "Synthetic";
            response.Headers.Add("X-Reply", ["first", "second"]);
            response.TrailingHeaders.Add("X-Trailer", "complete");
            return Task.FromResult(response);
        }))
        using (var request = new HttpRequestMessage(HttpMethod.Post, Address + "?b=2&a=1")
        {
            Content = new StringContent("""{"b":2,"a":1}""", Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add("X-Synthetic", "request");
            using var response = await client.SendAsync(request, Cancellation);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        string raw = await File.ReadAllTextAsync(cassette.Pathname, Cancellation);
        Assert.DoesNotContain('\r', raw);
        Assert.StartsWith("{\n  \"formatVersion\": 1,\n  \"exchanges\": [", raw, StringComparison.Ordinal);
        Assert.EndsWith("\n", raw, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(raw);
        var exchange = document.RootElement.GetProperty("exchanges")[0];
        Assert.Equal("request", exchange.GetProperty("request").GetProperty("headers").GetProperty("X-Synthetic")[0].GetString());
        Assert.True(exchange.GetProperty("response").GetProperty("body").GetProperty("json").GetProperty("output")[1].GetBoolean());

        var schema = JsonSchema.FromText(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "cassette.schema.json"), Cancellation));
        Assert.True(schema.Evaluate(document.RootElement).IsValid);
        // JSON Schema 2020-12 validation §6: const, required and numeric bounds reject these edits.
        using var invalidVersion = JsonDocument.Parse(raw.Replace("\"formatVersion\": 1", "\"formatVersion\": 2", StringComparison.Ordinal));
        using var invalidStatus = JsonDocument.Parse(raw.Replace("\"statusCode\": 202", "\"statusCode\": 1000", StringComparison.Ordinal));
        Assert.False(schema.Evaluate(invalidVersion.RootElement).IsValid);
        Assert.False(schema.Evaluate(invalidStatus.RootElement).IsValid);
        // The read path rejects these independently of external schema tooling.
        await File.WriteAllTextAsync(cassette.Pathname, invalidVersion.RootElement.GetRawText(), Cancellation);
        Assert.Throws<InvalidDataException>(() => new RepriseHandler(cassette.Pathname, Options(RepriseMode.Replay)));
        await File.WriteAllTextAsync(cassette.Pathname, invalidStatus.RootElement.GetRawText(), Cancellation);
        Assert.Throws<InvalidDataException>(() => new RepriseHandler(cassette.Pathname, Options(RepriseMode.Replay)));
        await File.WriteAllTextAsync(cassette.Pathname, raw, Cancellation);

        using var replay = Create(cassette, RepriseMode.Replay);
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, Address + "?a=1&b=2")
        {
            Content = new StringContent("""{ "a":1,"b":2}""", Encoding.UTF8, "application/json"),
        };
        using var result = await replay.SendAsync(replayRequest, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        Assert.Equal("Synthetic", result.ReasonPhrase);
        Assert.Equal(HttpVersion.Version20, result.Version);
        Assert.Same(replayRequest, result.RequestMessage);
        Assert.Equal(["first", "second"], result.Headers.GetValues("X-Reply"));
        Assert.Equal("complete", Assert.Single(result.TrailingHeaders.GetValues("X-Trailer")));
        Assert.Equal("application/json", result.Content.Headers.ContentType!.MediaType);
        using var body = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.Equal(3, body.RootElement.GetProperty("output")[0].GetInt32());
    }

    [Theory]
    [InlineData("text/event-stream", "\uFEFF: hello\r\ndata: μ\r\ndata: two\r\n\r\n", "sse")]
    [InlineData("application/x-ndjson", "{ \"a\": 2 }\r\n\nnull\n", "ndjson")]
    [InlineData("application/x-ndjson", "{not-json}\n", "base64")]
    [InlineData("application/json", "{not-json}", "base64")]
    [InlineData("text/plain", "synthetic text\r\n", "text")]
    [InlineData("application/xml", "<synthetic/>", "text")]
    [InlineData("application/x-www-form-urlencoded", "item=synthetic%20value", "text")]
    public async Task BodyKindsPreserveProviderBytes(string mediaType, string payload, string kind)
    {
        using var cassette = new TestCassette();
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        using (var client = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply(payload, mediaType))))
        using (var response = await client.GetAsync(Address, Cancellation))
        {
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync(Cancellation));
        }

        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(cassette.Pathname, Cancellation));
        Assert.Equal(kind, document.RootElement.GetProperty("exchanges")[0].GetProperty("response")
            .GetProperty("body").GetProperty("kind").GetString());
        var schema = JsonSchema.FromText(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "cassette.schema.json"), Cancellation));
        Assert.True(schema.Evaluate(document.RootElement).IsValid);
        using var replay = Create(cassette, RepriseMode.Replay);
        using var result = await replay.GetAsync(Address, Cancellation);
        Assert.Equal(bytes, await result.Content.ReadAsByteArrayAsync(Cancellation));
    }

    [Theory]
    [InlineData("text/plain", "iso-8859-1", false, "text")]
    [InlineData("text/plain", "utf-8", false, "base64")]
    [InlineData("application/octet-stream", null, false, "base64")]
    [InlineData("application/json", null, true, "base64")]
    public async Task CapturesDeclaredCharsetAndOpaqueBytes(string mediaType, string? charset, bool encoded, string kind)
    {
        // 0xE9 is Latin-1 U+00E9 and an incomplete UTF-8 sequence at EOF.
        // A content encoding makes even a body with a declared JSON media type opaque.
        byte[] bytes = encoded ? "{}"u8.ToArray() : [0xe9];
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new(mediaType) { CharSet = charset };
            if (encoded)
            {
                content.Headers.ContentEncoding.Add("synthetic");
            }
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }))
        using (var response = await record.GetAsync(Address, Cancellation))
        {
            using var stream = await response.Content.ReadAsStreamAsync(Cancellation);
            using var result = new MemoryStream();
            await stream.CopyToAsync(result, Cancellation);
            Assert.Equal(bytes, result.ToArray());
        }
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(cassette.Pathname, Cancellation));
        var body = document.RootElement.GetProperty("exchanges")[0].GetProperty("response").GetProperty("body");
        Assert.Equal(kind, body.GetProperty("kind").GetString());
        if (kind == "text")
        {
            Assert.Equal("é", body.GetProperty("text").GetString());
        }
        using var replay = Create(cassette, RepriseMode.Replay);
        using var resultResponse = await replay.GetAsync(Address, Cancellation);
        Assert.Equal(bytes, await resultResponse.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.Equal(charset, resultResponse.Content.Headers.ContentType!.CharSet);
    }

    [Fact]
    public async Task MissingReplayNeverCallsNetworkAndReportsClosestMismatch()
    {
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("recorded"))))
        {
            await GetAsync(record, "/unrelated");
            using var body = new StringContent("""{"count":1}""", Encoding.UTF8, "application/json");
            using var response = await record.PostAsync(Address + "/closest", body, Cancellation);
        }

        // Any-order diagnostics compare every eligible request. Exact method and URL outrank an unrelated GET.
        using var replay = Create(cassette, RepriseMode.Replay, anyOrder: true);
        using var changed = new StringContent("""{"count":2}""", Encoding.UTF8, "application/json");
        var error = await Assert.ThrowsAsync<CassetteMissException>(() => replay.PostAsync(Address + "/closest", changed, Cancellation));
        Assert.Contains("closest", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("unrelated", error.Message, StringComparison.Ordinal);
        Assert.Contains("- body: {\"count\":1}", error.Message, StringComparison.Ordinal);
        Assert.Contains("+ body: {\"count\":2}", error.Message, StringComparison.Ordinal);
        using var noFile = new TestCassette();
        using var offline = Create(noFile, RepriseMode.Replay);
        await Assert.ThrowsAsync<CassetteMissException>(() => offline.GetAsync(Address, Cancellation));
        Assert.False(File.Exists(noFile.Pathname));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsumesMatchingExchangesOnceAndInOrder(bool anyOrder)
    {
        using var cassette = new TestCassette();
        var count = 0;
        string[] replies = ["first", "second", "third"];
        using (var record = Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(Reply(replies[count++]))))
        {
            await GetAsync(record, "/same");
            await GetAsync(record, "/other");
            await GetAsync(record, "/same");
        }

        using var replay = Create(cassette, RepriseMode.Replay, anyOrder: anyOrder);
        if (anyOrder)
        {
            Assert.Equal("second", await GetAsync(replay, "/other"));
            Assert.Equal("first", await GetAsync(replay, "/same"));
        }
        else
        {
            await Assert.ThrowsAsync<CassetteMissException>(() => GetAsync(replay, "/other"));
            Assert.Equal("first", await GetAsync(replay, "/same"));
            Assert.Equal("second", await GetAsync(replay, "/other"));
        }

        Assert.Equal("third", await GetAsync(replay, "/same"));
        await Assert.ThrowsAsync<CassetteMissException>(() => GetAsync(replay, "/same"));
    }

    [Fact]
    public async Task AutoReplaysExistingAndAddsNetworkMisses()
    {
        using var cassette = new TestCassette();
        using (var initial = Create(cassette, RepriseMode.Auto, (_, _) => Task.FromResult(Reply("existing"))))
        {
            Assert.Equal("existing", await GetAsync(initial, "/old"));
        }
        using (var auto = Create(cassette, RepriseMode.Auto, (request, _) =>
        {
            Assert.EndsWith("/new", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            return Task.FromResult(Reply("fresh"));
        }))
        {
            Assert.Equal("existing", await GetAsync(auto, "/old"));
            Assert.Equal("fresh", await GetAsync(auto, "/new"));
        }

        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("existing", await GetAsync(replay, "/old"));
        Assert.Equal("fresh", await GetAsync(replay, "/new"));
    }

    [Fact]
    public async Task AutoInsertsMissesBeforeTheNextExpectedExchange()
    {
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("existing"))))
        {
            await GetAsync(record, "/old");
        }
        int calls = 0;
        using (var auto = Create(cassette, RepriseMode.Auto, (_, _) =>
            Task.FromResult(Reply(++calls == 1 ? "first live" : "second live"))))
        {
            Assert.Equal("first live", await GetAsync(auto, "/inserted"));
            Assert.Equal("second live", await GetAsync(auto, "/inserted"));
            Assert.Equal("existing", await GetAsync(auto, "/old"));
        }

        // A replay of the same call sequence should take the two new exchanges before the old one.
        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("first live", await GetAsync(replay, "/inserted"));
        Assert.Equal("second live", await GetAsync(replay, "/inserted"));
        Assert.Equal("existing", await GetAsync(replay, "/old"));
    }

    [Fact]
    public async Task AnOpenReaderKeepsItsOriginalBytesDuringAReplacementAttempt()
    {
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("first revision"))))
        {
            await GetAsync(record);
        }

        using var writer = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("replacement revision")));
        using (var reader = new FileStream(cassette.Pathname, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            using var response = await writer.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, Cancellation);
            using var body = await response.Content.ReadAsStreamAsync(Cancellation);
            // Windows can refuse replacement while the destination has an open handle.
            // Either outcome must leave this reader's original bytes intact.
            var error = await Record.ExceptionAsync(() => body.CopyToAsync(Stream.Null, Cancellation));
            if (error is not null)
            {
                Assert.True(OperatingSystem.IsWindows() && (error is IOException or UnauthorizedAccessException), error.ToString());
            }
            using var original = await JsonDocument.ParseAsync(reader, cancellationToken: Cancellation);
            Assert.Equal("first revision", original.RootElement.GetProperty("exchanges")[0]
                .GetProperty("response").GetProperty("body").GetProperty("text").GetString());
        }

        Assert.Equal("replacement revision", await GetAsync(writer));
        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("replacement revision", await GetAsync(replay));
    }

    [Theory]
    [InlineData(HttpCompletionOption.ResponseContentRead)]
    [InlineData(HttpCompletionOption.ResponseHeadersRead)]
    public async Task FailedReplacementRemovesTheTemporaryFileAndCanRetry(HttpCompletionOption completion)
    {
        using var cassette = new TestCassette();
        Directory.CreateDirectory(cassette.Pathname);
        using var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("retry")));
        var error = await Record.ExceptionAsync(async () =>
        {
            using var response = await record.GetAsync(Address + "/failed", completion, Cancellation);
            using var body = await response.Content.ReadAsStreamAsync(Cancellation);
            await body.CopyToAsync(Stream.Null, Cancellation);
        });
        // File.Move can report an I/O or access error. HttpContent wraps IOException during buffering.
        // https://learn.microsoft.com/dotnet/api/system.io.file.move?view=net-10.0
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Net.Http/src/System/Net/Http/HttpContent.cs#L3261-L3298
        bool expected = completion == HttpCompletionOption.ResponseContentRead
            ? error is UnauthorizedAccessException or HttpRequestException { InnerException: IOException }
            : error is UnauthorizedAccessException or IOException;
        Assert.True(expected, error?.ToString());
        Assert.True(Directory.Exists(cassette.Pathname));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cassette.Pathname)!));
        Directory.Delete(cassette.Pathname);

        Assert.Equal("retry", await GetAsync(record, "/successful"));
        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("retry", await GetAsync(replay, "/successful"));
        await Assert.ThrowsAsync<CassetteMissException>(() => GetAsync(replay, "/failed"));
    }

    [Fact]
    public async Task RecordsJsonAtTheBodyDepthLimit()
    {
        // System.Text.Json's default document depth is 64. The cassette adds its own enclosing objects.
        string json = new string('[', 64) + "42" + new string(']', 64);
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply(json, "application/json"))))
        {
            Assert.Equal(json, await GetAsync(record));
        }
        using var replay = Create(cassette, RepriseMode.Replay);
        using var response = await replay.GetAsync(Address, Cancellation);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(Cancellation));
        var element = body.RootElement;
        for (int i = 0; i < 64; i++)
        {
            element = element[0];
        }
        Assert.Equal(42, element.GetInt32());
    }

    [Fact]
    public async Task HeadCanBeRecordedWithoutReadingTheBody()
    {
        // RFC 9110 §9.3.2 permits Content-Length in HEAD even though its body is absent.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-9.3.2
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content.Headers.ContentLength = 127;
            return Task.FromResult(response);
        }))
        using (var request = new HttpRequestMessage(HttpMethod.Head, Address))
        using (var response = await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancellation))
        {
            Assert.Equal(127, response.Content.Headers.ContentLength);
        }
        using var replay = Create(cassette, RepriseMode.Replay);
        using var next = new HttpRequestMessage(HttpMethod.Head, Address);
        using var result = await replay.SendAsync(next, Cancellation);
        Assert.Equal(127, result.Content.Headers.ContentLength);
        Assert.Empty(await result.Content.ReadAsByteArrayAsync(Cancellation));
    }

    [Fact]
    public async Task FailedHeaderOnlyRecordingDisposesTheProviderResponse()
    {
        // RFC 9110 §15.3.5 specifies that a 204 response ends at the headers.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-15.3.5
        using var cassette = new TestCassette();
        Directory.CreateDirectory(cassette.Pathname);
        using var body = new MemoryStream();
        using var record = Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StreamContent(body) }));

        var error = await Record.ExceptionAsync(async () =>
        {
            using var response = await record.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, Cancellation);
        });
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.False(body.CanRead);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cassette.Pathname)!));
    }

    [Fact]
    public async Task RecordReplacesPreviousSessionAndPassthroughLeavesFilesAlone()
    {
        using var cassette = new TestCassette();
        using (var original = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("old"))))
        {
            await GetAsync(original);
        }
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("replacement"))))
        {
            Assert.Equal("replacement", await GetAsync(record));
        }
        byte[] before = await File.ReadAllBytesAsync(cassette.Pathname, Cancellation);
        using (var passthrough = Create(cassette, RepriseMode.Passthrough, (_, _) => Task.FromResult(Reply("direct"))))
        {
            Assert.Equal("direct", await GetAsync(passthrough));
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(cassette.Pathname, Cancellation));
        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("replacement", await GetAsync(replay));
        await Assert.ThrowsAsync<CassetteMissException>(() => GetAsync(replay));
    }

    [Fact]
    public async Task CustomMatcherReceivesBothRequests()
    {
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("custom"))))
        {
            await GetAsync(record);
        }
        using var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Replay,
            RequestMatcher = new HostMatcher(),
        });
        using var replay = new HttpClient(handler);
        Assert.Equal("custom", await GetAsync(replay, "/different-path"));
    }

    [Fact]
    public async Task RecordsOneConcurrentSessionInRequestOrder()
    {
        using var cassette = new TestCassette();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var record = Create(cassette, RepriseMode.Record, async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/first", StringComparison.Ordinal))
            {
                firstEntered.SetResult();
                await finishFirst.Task.WaitAsync(cancellationToken);
                return Reply("one");
            }
            return Reply("two");
        }))
        {
            Task<string> first = GetAsync(record, "/first");
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
            Assert.Equal("two", await GetAsync(record, "/second"));
            finishFirst.SetResult();
            Assert.Equal("one", await first);
        }

        using var replay = Create(cassette, RepriseMode.Replay);
        Assert.Equal("one", await GetAsync(replay, "/first"));
        Assert.Equal("two", await GetAsync(replay, "/second"));
    }

    [Fact]
    public async Task HeadersReadExposesDataBeforeEndAndAbortKeepsCommittedCassette()
    {
        using var cassette = new TestCassette();
        using (var initial = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("committed"))))
        {
            await GetAsync(initial);
        }
        byte[] before = await File.ReadAllBytesAsync(cassette.Pathname, Cancellation);
        using var record = Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new EarlyDataStream()) };
            response.Content.Headers.ContentType = new("text/event-stream");
            return Task.FromResult(response);
        });
        using (var response = await record.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, Cancellation))
        {
            using var body = await response.Content.ReadAsStreamAsync(Cancellation);
            var first = new byte[32];
            int length = await body.ReadAsync(first, Cancellation);
            Assert.Equal("data: early\n\n", Encoding.UTF8.GetString(first, 0, length));
            Assert.Equal(before, await File.ReadAllBytesAsync(cassette.Pathname, Cancellation));
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(cassette.Pathname, Cancellation));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(cassette.Pathname)!));
    }

    [Fact]
    public void RecordsAndReplaysSynchronousRequests()
    {
        using var cassette = new TestCassette();
        using (var record = Create(cassette, RepriseMode.Record, (_, _) => Task.FromResult(Reply("sync"))))
        using (var request = new HttpRequestMessage(HttpMethod.Get, Address))
        using (var response = record.Send(request, Cancellation))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        using var replay = Create(cassette, RepriseMode.Replay);
        using var next = new HttpRequestMessage(HttpMethod.Get, Address);
        using var result = replay.Send(next, Cancellation);
        using var reader = new StreamReader(result.Content.ReadAsStream(Cancellation));
        Assert.Equal("sync", reader.ReadToEnd());
    }

    internal static RepriseOptions Options(RepriseMode mode, bool anyOrder = false) =>
        new() { Mode = mode, AnyOrder = anyOrder, FailOnCi = false };

    internal static HttpClient Create(TestCassette cassette, RepriseMode mode,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? send = null, bool anyOrder = false)
    {
        var handler = new RepriseHandler(cassette.Pathname, Options(mode, anyOrder));
        if (send is not null)
        {
            handler.InnerHandler = new FakeProvider(send);
        }
        return new HttpClient(handler);
    }

    internal static HttpResponseMessage Reply(string body, string mediaType = "text/plain", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    internal static Task<string> GetAsync(HttpClient client, string suffix = "") =>
        client.GetStringAsync(Address + suffix, Cancellation);

    private sealed class HostMatcher : IRequestMatcher
    {
        public bool IsMatch(RequestSnapshot recorded, RequestSnapshot actual) =>
            actual.Url.Host == recorded.Url.Host;
    }

    internal sealed class FakeProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken).GetAwaiter().GetResult();
    }

    private sealed class EarlyDataStream() : MemoryStream("data: early\n\n"u8.ToArray())
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length
                ? throw new InvalidOperationException("The provider has not finished streaming.")
                : base.ReadAsync(buffer, cancellationToken);
    }
}
