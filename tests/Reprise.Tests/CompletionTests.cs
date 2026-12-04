using System.Net;
using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class CompletionTests
{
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

    private sealed class UnframedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? throw new InvalidOperationException("Transport EOF was not observed.") :
                base.ReadAsync(buffer, cancellationToken);
    }
}
