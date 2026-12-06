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
