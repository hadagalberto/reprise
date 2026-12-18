# Reprise

[![NuGet RepriseHttp](https://img.shields.io/nuget/v/RepriseHttp.svg?label=RepriseHttp)](https://www.nuget.org/packages/RepriseHttp)
[![NuGet RepriseHttp.Cli](https://img.shields.io/nuget/v/RepriseHttp.Cli.svg?label=RepriseHttp.Cli)](https://www.nuget.org/packages/RepriseHttp.Cli)

Reprise records HTTP exchanges into JSON cassettes and replays them in .NET 10 tests. It works with any client that accepts an `HttpClient` or `HttpMessageHandler`. See the [Portuguese README](README.pt-BR.md).

## Install

The packages are on NuGet under the `RepriseHttp` prefix, because the `Reprise` ID on nuget.org belongs to another project. The namespaces are still `Reprise`, so code keeps `using Reprise;`.

| Package | Install | Contents |
| --- | --- | --- |
| [`RepriseHttp`](https://www.nuget.org/packages/RepriseHttp) | `dotnet add package RepriseHttp` | HTTP handler, cassettes, matching and redaction |
| [`RepriseHttp.Xunit`](https://www.nuget.org/packages/RepriseHttp.Xunit) | `dotnet add package RepriseHttp.Xunit` | Per-test cassette fixtures for xUnit v3 |
| [`RepriseHttp.NUnit`](https://www.nuget.org/packages/RepriseHttp.NUnit) | `dotnet add package RepriseHttp.NUnit` | Per-test cassette fixtures for NUnit |
| [`RepriseHttp.MSTest`](https://www.nuget.org/packages/RepriseHttp.MSTest) | `dotnet add package RepriseHttp.MSTest` | Per-test cassette fixtures for MSTest |
| [`RepriseHttp.Extensions.AI`](https://www.nuget.org/packages/RepriseHttp.Extensions.AI) | `dotnet add package RepriseHttp.Extensions.AI` | Microsoft.Extensions.AI chat and embedding recording |
| [`RepriseHttp.Cli`](https://www.nuget.org/packages/RepriseHttp.Cli) | `dotnet tool install --global RepriseHttp.Cli` | The `reprise` command |

## Record and replay a cassette

Add the `RepriseHttp` package to your .NET 10 test project and import the `Reprise` namespace. Supply a cassette path, a cancellation token and an `HttpMessageHandler` as `transport`. This example records through a synthetic transport that serves the example URL, then replays from disk. Leave `REPRISE_MODE` unset when running both parts so each handler uses its configured mode.

```csharp
var endpoint = new Uri("https://api.example.test/v1");
using (var recorder = new RepriseHandler(cassettePath, new RepriseOptions { Mode = RepriseMode.Record })
{
    InnerHandler = transport,
})
using (var live = new HttpClient(recorder))
using (var recorded = await live.GetAsync(endpoint, cancellationToken))
{
    recorded.EnsureSuccessStatusCode();
}

using var handler = new RepriseHandler(cassettePath, new RepriseOptions
{
    Mode = RepriseMode.Replay,
});
using var client = new HttpClient(handler);
using var response = await client.GetAsync(endpoint, cancellationToken);
string text = await response.Content.ReadAsStringAsync(cancellationToken);
```

Create the cassette once and run your test suite with the replay portion. Use a separate file per test. To record through the network, use your provider's endpoint and omit `InnerHandler` to use the default HTTP transport. [Cassette modes and format](docs/cassettes.md), [Request matching](docs/matching.md)

Reprise removes common credential headers and query values. Configure body rules for secrets in payloads. [Redaction and known limitations](docs/redaction.md)

Select a [provider profile](docs/providers.md) for provider-specific request matching. Use [stream timing](docs/cassettes.md#stream-timing) to replay recorded pauses.

Use [Microsoft.Extensions.AI integration](docs/extensions-ai.md) for typed chat and embedding calls. [xUnit v3, NUnit and MSTest fixtures](docs/test-frameworks.md) choose a cassette per test case and report replay misses. The [`reprise` CLI](docs/cli.md) lists and shows cassettes, checks redaction, prunes unused recordings, validates versions and reports usage.

## Build from source

Build with the .NET 10 SDK. From the repository root, `dotnet pack -c Release` creates the packages in `artifacts/packages`, which you can use as a local package source to try unreleased changes. The manual **Pack dry run** workflow produces the same packages as workflow artifacts. Releases are published to NuGet only by the [release workflow](.github/workflows/release.yml) when a `v*` tag is pushed. [Build, test and format checks](CONTRIBUTING.md)

## License

MIT. See [LICENSE](LICENSE).
