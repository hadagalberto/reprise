# Contributing to Reprise

## Setup

Use Git and the .NET 10 SDK on Linux, Windows or macOS. `global.json` sets the minimum SDK feature band and allows later .NET 10 feature bands. From the repository root, check the SDK with `dotnet --version` and restore dependencies with `dotnet restore`.

## Build and test

1. Run `dotnet build -c Release -warnaserror` for the solution build, type checks and analyzers.
2. Run `dotnet format --verify-no-changes --no-restore` to check formatting. Use `dotnet format --no-restore` to apply fixes and inspect the diff.
3. Run `dotnet test -c Release --no-build` to run the xUnit v3, NUnit and MSTest suites through Microsoft.Testing.Platform. Leave `REPRISE_MODE` unset so the tests can choose their own modes. The suites use synthetic data and in-process providers.

To run only the xUnit host, use `dotnet test --project tests/Reprise.Tests/Reprise.Tests.csproj -c Release --no-build`. CI runs each host with the coverage collector and checks merged line coverage of at least 90% for each shipped project. It also runs the Native AOT smoke executable on Linux. [CI workflow](.github/workflows/ci.yml)

You can build packages for local use with `dotnet pack -c Release --no-build` after the Release build. The packages go to `artifacts/packages`. Packages are published to NuGet only by the [release workflow](.github/workflows/release.yml) when the maintainer pushes a `v*` tag that matches `VersionPrefix` in `Directory.Build.props`; do not publish by hand. The package IDs use the `RepriseHttp` prefix, while assemblies and namespaces stay `Reprise*`.

## Project layout

| Path | Contents |
| --- | --- |
| `src/Reprise/` | HTTP handler, cassette format, matching, redaction and stream replay |
| `src/Reprise.Extensions.AI/` | Typed chat and embedding integration |
| `src/Reprise.Xunit/`, `src/Reprise.NUnit/`, `src/Reprise.MSTest/` | Per-test cassette fixtures |
| `src/Reprise.Cli/` | `reprise` .NET tool (`RepriseHttp.Cli` package) |
| `tests/` | Test hosts, synthetic provider fixtures, atomic-write probe and Native AOT smoke app |
| `schema/`, `docs/`, `eng/` | Cassette schema, user documentation and coverage checks |

Write regression tests first and derive expected values independently of Reprise. If an example changes, update the test that runs it. Record deliberate design changes and their rationale in `SPEC.md` and add user-facing changes under `Unreleased` in the changelog. [Repository instructions](AGENTS.md), [Specification](SPEC.md), [Changelog](CHANGELOG.md)
