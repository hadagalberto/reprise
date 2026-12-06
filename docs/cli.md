# reprise CLI

`Reprise.Cli` packages a local .NET tool with command name `reprise`. The repository packs it under `artifacts/packages`. The executable project can also be run from source with the .NET SDK. System.CommandLine handles arguments and help.

| Command | Behavior |
| --- | --- |
| `reprise ls <dir>` | Lists relative JSON cassette paths recursively in ordinal order. |
| `reprise show <cassette>` | Shows each request and response. For SSE and NDJSON, it assembles recognized text deltas in wire order and displays the event data when there are no recognized text deltas. |
| `reprise redact --check <dir>` | Checks the cassette data against the built-in credential rules. Repeat `--pattern`, `--json-path`, `--header` or `--query-key` to add the corresponding recording rules. Matches or bodies that the configured rules would omit cause the check to fail. |
| `reprise prune <dir> --unused-since <run-log>` | Removes validated cassettes last written before the completed run started and absent from its used paths. Prints each removed path. |
| `reprise stats <dir> --prices <prices.json>` | Sums recorded input, output and total token counts per cassette and across the directory, and estimates cost per model. |
| `reprise migrate <cassette>` | Validates a cassette and reports its current version. V1 is the only version with a defined format. |

Directory commands expect a dedicated cassette directory. Keep other JSON files elsewhere. `stats` and `prune` exclude their explicitly supplied price table and manifest, respectively.

Output escapes terminal control characters and Unicode direction controls in stored data. Tables keep each displayed field on one line. Response bodies displayed by `show` preserve tabs and line breaks, and whole-body base64 recordings display as base64.

## Price table

Use model IDs as keys. Both rates are amounts per million tokens in the same currency.

```json
{"example":{"inputPerMillion":12.50,"outputPerMillion":25}}
```

Supply your own current rates. Reprise ships no prices. The estimate multiplies counted input and output by the corresponding rates. It includes only exchanges with recognized usage and priced model IDs. It excludes provider-specific adjustments such as cache discounts and modality pricing. A partial result identifies missing usage or prices. The total column uses provider totals where available. For typed streams, usage items accumulate in the same order as chat updates. HTTP usage is recognized for OpenAI Chat Completions, Responses and Embeddings, Anthropic Messages, Gemini generation and native Ollama. Custom response shapes can have unreported usage.

## Completed-run manifest

Supply the UTC timestamp from the start of a successful, complete test run and list every cassette path that run used. Generate the manifest from your test harness or inventory of cassette paths. Use paths relative to the cassette directory with forward slashes.

```json
{"startedAtUtc":"2021-01-01T00:00:00Z","used":["kept.json"]}
```

Run prune against an idle cassette directory. It treats the manifest as authoritative and cannot track concurrent changes or tell whether the suite used a cassette omitted from the manifest. Use the exact casing from `reprise ls` on filesystems where names can differ by case.

## Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Command succeeded, help was displayed or the redaction check passed. |
| 1 | A file, cassette, rule or configuration could not be processed. |
| 2 | Invalid command-line usage. |
| 3 | The redaction check found content that would be removed or rewritten by the supplied rules. |

`redact --check` reports candidate paths. Its coverage depends on the same supported representations and configured rules as recording. Invalid cassette metadata, including duplicate properties, produces a processing error. `show` displays stored content, which can include secrets in manually edited or older cassettes. [Redaction and known limitations](redaction.md)
