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

**Known limitation** — This milestone records headers, URLs and bodies as supplied. Cassette files and miss diagnostics can contain secrets or personal data. Record synthetic traffic only.
