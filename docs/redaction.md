# Redaction

Reprise sanitizes a copy of each recorded request and response before writing the cassette or its temporary file. During recording the SDK still sends and receives the provider's original traffic. Replay returns the sanitized response. Use the same rules in record and replay so both requests are compared after redaction.

## Built-in rules

Reprise removes credential headers from request headers, response headers, content headers and trailers. Header names match case insensitively. The defaults cover `Authorization`, `Proxy-Authorization`, `x-api-key`, `api-key`, `x-goog-api-key`, `x-stainless-api-key`, `Cookie`, `Set-Cookie`, and OpenAI and Anthropic organization, project and workspace headers where applicable. [HTTP authentication](https://www.rfc-editor.org/rfc/rfc9110.html#name-http-authentication)

Request URLs omit user information and fragments. Query strings and URL-encoded forms replace values for `key`, `api_key`, `api-key`, `apikey`, `access_token`, `refresh_token`, `id_token`, `token`, `password`, `client_secret`, `sig` and `signature`. Names match case insensitively after decoding and every occurrence is masked. Query keys and their multiplicity still participate in matching. [URL-encoded form parsing](https://url.spec.whatwg.org/#concept-urlencoded-parser)

## Add rules for your data

```csharp
var options = new RepriseOptions
{
    Mode = RepriseMode.Record,
    Profile = ProviderProfile.OpenAI,
    Redaction = new RedactionOptions
    {
        HeaderNames = ["X-Test-Credential"],
        QueryKeys = ["session"],
        BodyJsonPaths = ["$.credentials.token"],
        BodyRegexPatterns = ["synthetic-identifier-[0-9]+"],
    },
};
```

Pass these options to `RepriseHandler`. JSONPath selects values in declared JSON documents and individual NDJSON records. It also selects from JSON objects and arrays in assembled SSE data and supported form or base64 values. Each selected value becomes the string `[REDACTED]`. Select an enclosing object if its member names also contain secrets. [RFC 9535](https://www.rfc-editor.org/rfc/rfc9535.html)

Body regexes use .NET regular expressions and replace the whole match with `[REDACTED]`. They run on text, decoded JSON strings and member names, form fields, SSE data and other SSE lines, and one layer of standalone base64 or base64url in a body or a text value. Reprise checks both LF-joined and concatenated SSE data lines. It rebuilds parsed stream metadata from the sanitized wire so both cassette representations reflect the substitutions. [Base64 and base64url](https://www.rfc-editor.org/rfc/rfc4648.html#section-4), [SSE parsing](https://html.spec.whatwg.org/multipage/server-sent-events.html#parsing-an-event-stream)

SSE ID and event name values are checked for standalone base64 and base64url before parsed metadata is derived. Later events that inherit an ID carry the sanitized value.

Bodies with the `gzip`, `x-gzip`, `deflate` or `br` content codings, alone or stacked, are decompressed before any rule runs and are stored decoded. With body rules active, Reprise omits a body if its content coding is unsupported or incomplete, expansion exceeds eight layers or 64 MiB per layer, or the body cannot be parsed or sanitized safely. When a frame's SSE data fails structured redaction or a match remains across concatenated data lines, Reprise replaces its data with the marker. A regex that crosses JSON syntax can make its output invalid, which causes the body to be omitted. Omitted request bodies may match other omitted bodies at the same URL. The recording of a redacted response can differ in content, length and timing from the live response.

## Known limitations

- Body rules are opt-in. Unknown credential names, secrets in path segments or other headers such as `Location`, HTTP reason phrases, and values outside configured body rules can remain in cassettes or miss diagnostics. Provider profiles change matching and have no effect on which JSON fields are persisted.
- Bodies are buffered. General binary formats, content codings other than `gzip`, `x-gzip`, `deflate` and `br`, compressed formats inside a body, multipart fields, nested encodings, and secrets split across separate SSE events or tool-call deltas have no general redaction guarantee. Test each representation that your provider emits.
- Opening an older cassette applies your rules to the in-memory copy. A successful Auto save also sanitizes carried-forward exchanges. Older files, backups, logs, SDK telemetry and the original live traffic can still hold the original data. Cassette parse errors and custom matcher diagnostics are outside miss-diff redaction.
