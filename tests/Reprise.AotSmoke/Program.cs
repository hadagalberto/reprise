using System.Text;
using Reprise;

const string original = "event: update\r\ndata: {\"text\":\"hello\",\"secret\":\"private-response\"}\r\n\r\n";
const string sanitized = "event: update\r\ndata: {\"text\":\"hello\",\"secret\":\"[REDACTED]\"}\r\n\r\n";
var endpoint = new Uri("https://api.example.test/events");
string path = Path.GetFullPath(args[0]);
var rules = new RedactionOptions { BodyJsonPaths = ["$.secret"] };
using (var record = new HttpClient(new RepriseHandler(path, new RepriseOptions { Mode = RepriseMode.Record, Redaction = rules })
{
    InnerHandler = new SyntheticProvider(original),
}))
{
    await CheckResponseAsync(record, "private-request", original);
}

string cassette = await File.ReadAllTextAsync(path);
if (cassette.Contains("private-request", StringComparison.Ordinal) || cassette.Contains("private-response", StringComparison.Ordinal))
{
    throw new InvalidDataException("The cassette contains synthetic secrets.");
}

using var replay = new HttpClient(new RepriseHandler(path, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = rules }));
await CheckResponseAsync(replay, "different-request-secret", sanitized);

async Task CheckResponseAsync(HttpClient client, string secret, string expected)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
    {
        Content = new StringContent("{\"secret\":\"" + secret + "\"}", Encoding.UTF8, "application/json"),
    };
    using var response = await client.SendAsync(request);
    response.EnsureSuccessStatusCode();
    byte[] wire = await response.Content.ReadAsByteArrayAsync();
    // WHATWG SSE permits CRLF. Redaction replaces only the selected value in this event.
    // https://html.spec.whatwg.org/multipage/server-sent-events.html#parsing-an-event-stream
    if (!wire.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(expected)))
    {
        throw new InvalidDataException("The response does not contain the expected SSE bytes.");
    }
}

internal sealed class SyntheticProvider(string wire) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(wire, Encoding.UTF8, "text/event-stream"),
        });
    }
}
