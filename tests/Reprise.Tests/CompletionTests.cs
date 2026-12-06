using System.Net;
using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class CompletionTests
{
    // RFC 9110 §6.4.1, §9.3.6 and §15.3.6 define these responses without content.
    // https://www.rfc-editor.org/rfc/rfc9110.html#section-6.4.1
    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.ResetContent)]
    [InlineData(HttpStatusCode.NotModified)]
    [InlineData(HttpStatusCode.SwitchingProtocols)]
    [InlineData(HttpStatusCode.OK, "CONNECT")]
    public async Task BodylessStatusIsRecordedWhenOnlyHeadersAreRead(HttpStatusCode status, string method = "GET")
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test/v1");
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(new HttpResponseMessage(status))))
        using (var request = new HttpRequestMessage(new HttpMethod(method), endpoint))
        using (var live = await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            Assert.Equal(status, live.StatusCode);
            Assert.True(File.Exists(cassette.Pathname));
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var replayRequest = new HttpRequestMessage(new HttpMethod(method), endpoint);
        using var copy = await replay.SendAsync(replayRequest, token);
        Assert.Equal(status, copy.StatusCode);
        Assert.Empty(await copy.Content.ReadAsByteArrayAsync(token));
    }

    [Theory]
    [InlineData("HEAD", HttpStatusCode.OK)]
    [InlineData("GET", HttpStatusCode.NotModified)]
    public async Task BodylessResponseKeepsMetadataAboutTheSelectedRepresentation(string method, HttpStatusCode status)
    {
        // RFC 9110 §§8.4 and 8.6 allow HEAD and 304 to describe the encoded representation
        // that a GET/200 would return, including its length, even though no bytes follow.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-8.6
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        var endpoint = new Uri("https://api.example.test/v1");
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentEncoding.Add("gzip");
            response.Content.Headers.ContentLength = 1024;
            return Task.FromResult(response);
        }))
        using (var request = new HttpRequestMessage(new HttpMethod(method), endpoint))
        using (await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            Assert.True(File.Exists(cassette.Pathname));
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var replayRequest = new HttpRequestMessage(new HttpMethod(method), endpoint);
        using var replayed = await replay.SendAsync(replayRequest, HttpCompletionOption.ResponseHeadersRead, token);
        Assert.Equal(status, replayed.StatusCode);
        Assert.Equal(1024, replayed.Content.Headers.ContentLength);
        Assert.Equal(["gzip"], replayed.Content.Headers.ContentEncoding);
        Assert.Empty(await replayed.Content.ReadAsByteArrayAsync(token));
    }

    // The OpenAI Chat reference places the last usage chunk before the SSE [DONE] event.
    // An SSE line alone cannot dispatch until the blank line described by WHATWG HTML §9.2.6.
    // https://platform.openai.com/docs/api-reference/chat/create
    // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
    [Theory]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", "data: [DONE]\r\n\r\n", true)]
    [InlineData(ProviderProfile.AzureOpenAI, "/openai/deployments/synthetic/chat/completions", "data:[DONE]\n\n", true)]
    [InlineData(ProviderProfile.OpenAICompatible, "/prefix/chat/completions", "data: [DONE]\r\r", true)]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", "data: [DONE]\n", false)]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", ": data: [DONE]\n\n", false)]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", "event: error\ndata: [DONE]\n\n", false)]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", "data: [DONE]\n\ndata: extra", false)]
    [InlineData(ProviderProfile.None, "/v1/chat/completions", "data: [DONE]\n\n", false)]
    [InlineData(ProviderProfile.OpenAI, "/v1/responses", "data: [DONE]\n\n", false)]
    public async Task CommittingWithoutEofRequiresTheDocumentedTerminalFrame(ProviderProfile profile,
        string path, string ending, bool complete)
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test" + path);
        string wire = "data: earlier\n\n" + ending;
        using var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Profile = profile })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                // No Content-Length and no EOF on the body the caller reads.
                var body = new StreamContent(new UnframedStream(Encoding.UTF8.GetBytes(wire)));
                body.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
            }),
        };
        using var record = new HttpClient(handler);
        using (var request = new HttpRequestMessage(HttpMethod.Post, endpoint))
        using (var response = await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            var stream = await response.Content.ReadAsStreamAsync(token);
            var bytes = new byte[Encoding.UTF8.GetByteCount(wire)];
            await stream.ReadExactlyAsync(bytes, token);
            Assert.Equal(wire, Encoding.UTF8.GetString(bytes));
            Assert.False(File.Exists(cassette.Pathname));
        }
        Assert.Equal(complete, File.Exists(cassette.Pathname));
        if (complete)
        {
            using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            using var response = await replay.SendAsync(request, token);
            Assert.Equal(wire, await response.Content.ReadAsStringAsync(token));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTerminalSaveCannotCommitDuringDisposal(bool transportFails)
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        if (!transportFails)
        {
            Directory.CreateDirectory(cassette.Pathname);
        }
        // A provider can emit [DONE] before a failed transport read. Likewise, a
        // failed atomic replacement must stay failed when the caller disposes the body.
        byte[] wire = "data: [DONE]\n\n"u8.ToArray();
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname,
            new RepriseOptions { Mode = RepriseMode.Record, Profile = ProviderProfile.OpenAI })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var content = new StreamContent(transportFails ? new UnframedStream(wire) : new MemoryStream(wire));
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }),
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/v1/chat/completions");
        using (var response = await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            var body = await response.Content.ReadAsStreamAsync(token);
            byte[] received = new byte[wire.Length];
            await body.ReadExactlyAsync(received, token);
            Assert.Equal(wire, received);
            var error = await Record.ExceptionAsync(() => body.ReadAsync(new byte[1], token).AsTask());
            if (transportFails)
            {
                Assert.IsType<InvalidOperationException>(error);
            }
            else
            {
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
                Directory.Delete(cassette.Pathname);
            }
        }
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeHeadersReturnDisposesResponseWithoutRecording(bool synchronous)
    {
        // The transport supplies a bodyless response after cancellation, before the recorder
        // has committed it. That response belongs to the handler until the caller receives it.
        using var cassette = new TestCassette();
        using var cancellation = new CancellationTokenSource();
        using var body = new MemoryStream();
        using var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StreamContent(body) });
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.test/v1");
        if (synchronous)
        {
            Assert.ThrowsAny<OperationCanceledException>(() => record.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token));
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token));
        }
        Assert.False(body.CanRead);
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Fact]
    public async Task AReadCancelledBeforeEofDoesNotCommitEvenAfterATerminalFrame()
    {
        // The fake transport ignores cancellation and returns EOF after cancelling the read.
        // The request must fail and disposal must leave the incomplete attempt uncommitted.
        using var cassette = new TestCassette();
        using var cancellation = new CancellationTokenSource();
        byte[] wire = "data: [DONE]\n\n"u8.ToArray();
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname,
            new RepriseOptions { Mode = RepriseMode.Record, Profile = ProviderProfile.OpenAI })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var body = new StreamContent(new CancelAtEofStream(wire, cancellation));
                body.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
            }),
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/v1/chat/completions");
        using (var response = await record.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
            byte[] actual = new byte[wire.Length];
            await stream.ReadExactlyAsync(actual, cancellation.Token);
            Assert.Equal(wire, actual);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1], cancellation.Token).AsTask());
        }
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SynchronousBufferingCannotCommitWhenCancelledAtEof(bool terminalFrame)
    {
        // A synchronous HttpClient.Send with ResponseContentRead passes its token to
        // serialization. The stream cancels that token before returning EOF.
        using var cassette = new TestCassette();
        using var cancellation = new CancellationTokenSource();
        byte[] wire = terminalFrame ? "data: [DONE]\n\n"u8.ToArray() : "data: reply\n\n"u8.ToArray();
        using var stream = new CancelAtEofStream(wire, cancellation);
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname,
            new RepriseOptions { Mode = RepriseMode.Record, Profile = ProviderProfile.OpenAI })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var content = new StreamContent(stream);
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }),
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.example.test/v1/chat/completions");
        Assert.ThrowsAny<OperationCanceledException>(() => record.Send(request, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Fact]
    public async Task RecordedHeadersReplaceProhibitedOctetsBeforeReplay()
    {
        // RFC 9110 §5.5 allows replacing each prohibited character with one SP.
        // Keep the live transport headers unchanged while sanitizing the cassette.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-5.5
        const string raw = "one\rtwo\nthree\0four";
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test/v1");
        var token = TestContext.Current.CancellationToken;
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
        {
            var response = HandlerTests.Reply("body");
            Assert.True(response.TrailingHeaders.TryAddWithoutValidation("X-Finish", raw));
            return Task.FromResult(response);
        }))
        using (var response = await record.GetAsync(endpoint, token))
        {
            Assert.Equal([raw], response.TrailingHeaders.NonValidated["X-Finish"]);
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var replayed = await replay.GetAsync(endpoint, token);
        Assert.Equal(["one two three four"], replayed.TrailingHeaders.NonValidated["X-Finish"]);
    }

    private sealed class CancelAtEofStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => CancelAtEof() ? 0 : base.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            CancelAtEof() ? ValueTask.FromResult(0) : base.ReadAsync(buffer, cancellationToken);

        private bool CancelAtEof()
        {
            if (Position != Length)
            {
                return false;
            }
            cancellation.Cancel();
            return true;
        }
    }

    private sealed class UnframedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? throw new InvalidOperationException("Transport EOF was not observed.") :
                base.ReadAsync(buffer, cancellationToken);
    }
}
