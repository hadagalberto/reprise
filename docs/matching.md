# Request matching

The default matcher compares the HTTP method, normalized URL and body after applying the configured redaction. Request headers are excluded. Use the same provider profile and redaction options when recording and replaying. [Provider profiles](providers.md), [Redaction](redaction.md)

## URL and body comparison

Query pairs can appear in any order. Keys, values and the number of occurrences participate in matching. Default ports and fragments are omitted. Percent-encoded unreserved characters compare equal to their literal forms, and encoded reserved characters keep their distinct meanings. [RFC 3986 normalization](https://www.rfc-editor.org/rfc/rfc3986.html#section-6)

For `application/json` and media types ending in `+json`, object order and formatting are ignored. Array order matters. `IgnoredJsonProperties` accepts case-sensitive names of top-level members to omit. Provider profiles can omit members at specific paths for documented endpoints. Other bodies, including invalid JSON, are compared as bytes after redaction. When redaction omits a body entirely, other omitted bodies can match at the same URL and method.

Set `RepriseOptions.RequestMatcher` to supply an `IRequestMatcher`. It receives a `RequestSnapshot` of each candidate and the actual request with the sanitized URL and body.

## Sequence and misses

Each exchange can be consumed once per session. Ordered replay checks the next exchange, even when a later exchange matches. With `AnyOrder`, replay takes the earliest matching exchange among those still available. Concurrent calls can arrive in a different order across runs. Use `AnyOrder` when requests can arrive in any sequence. With identical concurrent requests, each recorded result goes to whichever caller acquires the next eligible exchange.

On a miss, Reprise shows the closest eligible exchange and compares URL, method and body, in descending order of importance. Preview text is bounded, so the miss also locates the first body difference. For JSON bodies it gives the RFC 9535 normalized path of the first differing member, a member present on one side only, or a different array length, using the same view as matching, so ignored fields are never reported. Long strings and non-JSON bodies show the zero-based character or byte offset with a window of text around it. [RFC 9535 normalized paths](https://www.rfc-editor.org/rfc/rfc9535.html#section-2.7) A custom matcher may reject an exchange even if those three fields compare equal under the default matcher. [Cassette modes](cassettes.md)
