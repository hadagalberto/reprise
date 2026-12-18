# Security policy

## Supported versions

Security fixes go to the `main` branch and ship in the next NuGet release of the `RepriseHttp` packages.

## What to report

Cassettes are files that people commit to their repositories, so the most important class of bug is one that writes a secret to disk when the documentation says it should not. Please report, for example:

- a credential header, query key or form field from the built-in list in [docs/redaction.md](docs/redaction.md) that appears in a saved cassette, its temporary file or a miss diagnostic;
- a configured redaction rule (header name, query key, JSONPath or regex) that leaves a matching value in a saved cassette;
- a crafted cassette that makes `RepriseHandler`, the test framework fixtures or the `reprise` tool read or write files outside the paths they were given, or run code.

The [known limitations](docs/redaction.md#known-limitations) section lists cases that Reprise does not protect against, such as secrets in URL path segments or in headers outside the list. Those are documented behaviour, not vulnerabilities, but proposals to narrow them are welcome as ordinary issues.

## How to report

Please do not put exploit details, real credentials or real cassettes in a public issue or pull request. Open a short issue that says you have a security report and asks for a private contact, without the details, and the maintainer will reply with a way to send them. Use synthetic data in any reproduction, as the rest of the project does.

Once a fix is merged to `main`, the report can be discussed in public.
