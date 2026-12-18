# Test framework fixtures

Install the package for your framework from NuGet, for example `dotnet add package RepriseHttp.Xunit`. The package IDs use the `RepriseHttp` prefix because the `Reprise` ID on nuget.org belongs to another project; the namespaces stay `Reprise.Xunit`, `Reprise.NUnit` and `Reprise.MSTest`.

| Framework | Package | Factory |
| --- | --- | --- |
| xUnit v3 | `RepriseHttp.Xunit` | `Reprise.Xunit.Cassette.ForCurrentTest` |
| NUnit 5 | `RepriseHttp.NUnit` | `Reprise.NUnit.Cassette.ForCurrentTest` |
| MSTest | `RepriseHttp.MSTest` | `Reprise.MSTest.Cassette.ForCurrentTest`, with the current `TestContext` as the first argument |

Call the factory inside a running test. The returned `CassetteFixture.Path` identifies that test case's file. Call `CreateHandler` with the desired `RepriseOptions` and pass the handler to `HttpClient`. For a live recording with a custom transport, set `InnerHandler` before the first request. To record or replay typed calls, pass the fixture and options to `UseReprise`. Replay misses write the shared request diff to xUnit's current `ITestOutputHelper`, NUnit's test output or MSTest's `TestContext`, then throw `CassetteMissException`. [Microsoft.Extensions.AI integration](extensions-ai.md)

The default directory is `__cassettes__` under the nearest test project. The fixture resolves the caller's source path first and searches from the assembly output if source paths are mapped or unavailable. If it cannot locate a project, the directory is relative to the assembly output. Each factory accepts a `directory` override for relocated builds and custom layouts.

The file name contains a filesystem-safe class and method prefix followed by the first 16 hexadecimal digits of SHA-256 over the UTF-8 JSON array of class name, method name and row arguments. Object keys are sorted ordinally. Argument order is significant. Floating-point NaN and infinities are written as the strings `"NaN"`, `"Infinity"` and `"-Infinity"`. A `DateTime` of kind `Local` is written as its wall-clock value followed by ` (local)`, for example `"2025-01-02T03:04:05 (local)"`, so the name does not depend on the machine's time zone. Other `DateTime` and `DateTimeOffset` values keep the System.Text.Json ISO 8601 form. Test rows with identical serialized identities share a name. Arguments need a stable JSON representation. Hashing keeps the argument text out of filenames, but guesses of predictable arguments can be tested against the hash.

The integration packages depend on their test frameworks for test identity and output APIs. The NUnit and MSTest test projects use their official adapters to run under Microsoft.Testing.Platform with the same `dotnet test` invocation as xUnit. [xUnit v3 test context](https://xunit.net/docs/getting-started/v3/whats-new), [NUnit test context](https://docs.nunit.org/articles/nunit/writing-tests/TestContext.html), [MSTest test context](https://learn.microsoft.com/dotnet/core/testing/unit-testing-mstest-writing-tests-testcontext)
