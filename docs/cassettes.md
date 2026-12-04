# Cassettes

A session is one `RepriseHandler` instance. Keep separate cassette files for separate recording sessions.

| Mode | Session behavior |
| --- | --- |
| `Replay` | Serve an exchange or throw `CassetteMissException` without reaching the inner handler. |
| `Record` | Send all requests. The first completed recording replaces the older cassette, and later recordings add to this session. |
| `Auto` | Replay eligible exchanges from the cassette opened at startup. Send misses and save their recordings before the next expected exchange. With `AnyOrder`, append new recordings. With `CI=true`, throw on misses by default. Set `FailOnCi` to false to opt into live requests on CI. |
| `Passthrough` | Send all requests without reading or writing the cassette. |

`REPRISE_MODE` overrides the configured mode for a new handler. Mode names and the value of `CI=true` are case insensitive.

## Matching

The default matcher checks the HTTP method, normalized request URL and body. Query pairs can be reordered, including repeated pairs. Their multiplicity matters. Default ports and fragments are omitted. Percent-encoded unreserved characters compare equal to their literal forms. Reserved characters retain their distinct meanings.

For `application/json` and media types ending in `+json`, object order and formatting are ignored and array order matters. `IgnoredJsonProperties` supplies case-sensitive names of top-level properties to omit from comparison. Invalid JSON and other bodies are compared as bytes. You can supply an `IRequestMatcher` through `RepriseOptions.RequestMatcher`.

Each exchange is consumed once. By default the next recorded exchange is eligible. Set `AnyOrder` to search all unconsumed exchanges and take the earliest match. A miss diffs the closest eligible exchange, prioritizing URL, method, then body.

## Format and recording lifecycle

The [version 1 schema](../schema/cassette.schema.json) describes the UTF-8, LF-terminated JSON file. Requests and responses keep HTTP headers separately from content headers. Responses also keep status, HTTP version and trailers.

The body kind identifies its representation. JSON is stored as a parsed value, so replay may use different JSON whitespace and escaping. Text uses its declared character encoding, or UTF-8 when unspecified. Encoded bodies and data that cannot be parsed or represented as text use base64. SSE stores frames with parsed event metadata, including the effective event type and ID and the last retry update in the frame. Each frame retains its wire representation, including comments and incomplete tails. NDJSON stores one entry per physical line, including blank lines. Both stream formats replay from the saved wire fields in order. Make wire-field edits if you need different replay bytes.

Recorded responses pass data to the live caller as it reads. Read to EOF to save a response, including when using `ResponseHeadersRead`. HEAD, 204 and 304 responses are saved at headers. An interrupted or abandoned response is discarded. Completed recordings at the same insertion point are ordered by request start. Each save writes a temporary file beside the destination and replaces the destination in one rename. Multiple writers to the same path are unsupported. Windows can refuse to replace a cassette while an external reader holds it open. Replay serves the captured stream without timing or transport chunk boundaries.

## Known limitations

Headers, URLs and bodies are recorded as supplied. Cassette files and miss diagnostics can contain secrets or personal data. Use synthetic traffic only. Cassette recording buffers bodies in memory. An abrupt process termination can leave a temporary file behind. The repository has no automated proof for crash durability through system power loss or for filesystems that lack atomic rename.
