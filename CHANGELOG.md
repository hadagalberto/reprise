# Changelog

## [Unreleased]

## [1.0.0] — 2026-12-18

First NuGet release. The packages are `RepriseHttp`, `RepriseHttp.Xunit`, `RepriseHttp.NUnit`, `RepriseHttp.MSTest`, `RepriseHttp.Extensions.AI` and the `RepriseHttp.Cli` tool (command `reprise`, `dotnet tool install --global RepriseHttp.Cli`).

### Release

- Package IDs use the `RepriseHttp` prefix because the `Reprise` ID on nuget.org belongs to another, unrelated project. Assembly names and namespaces stay `Reprise*`, so code keeps `using Reprise;`.
- Added the `release.yml` workflow. On a `v*` tag that matches `VersionPrefix` and a dated changelog section, it builds, tests, packs and checks that exactly the six `RepriseHttp` packages exist, then pushes them with NuGet Trusted Publishing (GitHub OIDC, no stored API key) from the `nuget` environment. A 409 from nuget.org only passes if that version can be downloaded, so a reserved or foreign ID is not reported as "already exists".
- Set the package version, authors and repository metadata. README, docs, SPEC, CONTRIBUTING, SECURITY and AGENTS now describe NuGet installation and the release workflow instead of the earlier "not published" rule.

### Changes

- Added a contributor guide and verified README examples, CLI commands and configuration documentation against the implementation.
- Made CLI processing errors identify the failing input or option without echoing parser data. Usage-report overflow now fails before printing a partial report.
- Improved replay errors for unsupported cassette versions and invalid `REPRISE_MODE` settings. Cancellation during cassette writing now preserves the previous file before replacement.
- Added regression coverage for the CLI executable, redaction options, legacy compressed requests, CI recording opt-in and cancelled writes.

- Honor cancellation before replay consumes an exchange or HTTP recording saves a response.
- Reject invalid Unicode in cassette and CLI JSON input, normalize prohibited HTTP header characters on capture, and emit a single Content-Length during timed replay.
- Escape terminal controls in diagnostics and CLI output, sanitize encoded SSE IDs and event names, and bound cassette growth from inherited IDs.

- Fixed replay miss diagnostics for long bodies: the miss now names the first differing JSON path or byte offset with surrounding text instead of two identical truncated previews.
- Fixed compressed bodies: `gzip`, `deflate` and `br` content are decoded before redaction and matching instead of being omitted or compared as compressed bytes. Corrupt `br` bodies are treated as undecodable instead of failing the recording.
- Enforced the 90% line coverage gate for every shipped library across the xUnit, NUnit and MSTest hosts.
- Fixed test fixture names that depended on the machine's time zone for local `DateTime` rows, and named rows that contain NaN or infinities.
- Added deterministic tests for parallel recording, concurrent replay and process termination during an atomic write.
- Added Linux Native AOT record/replay smoke coverage and a manual pack dry run that retains packages as workflow artifacts.
- Established public API baselines for all five libraries and documented request matching, cassette durability and redaction limitations.
- Fixed response recording after transport or write failures and added header-only recording for HTTP 205 responses.
- Added validation for malformed HTTP metadata and stream entries in cassettes.
- Added Microsoft.Extensions.AI chat and embedding recording and replay, including streamed updates and token usage.
- Added per-test cassette fixtures for xUnit v3, NUnit and MSTest with data-row naming and replay diagnostics.
- Added the local `reprise` tool for listing, showing, auditing, pruning, reporting usage and validating cassette versions.
