# Cassettes

A session is one `RepriseHandler` instance or one client built with `UseReprise`. Keep separate cassette files for separate recording sessions. [Microsoft.Extensions.AI integration](extensions-ai.md)

| Mode | Session behavior |
| --- | --- |
| `Replay` | Serve an exchange or throw `CassetteMissException` without reaching the inner handler. |
| `Record` | Send all requests. The first completed recording replaces the older cassette, and later recordings add to this session. |
| `Auto` | Replay eligible exchanges from the cassette opened at startup. Send misses and save their recordings before the next expected exchange. With `AnyOrder`, append new recordings. With `CI=true`, throw on misses by default. Set `FailOnCi` to false to opt into live requests on CI. |
| `Passthrough` | Send all requests without reading or writing the cassette. |

`Auto` is the default mode. `REPRISE_MODE` overrides the configured mode for a new HTTP handler or typed AI session. It accepts `Auto`, `Record`, `Replay` and `Passthrough`, case insensitively and with surrounding whitespace ignored. An empty value leaves the configured mode in effect. `CI=true` is case insensitive and affects only Auto misses. A missing cassette starts an empty session, so Replay reports a miss and Auto follows its usual miss policy. An invalid or unsupported cassette fails when a Replay or Auto session opens it.

## Matching

Reprise compares the method, URL and request body. Ordered replay checks the next exchange. Set `AnyOrder` to search all unconsumed exchanges. [Request matching](matching.md)

## Format and recording lifecycle

The cassette is a UTF-8 JSON file with LF line endings and a final newline. Its `formatVersion` field identifies the format. The `exchanges` array contains request and response pairs in replay order. Requests and responses keep HTTP headers separately from content headers. Responses also keep status, HTTP version and trailers. [Version 1 schema](../schema/cassette.schema.json)

The body kind identifies its representation. JSON is stored as a parsed value and replays as a compact value so line-oriented clients can consume it. Text uses its declared character encoding, or UTF-8 when unspecified. Bodies with the `gzip`, `x-gzip`, `deflate` or `br` content codings are decoded before redaction and stored without their `Content-Encoding` and `Content-Length` headers, so they replay identity-coded. [RFC 9110 content codings](https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4.1) Bodies with other or malformed content codings and data that cannot be parsed or represented as text use base64 when allowed by the redaction rules. SSE stores frames with parsed event metadata, including the effective event type and ID and the last retry update in the frame. Each frame retains its wire representation, including comments and incomplete tails. NDJSON stores one entry per physical line, including blank lines. Both stream formats replay from the saved wire fields in order. Make wire-field edits if you need different replay bytes.

Recorded responses pass data to the live caller as it reads. Read to EOF to save a response, including when using `ResponseHeadersRead`. HEAD, 1xx, 204, 205, 304 and successful CONNECT responses are saved at headers. CONNECT and protocol switching record the HTTP handshake only. For OpenAI Chat Completions, the OpenAI, Azure OpenAI and OpenAI-compatible profiles can also save on disposal when the last captured frame is the complete `[DONE]` event and no read has failed. This supports SDKs that finish at that event. HTTP trailers available only after EOF may be absent in such a recording. Other interrupted or abandoned responses are discarded. [OpenAI Chat Completions](https://platform.openai.com/docs/api-reference/chat/create), [RFC 9110](https://www.rfc-editor.org/rfc/rfc9110.html)

Recording replaces CR, LF and NUL in captured header values with spaces. The v1 reader rejects stored header values containing those characters. SSE uses base64 for the entire body if inherited event IDs would make its parsed metadata exceed the size budget. Replay still returns the saved wire bytes. [RFC 9110 field values](https://www.rfc-editor.org/rfc/rfc9110.html#section-5.5)

Completed recordings at the same insertion point are ordered by request start. Each save writes and flushes a temporary file beside the destination, then replaces the destination in one rename. Cancellation observed before replacement leaves the previous cassette intact and removes the temporary file. Tests also terminate a writer during a partial write and verify that the previous cassette is intact or the destination is absent. Use one writer per path. Windows can refuse to replace a cassette while an external reader holds it open.

## Stream timing

Set `RecordTiming` to `true` when recording SSE or NDJSON. The response's optional `chunks` array stores the byte length and elapsed .NET ticks between successive successful reads. The first delay is zero. Timing reflects reads observed by the handler. Network packets, time to first byte and time after the last byte are outside this measurement.

`ReplayTiming.None` is the default. Choose `ReplayTiming.Recorded` or `ReplayTiming.Scaled(factor)` to apply the stored delays. A factor of `0.5` halves each delay, subject to .NET timer resolution. Each pause starts when the consumer asks for the next chunk. Override `RepriseOptions.TimeProvider` with a virtual clock to advance the timers in a test. Streams without timing replay immediately, including older v1 files and recordings whose wire bytes changed during redaction or content decoding. Older readers of v1 that reject unknown properties require a cassette without the optional `chunks` field.

## Known limitations

Cassette recording buffers bodies in memory. Content decoding is limited to eight layers and 64 MiB of output per layer. Exceeding either limit uses the same fallback as an unsupported coding. An abrupt process termination can leave a temporary file behind. The repository has no automated proof for crash durability through system power loss or for filesystems that lack atomic rename. See [redaction limitations](redaction.md#known-limitations) before recording traffic.
