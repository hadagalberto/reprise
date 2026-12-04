# Reprise

Reprise records HTTP exchanges into JSON cassettes and replays them in .NET 10 tests. It works with any client that accepts an `HttpClient` or `HttpMessageHandler`. See the [Portuguese README](README.pt-BR.md).

## Replay a cassette

Supply the path to an existing cassette and the request expected by your test.

```csharp
using var handler = new RepriseHandler(cassettePath, new RepriseOptions
{
    Mode = RepriseMode.Replay,
});
using var client = new HttpClient(handler);
using var response = await client.GetAsync("https://api.example.test/v1", cancellationToken);
string text = await response.Content.ReadAsStringAsync(cancellationToken);
```

Use `Record` with a synthetic provider to create a cassette, then open a new handler in `Replay` to run the test offline. Use a separate file per test. The [cassette format](docs/cassettes.md) describes modes, matching and stream recording.

Reprise removes common credential headers and query values. Configure body rules for secrets in payloads. [Redaction and known limitations](docs/redaction.md)

Select a [provider profile](docs/providers.md) for provider-specific request matching. Use [stream timing](docs/cassettes.md#stream-timing) to replay recorded pauses.

Use [Microsoft.Extensions.AI integration](docs/extensions-ai.md) for typed chat and embedding calls. [xUnit v3, NUnit and MSTest fixtures](docs/test-frameworks.md) choose a cassette per test case and report replay misses. The [local `reprise` CLI](docs/cli.md) lists and shows cassettes, checks redaction, prunes unused recordings, validates versions and reports usage.
