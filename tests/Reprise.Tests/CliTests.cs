using System.Diagnostics;
using System.Globalization;
using Reprise.Cli;
using Xunit;

namespace Reprise.Tests;

public sealed class CliTests
{
    // Independent v1 cassette fixture. The NDJSON lines each contain one literal JSON value.
    // https://github.com/ndjson/ndjson-spec/blob/master/README.md#31-serialization
    private const string StreamCassette = """
        {"formatVersion":1,"exchanges":[{"request":{"method":"POST","url":"https://ollama.example.test/api/chat","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{"Content-Type":["application/x-ndjson"]},"trailers":{},"body":{"kind":"ndjson","ndjson":[
          {"wire":"{\"message\":{\"content\":\"hello\"}}\n","json":{"message":{"content":"hello"}}},
          {"wire":"{\"message\":{\"content\":\" world\"},\"model\":\"example\",\"prompt_eval_count\":1000,\"eval_count\":2000}\n","json":{"message":{"content":" world"},"model":"example","prompt_eval_count":1000,"eval_count":2000}}
        ]}}}]}
        """;

    [Fact]
    public void AssemblesSseAndUsesLatestCumulativeUsage()
    {
        // Anthropic reports the initial message plus cumulative message_delta usage.
        // https://platform.claude.com/docs/en/build-with-claude/streaming
        using var cassette = new TestCassette();
        const string stream = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"POST","url":"https://example.test/v1/messages","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{"Content-Type":["text/event-stream"]},"trailers":{},"body":{"kind":"sse","sse":[
              {"wire":"data: {\"type\":\"message_start\",\"message\":{\"model\":\"test-claude\",\"usage\":{\"input_tokens\":11,\"output_tokens\":1}}}\n\n"},
              {"wire":"data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"hello\"}}\n\n"},
              {"wire":"data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\" again\"}}\n\n"},
              {"wire":"data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":7}}\n\n"}
            ]}}}]}
            """;
        string directory = Write(cassette, stream);
        var show = Run("show", cassette.Pathname);
        Assert.Equal(0, show.Code);
        Assert.Contains("hello again", show.Output, StringComparison.Ordinal);
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, "{}");
        var stats = Run("stats", directory, "--prices", prices);
        Assert.Equal(0, stats.Code);
        Assert.Contains("test-claude\t11\t7\t18", stats.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ListsCassettesAndShowsAssembledStream()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        var list = Run("ls", directory);
        Assert.Equal(0, list.Code);
        Assert.Equal("example.json\n", list.Output);
        var show = Run("show", cassette.Pathname);
        Assert.Equal(0, show.Code);
        Assert.Contains("POST https://ollama.example.test/api/chat", show.Output, StringComparison.Ordinal);
        Assert.Contains("hello world", show.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentedCommandsRunAgainstSyntheticInputs()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string prices = Path.Combine(directory, "prices.json");
        string manifest = Path.Combine(directory, "run.json");
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<dir>"] = directory,
            ["<cassette>"] = cassette.Pathname,
            ["<prices.json>"] = prices,
            ["<run-log>"] = manifest,
        };
        // The synthetic cassette is the only file listed and can be shown, checked and
        // validated. Its two deltas concatenate and its price estimate is 0.0625.
        // The published manifest predates the explicit fixture mtime, so prune keeps it.
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ls"] = "example.json\n",
            ["show"] = "hello world\n",
            ["redact"] = "",
            ["prune"] = "",
            ["stats"] = "Estimated cost: 0.0625\n",
            ["migrate"] = "Cassette already uses format version 1.\n",
        };
        File.SetLastWriteTimeUtc(cassette.Pathname, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        const string prefix = "| `reprise ";
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "cli.md"))
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)))
        {
            string[] args = line[prefix.Length..line.IndexOf('`', prefix.Length)].Split(' ');
            Assert.True(expected.Remove(args[0], out string? expectedOutput), $"Add an assertion for {args[0]}.");
            if (args[0] == "stats")
            {
                File.WriteAllText(prices, PublishedJsonExample(0));
            }
            if (args[0] == "prune")
            {
                File.WriteAllText(manifest, PublishedJsonExample(1));
            }
            var result = Run(args.Select(arg => inputs.GetValueOrDefault(arg, arg)).ToArray());
            Assert.Equal(0, result.Code);
            Assert.Empty(result.Error);
            Assert.NotNull(expectedOutput);
            if (expectedOutput.Length == 0)
            {
                Assert.Empty(result.Output);
            }
            else
            {
                Assert.EndsWith(expectedOutput, result.Output, StringComparison.Ordinal);
            }
            File.Delete(prices);
            File.Delete(manifest);
        }
        Assert.Empty(expected);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void StatsTotalsAndPricesUseSuppliedRates()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, PublishedJsonExample(0));
        var stats = Run("stats", directory, "--prices", prices);
        Assert.Equal(0, stats.Code);
        Assert.Contains("example\t1000\t2000\t3000", stats.Output, StringComparison.Ordinal);
        // 1000 × 12.50 / 1,000,000 + 2000 × 25 / 1,000,000 = 0.0625.
        Assert.Contains("Estimated cost: 0.0625", stats.Output, StringComparison.Ordinal);
        File.WriteAllText(prices, """{"other":{"inputPerMillion":1,"outputPerMillion":1}}""");
        Assert.Contains("unpriced", Run("stats", directory, "--prices", prices).Output, StringComparison.Ordinal);
        File.WriteAllText(prices, """{"example":{"inputPerMillion":-1,"outputPerMillion":1}}""");
        Assert.Equal(1, Run("stats", directory, "--prices", prices).Code);
    }

    [Fact]
    public void StatsReportsEachCassetteAndTheCombinedTotals()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "another.json"), StreamCassette);
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, PublishedJsonExample(0));
        var stats = Run("stats", directory, "--prices", prices);
        Assert.Equal(0, stats.Code);
        Assert.Contains("example.json\t1000\t2000\t3000", stats.Output, StringComparison.Ordinal);
        Assert.Contains("nested/another.json\t1000\t2000\t3000", stats.Output, StringComparison.Ordinal);
        Assert.Contains("Total\t2000\t4000\t6000", stats.Output, StringComparison.Ordinal);
        Assert.Contains("Estimated cost: 0.125", stats.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactCheckDetectsEncodedPatternsAndBuiltInHeadersWithoutEchoingThem()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        Assert.Equal(0, Run("redact", "--check", directory).Code);
        string secret = "synthetic-credential-" + "8675309";
        string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret));
        string body = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://example.test/","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{},"trailers":{},"body":{"kind":"base64","base64":"BASE64-VALUE"}}}]}
            """.Replace("BASE64-VALUE", encoded, StringComparison.Ordinal);
        File.WriteAllText(cassette.Pathname, body);
        var check = Run("redact", "--check", "--pattern", "unmatched-rule", "--pattern", "synthetic-credential-[0-9]+", directory);
        Assert.Equal(3, check.Code);
        Assert.Equal(3, Run("redact", "--check", "--pattern", "synthetic-credential-[0-9]+", "--pattern", "unmatched-rule", directory).Code);
        Assert.Contains("example.json", check.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, check.Error + check.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(encoded, check.Error + check.Output, StringComparison.Ordinal);
        Assert.Equal(body, File.ReadAllText(cassette.Pathname));

        File.WriteAllText(cassette.Pathname, body.Replace("\"headers\":{}", string.Concat("\"headers\":{\"Authorization\":[\"", secret, "\"]}"), StringComparison.Ordinal));
        Assert.Equal(3, Run("redact", "--check", directory).Code);
        Assert.Equal(2, Run("redact", directory).Code);
        Assert.Equal(1, Run("redact", "--check", "--pattern", "[", directory).Code);
    }

    [Theory]
    [InlineData("--json-path", "$.value", "$.other")]
    [InlineData("--header", "X-Synthetic", "X-Other")]
    [InlineData("--query-key", "session", "other")]
    public void RedactAppliesAdditionalRulesWithoutRewritingTheFile(string option, string match, string absent)
    {
        // Each rule targets a different location. A rule for an absent field must pass.
        // https://www.rfc-editor.org/rfc/rfc9535.html#section-2.2
        using var cassette = new TestCassette();
        const string original = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://example.test/?session=synthetic-query","headers":{"X-Synthetic":["synthetic-header"]},"contentHeaders":{}},
            "response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{"Content-Type":["application/json"]},"trailers":{},"body":{"kind":"json","json":{"value":"synthetic-body"}}}}]}
            """;
        string directory = Write(cassette, original);
        Assert.Equal(0, Run("redact", "--check", directory, option, absent).Code);
        var result = Run("redact", "--check", directory, option, match);
        Assert.Equal(3, result.Code);
        Assert.Equal("Review redaction in example.json\n", result.Error);
        Assert.Empty(result.Output);
        Assert.Equal(original, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void PruneUsesRunManifestAndKeepsNewerCassettes()
    {
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string kept = Path.Combine(directory, "kept.json");
        string recent = Path.Combine(directory, "recent.json");
        string log = Path.Combine(directory, "run.json");
        File.WriteAllText(kept, StreamCassette);
        File.WriteAllText(recent, StreamCassette);
        File.SetLastWriteTimeUtc(kept, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(cassette.Pathname, File.GetLastWriteTimeUtc(kept));
        File.SetLastWriteTimeUtc(recent, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(log, """{"startedAtUtc":"2021-01-01T00:00:00Z","used":["../outside.json"]}""");
        Assert.Equal(1, Run("prune", directory, "--unused-since", log).Code);
        Assert.True(File.Exists(cassette.Pathname));

        File.WriteAllText(log, PublishedJsonExample(1));
        var prune = Run("prune", directory, "--unused-since", log);
        Assert.Equal(0, prune.Code);
        Assert.Equal("example.json\n", prune.Output);
        Assert.False(File.Exists(cassette.Pathname));
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(log));
    }

    [Fact]
    public void MigrateValidatesV1AndRefusesUnknownVersionsWithoutWriting()
    {
        using var cassette = new TestCassette();
        Write(cassette, StreamCassette);
        Assert.Equal(0, Run("migrate", cassette.Pathname).Code);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
        string future = """{"formatVersion":2,"exchanges":[]}""";
        File.WriteAllText(cassette.Pathname, future);
        Assert.Equal(1, Run("migrate", cassette.Pathname).Code);
        Assert.Equal(future, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void DistinguishesUsageErrorsMissingFilesAndHelp()
    {
        using var cassette = new TestCassette();
        Assert.Equal(0, Run("--help").Code);
        Assert.Equal(2, Run("unknown").Code);
        Assert.Equal(2, Run("show").Code);
        Assert.Equal(2, Run("prune", ".").Code);
        Assert.Equal(2, Run("stats", ".").Code);
        Assert.Equal(1, Run("show", cassette.Pathname).Code);
        Assert.Equal(1, Run("ls", Path.GetDirectoryName(cassette.Pathname)!).Code);
        Write(cassette, """{"formatVersion":1,"exchanges":[null]}""");
        Assert.Equal(1, Run("show", cassette.Pathname).Code);
    }

    [Fact]
    public void ProcessingErrorsIdentifyTheInputThatNeedsAttention()
    {
        using var cassette = new TestCassette();
        string directory = Path.GetDirectoryName(cassette.Pathname)!;
        var root = Run("ls", directory);
        Assert.Equal(1, root.Code);
        Assert.Contains("cassette directory", root.Error, StringComparison.Ordinal);
        Assert.Contains(directory, root.Error, StringComparison.Ordinal);

        var missing = Run("show", cassette.Pathname);
        Assert.Equal(1, missing.Code);
        Assert.Contains("cassette", missing.Error, StringComparison.Ordinal);
        Assert.Contains(cassette.Pathname, missing.Error, StringComparison.Ordinal);

        Write(cassette, StreamCassette);
        var fileAsDirectory = Run("ls", cassette.Pathname);
        Assert.Equal(1, fileAsDirectory.Code);
        Assert.Contains("directory", fileAsDirectory.Error, StringComparison.Ordinal);

        // The documented table requires nonnegative rates and the manifest requires a UTC start.
        // Rule and file contents can carry private values and must stay out of error output.
        const string privateText = "synthetic-private-value";
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, """{"synthetic-private-value":{"inputPerMillion":-1,"outputPerMillion":0}}""");
        var stats = Run("stats", directory, "--prices", prices);
        Assert.Equal(1, stats.Code);
        Assert.Contains("--prices", stats.Error, StringComparison.Ordinal);
        Assert.Contains("nonnegative", stats.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(privateText, stats.Error, StringComparison.Ordinal);

        File.Delete(prices);
        string log = Path.Combine(directory, "run.json");
        File.WriteAllText(log, """{"startedAtUtc":"2021-01-01T00:00:00+03:00","used":[]} """);
        var prune = Run("prune", directory, "--unused-since", log);
        Assert.Equal(1, prune.Code);
        Assert.Contains("--unused-since", prune.Error, StringComparison.Ordinal);
        Assert.Contains("startedAtUtc", prune.Error, StringComparison.Ordinal);
        Assert.Empty(prune.Output);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
    }

    [Theory]
    [InlineData("--pattern", "[synthetic-private-value")]
    [InlineData("--json-path", "synthetic-private-value")]
    public void InvalidRulesIdentifyTheirOptionWithoutEchoingTheRule(string option, string rule)
    {
        // An unclosed regex character class and a JSONPath missing its root are invalid.
        // https://www.rfc-editor.org/rfc/rfc9535.html#section-2.2
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        var result = Run("redact", "--check", option, rule, directory);
        Assert.Equal(1, result.Code);
        Assert.Contains(option, result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(rule, result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void StatsOverflowDoesNotPrintAnIncompleteReport()
    {
        // With two million output tokens, the estimate is twice the largest .NET decimal.
        // A report whose cost cannot be represented must fail before emitting any table rows.
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette.Replace("2000", "2000000", StringComparison.Ordinal));
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, """{"example":{"inputPerMillion":0,"outputPerMillion":79228162514264337593543950335}}""");
        var result = Run("stats", directory, "--prices", prices);
        Assert.Equal(1, result.Code);
        Assert.Contains("too large", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
    }

    [Fact]
    public void PruneValidatesEveryCandidateBeforeDeleting()
    {
        // At the manifest's start, example.json is old and unlisted. A later invalid
        // cassette must fail validation before the command can delete the first one.
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        File.SetLastWriteTimeUtc(cassette.Pathname, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        string invalid = Path.Combine(directory, "zzz-invalid.json");
        File.WriteAllText(invalid, """{"formatVersion":1,"exchanges":[null]}""");
        string log = Path.Combine(directory, "run.json");
        File.WriteAllText(log, PublishedJsonExample(1));
        var result = Run("prune", directory, "--unused-since", log);
        Assert.Equal(1, result.Code);
        Assert.Contains("zzz-invalid.json", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.Output);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public async Task ExecutableReturnsAProcessingErrorWithoutAStackTrace()
    {
        // The v1 schema requires a string HTTP method. Run the built entry point to
        // check the actual process exit status and output streams for an invalid file.
        using var cassette = new TestCassette();
        string path = Path.Combine(Write(cassette, StreamCassette), "invalid\u202e.json");
        File.WriteAllText(path, StreamCassette.Replace("\"method\":\"POST\"", "\"method\":null", StringComparison.Ordinal));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Reprise.Cli.dll"));
        start.ArgumentList.Add("show");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            char[] output = new char[4096];
            char[] error = new char[4096];
            var outputLength = process.StandardOutput.ReadBlockAsync(output.AsMemory(), deadline.Token).AsTask();
            var errorLength = process.StandardError.ReadBlockAsync(error.AsMemory(), deadline.Token).AsTask();
            Assert.Equal(0, await outputLength);
            int length = await errorLength;
            Assert.InRange(length, 1, error.Length - 1);
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(1, process.ExitCode);
            string message = new string(error, 0, length).TrimEnd();
            Assert.DoesNotContain('\n', message);
            Assert.Contains("format version 1", message, StringComparison.Ordinal);
            Assert.Contains("invalid\\u202E.json", message, StringComparison.Ordinal);
            Assert.DoesNotContain('\u202e', message);
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process can exit between the status check and termination.
                }
                Assert.True(process.WaitForExit(10_000), "The CLI did not exit after termination.");
            }
        }
    }

    [Theory]
    [InlineData("{\"Content-Type\":[\"text/plain\"],\"content-type\":[\"application/json\"]}")]
    [InlineData("{\"Bad Header\":[\"value\"]}")]
    public void MigrateRejectsInvalidOrAmbiguousHttpHeaderMaps(string headers)
    {
        // RFC 9110 §§5.1–5.2: field names are case-insensitive tokens. The cassette
        // represents a field with multiple values as one array, not two conflicting keys.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-5.1
        using var cassette = new TestCassette();
        string invalid = StreamCassette.Replace("\"contentHeaders\":{\"Content-Type\":[\"application/x-ndjson\"]}",
            "\"contentHeaders\":" + headers, StringComparison.Ordinal);
        Write(cassette, invalid);
        Assert.Equal(1, Run("migrate", cassette.Pathname).Code);
        Assert.Equal(invalid, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void RedactCheckDoesNotSilentlyAcceptDuplicateCassetteMembers()
    {
        // RFC 8259 §4 warns that readers can discard an earlier duplicate member. A
        // malformed cassette must fail validation rather than appear clean after data is lost.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-4
        using var cassette = new TestCassette();
        const string synthetic = "synthetic-private-header";
        string invalid = StreamCassette.Replace("\"headers\":{}", "\"headers\":{\"Authorization\":[\"" + synthetic + "\"]},\"headers\":{}",
            StringComparison.Ordinal);
        string directory = Write(cassette, invalid);
        var check = Run("redact", "--check", directory);
        Assert.Equal(1, check.Code);
        Assert.DoesNotContain(synthetic, check.Output + check.Error, StringComparison.Ordinal);
        Assert.Equal(invalid, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void PruneKeepsTheNamedFileWhenTheFilesystemDistinguishesCase()
    {
        // Use File.Exists as the filesystem oracle: Linux, APFS volumes and NTFS directories
        // can have different case rules. A manifest names a path as the filesystem resolves it.
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string uppercase = Path.Combine(directory, "Example.json");
        string log = Path.Combine(directory, "run.json");
        bool canCoexist = !File.Exists(uppercase);
        if (canCoexist)
        {
            File.WriteAllText(uppercase, StreamCassette);
            File.SetLastWriteTimeUtc(uppercase, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }
        File.SetLastWriteTimeUtc(cassette.Pathname, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(log, """{"startedAtUtc":"2021-01-01T00:00:00Z","used":["Example.json"]}""");

        var prune = Run("prune", directory, "--unused-since", log);
        Assert.Equal(0, prune.Code);
        Assert.Equal(canCoexist ? "example.json\n" : "", prune.Output);
        Assert.Equal(!canCoexist, File.Exists(cassette.Pathname));
        Assert.True(File.Exists(uppercase));
    }

    [Fact]
    public void StatsExcludesOnlyTheSuppliedPriceFile()
    {
        // The filesystem tells us whether a differently cased path opens the same file.
        // On a case-sensitive directory a separate cassette must still contribute its usage.
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string upper = Path.Combine(directory, "Prices.json");
        string lower = Path.Combine(directory, "prices.json");
        File.WriteAllText(upper, PublishedJsonExample(0));
        bool canCoexist = !File.Exists(lower);
        if (canCoexist)
        {
            File.WriteAllText(lower, StreamCassette);
        }
        var stats = Run("stats", directory, "--prices", canCoexist ? upper : lower);
        Assert.Equal(0, stats.Code);
        Assert.Contains(canCoexist ? "Total\t2000\t4000\t6000" : "Total\t1000\t2000\t3000", stats.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ResponseFilesCannotSupplyCliArguments()
    {
        // System.CommandLine expands @response-file arguments by default. A file containing
        // the valid --help option must still be rejected when passed as one token.
        // https://learn.microsoft.com/dotnet/standard/commandline/syntax#response-files
        using var cassette = new TestCassette();
        Write(cassette, "--help");
        Assert.Equal(2, Run("@" + cassette.Pathname).Code);
    }

    [Theory]
    [InlineData("stats")]
    [InlineData("prune")]
    public void InvalidUnicodeInAuxiliaryJsonIsAProcessingError(string command)
    {
        // RFC 8259 §8.2: a standalone high surrogate has no Unicode scalar value.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-8.2
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette);
        string auxiliary = Path.Combine(directory, "auxiliary.json");
        File.WriteAllText(auxiliary, command == "stats"
            ? """{"\ud800":{"inputPerMillion":1,"outputPerMillion":1}}"""
            : """{"startedAtUtc":"2021-01-01T00:00:00Z","used":["\ud800.json"]}""");
        var result = Run(command, directory, command == "stats" ? "--prices" : "--unused-since", auxiliary);
        Assert.Equal(1, result.Code);
        Assert.Empty(result.Output);
        Assert.Equal(StreamCassette, File.ReadAllText(cassette.Pathname));
    }

    [Fact]
    public void ShowEscapesTerminalControlsInStreamDataAndPreservesTextLayout()
    {
        // C0 ESC and C1 CSI introduce terminal control sequences (ECMA-48 §5.4).
        // Unicode UAX #9 §2 defines the directional override. Visible text, tabs and
        // line breaks remain useful in displayed content.
        // https://ecma-international.org/publications-and-standards/standards/ecma-48/
        // https://www.unicode.org/reports/tr9/#Directional_Formatting_Characters
        using var cassette = new TestCassette();
        Write(cassette, StreamCassette.Replace("hello", @"hello\\u001b[2J\\u009b2J\\u202E\\r\\t\\r\\n", StringComparison.Ordinal));
        var result = Run("show", cassette.Pathname);
        Assert.Equal(0, result.Code);
        Assert.Contains("hello\\u001B[2J\\u009B2J\\u202E\\r\t\n world", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain('\u009b', result.Output);
        Assert.DoesNotContain('\u202e', result.Output);
        Assert.DoesNotContain('\r', result.Output);
    }

    [Theory]
    [InlineData("data: plain event\n\n", "plain event")]
    [InlineData("data: {\"type\":\"response.output_text.delta\",\"delta\":\"\\ud800\"}\n\n",
        "{\"type\":\"response.output_text.delta\",\"delta\":\"\\ud800\"}")]
    public void ShowFallsBackToSseDataWithoutARecognizedTextDelta(string wire, string expected)
    {
        // SSE data is text, even if the payload fails to represent valid Unicode JSON.
        // https://html.spec.whatwg.org/multipage/server-sent-events.html#event-stream-interpretation
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-8.2
        using var cassette = new TestCassette();
        string wireJson = System.Text.Json.JsonSerializer.Serialize(wire);
        const string fixture = """
            {"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://example.test/","headers":{},"contentHeaders":{}},
            "response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{"Content-Type":["text/event-stream"]},"trailers":{},"body":{"kind":"sse","sse":[{"wire":"WIRE-VALUE"}]}}}]}
            """;
        Write(cassette, fixture.Replace("\"WIRE-VALUE\"", wireJson, StringComparison.Ordinal));
        var result = Run("show", cassette.Pathname);
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        Assert.Equal($"GET https://example.test/\nHTTP 200\n{expected}\n", result.Output);
    }

    [Fact]
    public void StatsKeepsModelNamesInOneColumn()
    {
        // TSV structure requires one record per line and one value per field. A
        // provider-controlled model ID cannot supply the separators of the report.
        using var cassette = new TestCassette();
        string directory = Write(cassette, StreamCassette.Replace(
            """\"model\":\"example""", """\"model\":\"example\\tname\\nline""", StringComparison.Ordinal));
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, "{}");
        var result = Run("stats", directory, "--prices", prices);
        Assert.Equal(0, result.Code);
        Assert.Contains("example\\tname\\nline\t1000\t2000\t3000\tunpriced", result.Output, StringComparison.Ordinal);
    }

    private static string Write(TestCassette cassette, string data)
    {
        string directory = Path.GetDirectoryName(cassette.Pathname)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(cassette.Pathname, data);
        return directory;
    }

    private static string PublishedJsonExample(int index)
    {
        string docs = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cli.md")).ReplaceLineEndings("\n");
        string[] blocks = docs.Split("```", StringSplitOptions.None);
        Assert.Equal(5, blocks.Length);
        string block = blocks[2 * index + 1];
        Assert.StartsWith("json\n", block, StringComparison.Ordinal);
        return block[5..];
    }

    private static (int Code, string Output, string Error) Run(params string[] args)
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var error = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        int code = CliApplication.Run(args, output, error);
        return (code, output.ToString(), error.ToString());
    }
}
