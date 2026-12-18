# Microsoft.Extensions.AI

Add the `RepriseHttp.Extensions.AI` package (`dotnet add package RepriseHttp.Extensions.AI`) and import the `Reprise.Extensions.AI` namespace. The package ID uses the `RepriseHttp` prefix because the `Reprise` ID on nuget.org belongs to another project. Call `UseReprise` on your `ChatClientBuilder` or `EmbeddingGeneratorBuilder<TInput, TEmbedding>` before calling `Build`. Supply a cassette path and, optionally, `RepriseOptions`. You can also pass a [test fixture](test-frameworks.md) and options to report misses to test output. Keep one recording client or generator per cassette path.

The chat request includes ordered `messages`, `options` and portable `tools` declarations. The embedding request includes ordered `values` and `options`. The recorder keeps the chat response, each streamed update, or the embedding batch with its usage and additional properties. A typed stream is committed when enumeration completes. Disposing the enumerator early leaves any previously completed recording in place. `RecordTiming` captures the interval between yielded updates. `ReplayTiming` and `TimeProvider` control replay pauses. [Cassette modes and timing](cassettes.md)

Matching uses the same JSON comparison, sequence rules, custom matcher and redaction as HTTP recording. The operations have distinct request URLs under `reprise-ai://local/`. Provider profile exclusions apply to their equivalent fields in `options.additionalProperties`. For example, the OpenAI chat profile ignores its `user` entry when comparing requests. Set `options.modelId` explicitly when a test needs model choice to participate in matching. [Provider profiles](providers.md)

Body JSONPath rules address the serialized request or response. For a stream, paths are evaluated against each update. Regex rules apply to serialized content and supported encoded values. Transport headers of portable MCP tool declarations and credential parameters in their server URLs use the same credential rules as the HTTP handler. The live client receives the original values. [Redaction rules and known limitations](redaction.md)

## Known limitations

The integration uses the portable Microsoft.Extensions.AI JSON contract. Raw provider objects and delegate factories are outside that contract. Custom content, arbitrary embedding input types, and provider extensions must be compatible with the standard Microsoft.Extensions.AI serializer to round-trip. For custom or experimental tools, matching uses their public name, description, type and additional properties. Implementation-specific settings and embedded tool state can require a custom matcher or a cassette at the HTTP boundary. Body rules that replace a required typed field with an incompatible value can make replay fail. Redaction does not reconstruct data split across independent updates.

The direct dependency on `Microsoft.Extensions.AI` supplies the chat and embedding builders and shares the version used by the OpenAI interop tests.
