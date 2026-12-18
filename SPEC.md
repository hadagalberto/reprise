# Reprise — record and replay LLM API traffic in .NET tests

## Purpose

Tests for code that calls LLM APIs are slow, flaky, cost money and need secrets in CI. `Reprise` records real HTTP exchanges with LLM providers once into human-readable "cassettes", then replays them deterministically, including streamed (SSE / NDJSON) responses, so tests run offline, free and fast. It works below every SDK (it is an `HttpMessageHandler`) and also offers first-class helpers for `Microsoft.Extensions.AI` (`IChatClient`, `IEmbeddingGenerator`).

Libraries: `Reprise` (core), `Reprise.Extensions.AI`, `Reprise.Xunit` (xunit v3), `Reprise.NUnit`, `Reprise.MSTest`. Plus a `reprise` CLI (dotnet tool) for inspecting and editing cassettes. On NuGet the packages use the `RepriseHttp` ID prefix (`RepriseHttp`, `RepriseHttp.Extensions.AI`, `RepriseHttp.Xunit`, `RepriseHttp.NUnit`, `RepriseHttp.MSTest`, `RepriseHttp.Cli`) because the `Reprise` ID on nuget.org belongs to another project; assembly names and namespaces stay `Reprise*`.

## Core

- `RepriseHandler : DelegatingHandler`, configured with a cassette path and a mode:
  - `Record` — always call the network, overwrite the cassette;
  - `Replay` — never call the network; an unmatched request throws `CassetteMissException` with a readable diff against the closest recorded request;
  - `Auto` (default) — replay when the cassette has a match, else record (configurable to fail on CI when `CI=true`);
  - `Passthrough`.
  Mode overridable by environment variable `REPRISE_MODE`.
- Cassette format: one JSON file per test (stable key order, pretty printed, LF, UTF-8), versioned with a `formatVersion` and a JSON Schema in the repo. Bodies stored as parsed JSON when the content type is JSON, text otherwise, base64 for binary. Streaming responses are stored as the list of events (SSE: `event`, `data`, `id`, `retry` fields exactly as parsed per the WHATWG HTML Living Standard "Server-sent events" section; NDJSON: one entry per line), with optional inter-chunk timing.
- Replay of streams reproduces the exact byte stream the provider sent (round-trip property test: parse → serialise yields identical bytes for valid SSE inputs, including CRLF/LF/CR line endings, comments, multi-line `data`, BOM).
- Optional timing replay: `none` (default, as fast as possible), `recorded`, or `scaled(x)`, used to test UI/streaming code paths; uses an injectable `TimeProvider` so tests of this feature need no wall-clock waits.
- Request matching: method + URL (normalised: query parameter order, default ports) + body. Body matching is JSON-aware and ignores configurable volatile fields. Built-in provider profiles know the volatile fields of each API (e.g. `user`, `metadata`, `stream_options`, idempotency headers, request ids). Custom matchers via a `IRequestMatcher` interface. Multiple identical requests replay in recorded order (sequence-aware matching), with an option for "any order".
- Redaction before anything is written covers credential headers, organization and project headers, cookies, credential fields in query strings and URL-encoded forms, and user-supplied regex and JSONPath rules over bodies. Redaction happens before the cassette touches disk. Adversarial tests cover original and encoded secrets in cassette bytes, including base64 bodies, forms and multiline SSE data. The supported representations and known limitations are documented. [Redaction](docs/redaction.md)
- Thread-safe; concurrent tests with separate cassettes; a cassette file is written atomically (write temp + rename) so a crashed test run never leaves a half-written cassette.

## Milestone 1 decisions

The initial HTTP core records synthetic traffic. Milestone 2 adds redaction, provider profiles, timing and SDK interop. Framework integrations, CLI commands and Native AOT smoke coverage remain part of the project design for later milestones.

Cassette v1 stores wire text beside parsed SSE and NDJSON data, with base64 for SSE frames containing malformed UTF-8. Parsed stream fields alone cannot represent distinctions such as comments, BOMs and delimiter choices. Replay uses the wire fields. NDJSON blank lines are retained and malformed NDJSON is recorded as opaque bytes. JSON payloads preserve their values and may be reformatted.

Record and Auto save responses after EOF or after headers when HTTP defines no body. Abandoned response bodies cannot replace complete recordings. The handler serializes writes and preserves the start order of completed requests at the same insertion point. Use one recording handler per cassette path. Replay consumes the next exchange by default. Any-order replay consumes the earliest matching exchange among the remaining entries. Auto replay uses the exchanges present at session startup so a fresh recording cannot satisfy its own subsequent repeat. Ordered Auto inserts new exchanges before the next expected exchange so the updated cassette can replay the new call sequence. Volatile JSON property names apply at the top level until provider profiles define finer rules.

CI uses xUnit v3's native Microsoft.Testing.Platform runner and pins `coverlet.MTP` for coverage collection through that runner's test-host lifecycle. The coverage configuration measures the whole Reprise module, including generated serializer code, and allows instrumentation from PDBs even when source paths are mapped by deterministic builds. Each job validates its Cobertura line counts against the 90% minimum and fails if the report is missing or empty. [Coverlet Microsoft.Testing.Platform integration](https://github.com/coverlet-coverage/coverlet/blob/master/Documentation/Coverlet.MTP.Integration.md)

Cassette format tests exercise both the generated optimized writer and stream serialization with a fresh serializer context. System.Text.Json can bypass the optimized writer for stream serialization after a large write, so recording tests alone leave coverage dependent on the order and size of cassette writes. [System.Text.Json source generation](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation)

## Milestone 2 decisions

Redaction runs on copies before matching, diagnostics and persistence so the live SDK traffic remains valid and recordings with different credential values still match. Auto also sanitizes exchanges carried forward from an older cassette. Redaction evaluates JSONPath against structured content and regexes against decoded values, then derives parsed stream metadata from the sanitized wire. If an active rule cannot safely interpret a structured body, the body is omitted to avoid an opaque fallback containing the original bytes.

The provider profile is explicit so the same SDK can connect to an official or compatible endpoint and the caller can choose the request comparison contract. The default matcher already excludes request headers. Profile-specific body exclusions are scoped to the matching operation. Stream formats follow the response media type.

Cassette v1 accepts optional `chunks` on responses. Each entry stores a byte length and delay in .NET ticks since the previous successful read. This keeps existing cassettes readable and avoids tying delays to the transport's network packet boundaries. Redacted wire bodies omit timing when their bytes change because the original offsets no longer describe the stored body. Replay delays use `TimeProvider` and start when a caller asks for the next chunk.

OpenAI Chat Completions with an OpenAI, Azure OpenAI or OpenAI-compatible profile also commit on disposal if the last captured frame is the documented complete `[DONE]` event. The official OpenAI SDK can consume that terminal frame without reading HTTP EOF. JSON replay emits compact JSON because OllamaSharp reads even non-streaming responses one line at a time. [OpenAI Chat Completions](https://platform.openai.com/docs/api-reference/chat/create), [OllamaSharp](https://github.com/awaescher/OllamaSharp)

## Providers (profiles)

OpenAI (Chat Completions, Responses API and Embeddings), Azure OpenAI, Anthropic Messages, Google Gemini (generateContent and streamGenerateContent), Ollama (/api/chat and /api/generate), and OpenAI-compatible servers. Realtime is outside the HTTP cassette scope. Each profile cites its official API references for streaming and volatile fields. [Provider profiles](docs/providers.md)

Interop tests use the real official SDKs (`OpenAI`, `Anthropic`, `Google.GenAI`, `OllamaSharp`, `Microsoft.Extensions.AI.OpenAI`) pointed at an in-process fake provider (Kestrel on 127.0.0.1, random port) that serves hand-written fixtures derived from the providers' documentation. Record against the fake, then replay with the network handler removed and assert the SDK produces identical results (text, tool calls, usage, finish reasons) in both runs. No real network, no real keys anywhere in tests.

## Microsoft.Extensions.AI helpers

- `ChatClientBuilder.UseReprise(...)` and `EmbeddingGeneratorBuilder<TInput, TEmbedding>.UseReprise(...)` record and replay Microsoft.Extensions.AI calls with the shared cassette matching and redaction rules.
- Usage accounting: aggregate token usage per cassette, `reprise stats` CLI prints totals and an estimated cost from a user-provided price table file (no built-in prices: they change; say so).

## Test framework integration

- xunit v3: `Cassette.ForCurrentTest` fixture that names the cassette after the test (class + method + theory data hash), `ITestOutputHelper` diagnostics on misses.
- NUnit and MSTest equivalents.
- Cassette directory configurable, defaults to `<test project>/__cassettes__`.

## CLI (`reprise`)

`reprise ls <dir>`, `reprise show <cassette>` (renders streamed responses as assembled text), `reprise redact --check <dir>` (fails if any configured secret pattern is found), `reprise prune <dir> --unused-since <run-log>`, `reprise stats <dir> --prices prices.json`, `reprise migrate` for future format versions. System.CommandLine. Exit codes documented.

## Milestone 3 decisions

Typed AI exchanges reuse cassette v1 with synthetic `reprise-ai://local/` request URLs. This lets the core session and CLI read them alongside HTTP exchanges without changing the schema. Chat responses and embedding batches use JSON, and each chat update occupies one NDJSON line. Requests include portable tool declarations because the Microsoft.Extensions.AI options serializer omits tools. Profile exclusions apply to provider fields inside `options.additionalProperties`. The original typed responses go to live callers and the sanitized copies feed replay. [Microsoft.Extensions.AI integration](docs/extensions-ai.md)

Each framework exposes a fixture factory that reads class, method and arguments directly from the active test context. This keeps row names independent of runner display names and sends diagnostics to the test that owns the session. The default directory is discovered from the test source path or build output, with an explicit override for relocated test assemblies. [Test framework fixtures](docs/test-frameworks.md)

Prune takes a caller-supplied completed-run manifest with the run start and the relative paths used. The start protects cassettes written during or after the run. The CLI validates candidates before deleting and keeps the manifest available for review. V1 is the first supported version, so migrate validates v1 without rewriting it and rejects unknown versions. CI runs all three native test hosts with the coverage collector. [CLI commands](docs/cli.md)

## Milestone 4 decisions

Atomic replacement uses a writer callback internally so a test child process can stop inside the same write operation used by production. The child flushes an incomplete document and is terminated before rename. Tests cover both an existing destination and a first write. Abrupt process termination can leave a temporary file. Filesystem power-loss durability is outside this guarantee. Parallel tests cover isolation across paths, completion in a different order from request start, and exactly-once replay consumption in a shared session.

Responses with status 205 are recorded at headers because HTTP defines no content for that status. An unsuccessful body read or save ends the recording attempt, including when an OpenAI terminal frame was already seen, so disposal cannot commit an exchange whose read or write failed. The v1 reader validates HTTP method tokens, version syntax and structured stream entries so malformed manually edited recordings fail at load time. The cassette version remains 1. [RFC 9110](https://www.rfc-editor.org/rfc/rfc9110.html)

CI enforces the 90% line coverage gate on all three operating systems. The Linux Native AOT job compiles and runs a separate public API consumer with reflection-based JSON disabled. It checks redaction, cassette persistence, matching and exact SSE replay bytes against a synthetic provider. The initial API surface is baselined for all five libraries. The separate pack workflow is manual and only has a dry-run path, which retains packages as workflow artifacts. The release workflow publishes to NuGet on a `v*` tag.

## Quality bar

- net10.0, nullable, warnings as errors, analyzers, PublicApiAnalyzers, SourceLink, deterministic; trimming/AOT-compatible core (`IsAotCompatible=true`, no reflection-based JSON: System.Text.Json source generation) proven by an AOT publish smoke test in CI on Linux.
- Tests: xunit v3, FsCheck property tests (SSE round-trip, matcher normalisation, redaction never leaks), adversarial tests for every security claim, interop tests with the official SDKs, coverage ≥ 90 % lines (coverlet, enforced in CI).
- CI (GitHub Actions): ubuntu, windows, macos; build, format check, tests, coverage gate, pack (artifacts only, never pushed from CI), AOT smoke.
- Docs: README (en) + README.pt-BR.md, docs/ for cassette format, matching, redaction (with limitations), providers, test frameworks, CLI, CHANGELOG. Every README code sample compiled and run by a test.
- Published to NuGet only by `.github/workflows/release.yml` on a `v*` tag that matches `VersionPrefix`, with NuGet Trusted Publishing (GitHub OIDC, no stored API key) from the `nuget` environment (owner decision, 2026-12; this replaces the original "nothing published to NuGet" rule).

## Review 2026-12 decisions

The coverage gate covers every shipped library, not only the core. Each test host (xUnit, NUnit, MSTest) collects Cobertura data for all `Reprise*` libraries. `eng/assert-coverage.ps1` merges line hits across hosts and requires at least 90% for every project under `src/`. A missing report, a missing library or a library with no measured lines fails the job. The core figure still includes generated serializer code, which has lower coverage than the hand-written code. [Review findings](docs/REVIEW-2026-12.md)

Test fixture names are portable across machines. A local `DateTime` row is hashed as wall-clock text, and NaN and infinities are hashed as JSON strings. Other values keep their System.Text.Json form, so existing names for those rows are unchanged.

Bodies with the `gzip`, `x-gzip`, `deflate` or `br` content codings are decoded before redaction and matching. Before this decision, a compressed response with any body rule was omitted, so replay returned an empty body, and a compressed request could only match byte for byte. The cassette stores the decoded body without `Content-Encoding` and `Content-Length`, and replay returns it identity-coded, which every HTTP client can read. Older cassettes that stored encoded bytes keep them unless a rule changes the decoded content. Unsupported or malformed codings still fail closed. [RFC 9110 §8.4.1](https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4.1)

## Independent audit decisions

Decoding processes up to eight non-identity content-coding layers and up to 64 MiB of output per layer. A small encoded payload could otherwise expand until the test process runs out of memory, and repeated layers amplify decoding work. An over-budget or incomplete layer follows the existing opaque-body fallback. The live HTTP content is unaffected. Header-only responses preserve metadata about the selected representation, and a protocol switch or successful CONNECT records the HTTP handshake only. [RFC 9110 message content](https://www.rfc-editor.org/rfc/rfc9110.html#section-6.4.1)

The v1 reader rejects duplicate metadata properties and ambiguous HTTP header maps. This prevents validation and redaction checks from silently discarding parts of an edited cassette. Provider JSON values can still contain duplicate members. Incomplete Unicode escapes that cannot be decoded as Unicode scalar values are treated as opaque wire data unless active redaction rules require omission. Miss diagnostics use the matcher's filtered JSON view and limit displayed path length. [RFC 8259](https://www.rfc-editor.org/rfc/rfc8259.html)

CI runs on push, pull request and manual dispatch, with NuGet caches separated by matrix platform and Native AOT runtime. The [independent audit](docs/AUDIT-CODEX-2026-12.md) records the requirement review, regression tests and remaining limitations.

## Correctness and security pass decisions

Cancellation observed before replay selection or recording commit leaves the exchange available or the previous cassette intact. Timed replay emits one Content-Length for the replayed bytes. Recording replaces CR, LF and NUL in captured header values with spaces, and the reader rejects stored values containing those characters. The recorder applies RFC 9110 to the captured copy so live transports still see the original content. [RFC 9110 field values](https://www.rfc-editor.org/rfc/rfc9110.html#section-5.5)

Body redaction checks standalone base64 and base64url in SSE IDs and event names before deriving metadata. An event ID can be carried into every subsequent frame, so the recorder uses the existing v1 base64 representation if the sum of stored ID lengths in UTF-16 code units exceeds four times the wire byte count plus 65,536. This bounds the extra cassette data from inherited IDs while preserving the sanitized wire bytes. [WHATWG event-stream interpretation](https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation)

CLI output and replay miss diagnostics escape terminal controls and explicit direction controls in displayed data. This keeps display control sequences and report delimiters inside their fields. Text shown as a response body keeps tabs and line breaks. [ECMA-48](https://ecma-international.org/publications-and-standards/standards/ecma-48/), [Unicode bidirectional algorithm](https://www.unicode.org/reports/tr9/)

## Robustness and documentation decisions

CLI processing errors identify the input kind and escaped path or the invalid rule option. Raw parser errors can contain cassette payloads or rule text, so the CLI uses messages written for each expected failure. Exit codes retain their documented meanings. `stats` completes all arithmetic before writing the report so overflow cannot leave a table that appears complete. Replay and Auto report unsupported cassette versions with the supported version, and mode validation names the accepted `REPRISE_MODE` values without displaying the environment value. [CLI commands](docs/cli.md)

The atomic writer checks cancellation after flushing and before replacement. Serialization and flushing can take time after a recording passes the session's cancellation check. The final check preserves the previous cassette when cancellation is observed before the rename. [Cassette recording lifecycle](docs/cassettes.md#format-and-recording-lifecycle)
