using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class XunitCassetteTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1, "one")]
    [InlineData(2, "two")]
    public async Task NamesRowsAndReportsMisses(int number, string value)
    {
        using var files = new TestCassette();
        string directory = Path.GetDirectoryName(files.Pathname)!;
        var fixture = Reprise.Xunit.Cassette.ForCurrentTest(directory);
        Assert.Equal(directory, Path.GetDirectoryName(fixture.Path));
        // Hash the literal UTF-8 JSON identity, independently of the fixture's serializer.
        string identity = FormattableString.Invariant($"""["Reprise.Tests.XunitCassetteTests","NamesRowsAndReportsMisses",[{number},"{value}"]]""");
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.Equal($"test-Reprise.Tests.XunitCassetteTests.NamesRowsAndReportsMisses-{hash}.json", Path.GetFileName(fixture.Path));
        using var client = new HttpClient(fixture.CreateHandler(new RepriseOptions { Mode = RepriseMode.Replay }));
        const string endpoint = "https://example.test/?token=synthetic-test-secret";
        var miss = await Assert.ThrowsAsync<CassetteMissException>(() => client.GetAsync(new Uri(endpoint), TestContext.Current.CancellationToken));
        Assert.Contains(miss.Message, output.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-test-secret", output.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.Path));
    }

    [Fact]
    public void DefaultsToTheProjectContainingTheCallSite()
    {
        using var files = new TestCassette();
        string project = Path.GetDirectoryName(files.Pathname)!;
        string nested = Path.Combine(project, "src");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(project, "Synthetic.csproj"), "<Project />");
        string source = Path.Combine(nested, "Synthetic.cs");
        File.WriteAllText(source, "");
        var fixture = Reprise.Xunit.Cassette.ForCurrentTest(callerFilePath: source);
        Assert.Equal(Path.Combine(project, "__cassettes__"), Path.GetDirectoryName(fixture.Path));
    }

    // The identity text of each row follows docs/test-frameworks.md. A local DateTime is a
    // wall-clock value whose JSON form would otherwise carry the machine's UTC offset.
    // IEEE 754 special values have no JSON number form (RFC 8259 section 6).
    private static readonly Dictionary<string, (object Value, string Json)> Portable = new()
    {
        ["local"] = (new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Local), "\"2025-01-02T03:04:05 (local)\""),
        ["utc"] = (new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc), "\"2025-01-02T03:04:05Z\""),
        ["nan"] = (double.NaN, "\"NaN\""),
        ["infinity"] = (double.PositiveInfinity, "\"Infinity\""),
        ["object"] = (new Row(Zeta: 2, Alpha: "a"), "{\"Alpha\":\"a\",\"Zeta\":2}"),
    };

    public static TheoryData<string, object> PortableRows()
    {
        var rows = new TheoryData<string, object>();
        foreach (var (label, (value, _)) in Portable)
        {
            rows.Add(label, value);
        }
        return rows;
    }

    [Theory]
    [MemberData(nameof(PortableRows))]
    public void NamesRowsIndependentlyOfTimeZoneAndSpecialValues(string label, object row)
    {
        Assert.NotNull(row);
        // The expected name hashes the documented identity text, independently of the fixture.
        var fixture = Reprise.Xunit.Cassette.ForCurrentTest("cassettes");
        string identity = """["Reprise.Tests.XunitCassetteTests","NamesRowsIndependentlyOfTimeZoneAndSpecialValues",[""" +
            "\"" + label + "\"," + Portable[label].Json + "]]";
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.Equal($"test-Reprise.Tests.XunitCassetteTests.NamesRowsIndependentlyOfTimeZoneAndSpecialValues-{hash}.json",
            Path.GetFileName(fixture.Path));
    }

    [Theory]
    [InlineData(typeof(string))]
    public void RejectsRowsWithoutJsonRepresentation(Type row)
    {
        Assert.NotNull(row);
        // System.Text.Json does not serialize System.Type instances.
        var error = Assert.Throws<ArgumentException>(() => Reprise.Xunit.Cassette.ForCurrentTest("cassettes"));
        Assert.Contains("JSON serialization", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequiresARunningTest()
    {
        // Without the flowed execution context, xUnit reports no current test.
        Task<Exception?> outside;
        using (ExecutionContext.SuppressFlow())
        {
            outside = Task.Run(() => Record.Exception(() => Reprise.Xunit.Cassette.ForCurrentTest("cassettes")));
        }
        Assert.IsType<InvalidOperationException>(await outside);
    }

    public sealed record Row(int Zeta, string Alpha);

    public sealed class Nested
    {
        [Fact]
        public void ReplacesCharactersOutsideThePortableFileNameSet()
        {
            // A nested class name contains '+', which becomes '_' in the readable prefix.
            string name = Path.GetFileName(Reprise.Xunit.Cassette.ForCurrentTest("cassettes").Path);
            Assert.StartsWith("test-Reprise.Tests.XunitCassetteTests_Nested.ReplacesCharactersOutsideThePortableFileNameSet-", name, StringComparison.Ordinal);
        }
    }
}
