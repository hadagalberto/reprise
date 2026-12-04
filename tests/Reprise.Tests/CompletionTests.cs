using System.Net;
using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class CompletionTests
{
    // RFC 9110 §§15.3.5, 15.3.6 and 15.4.5 define these status codes without content.
    // https://www.rfc-editor.org/rfc/rfc9110.html#section-15.3.6
    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.ResetContent)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task BodylessStatusIsRecordedWhenOnlyHeadersAreRead(HttpStatusCode status)
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test/v1");
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(new HttpResponseMessage(status))))
        using (var live = await record.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, token))
        {
            Assert.Equal(status, live.StatusCode);
            Assert.True(File.Exists(cassette.Pathname));
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        using var copy = await replay.GetAsync(endpoint, token);
        Assert.Equal(status, copy.StatusCode);
        Assert.Empty(await copy.Content.ReadAsByteArrayAsync(token));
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

    private sealed class UnframedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? throw new InvalidOperationException("Transport EOF was not observed.") :
                base.ReadAsync(buffer, cancellationToken);
    }
}
