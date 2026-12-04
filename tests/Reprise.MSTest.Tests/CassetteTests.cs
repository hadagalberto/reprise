using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Reprise.MSTest.Tests;

[TestClass]
public sealed class CassetteTests(TestContext context)
{
    [TestMethod]
    [DataRow(1, "one")]
    [DataRow(2, "two")]
    public async Task NamesRowsAndReportsMisses(int number, string value)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var fixture = Cassette.ForCurrentTest(context, directory);
        // Hash the literal UTF-8 JSON identity, independently of the fixture's serializer.
        string identity = FormattableString.Invariant($"""["Reprise.MSTest.Tests.CassetteTests","NamesRowsAndReportsMisses",[{number},"{value}"]]""");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.AreEqual(Path.Combine(directory, $"test-Reprise.MSTest.Tests.CassetteTests.NamesRowsAndReportsMisses-{hash}.json"), fixture.Path);
        await VerifyMiss(fixture);
    }

    [TestMethod]
    public async Task WritesTheMissToTheTestContext()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var diagnostics = new DiagnosticContext(context);
        var miss = await VerifyMiss(Cassette.ForCurrentTest(diagnostics, directory));
        Assert.AreEqual(miss.Message, diagnostics.Output);
    }

    private async Task<CassetteMissException> VerifyMiss(CassetteFixture fixture)
    {
        using var client = new HttpClient(fixture.CreateHandler(new RepriseOptions { Mode = RepriseMode.Replay }));
        var miss = await Assert.ThrowsExactlyAsync<CassetteMissException>(() =>
            client.GetAsync(new Uri("https://example.test/"), context.CancellationToken));
        StringAssert.Contains(miss.Message, "Replay is offline.");
        return miss;
    }


    // The identity text of each row follows docs/test-frameworks.md. A local DateTime is a
    // wall-clock value whose JSON form would otherwise carry the machine's UTC offset.
    // IEEE 754 special values have no JSON number form (RFC 8259 section 6).
    private static readonly Dictionary<string, (object Value, string Json)> Portable = new()
    {
        ["local"] = (new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Local), "\"2025-01-02T03:04:05 (local)\""),
        ["nan"] = (double.NaN, "\"NaN\""),
        ["object"] = (new Row(Zeta: 2, Alpha: "a"), "{\"Alpha\":\"a\",\"Zeta\":2}"),
    };

    public static IEnumerable<object[]> PortableRows() => Portable.Select(entry => new[] { entry.Key, entry.Value.Value });

    [TestMethod]
    [DynamicData(nameof(PortableRows))]
    public void NamesRowsIndependentlyOfTimeZoneAndSpecialValues(string label, object row)
    {
        Assert.IsNotNull(row);
        string identity = """["Reprise.MSTest.Tests.CassetteTests","NamesRowsIndependentlyOfTimeZoneAndSpecialValues",[""" +
            "\"" + label + "\"," + Portable[label].Json + "]]";
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.AreEqual($"test-Reprise.MSTest.Tests.CassetteTests.NamesRowsIndependentlyOfTimeZoneAndSpecialValues-{hash}.json",
            Path.GetFileName(Cassette.ForCurrentTest(context, "cassettes").Path));
    }

    [TestMethod]
    [DataRow(typeof(string))]
    public void RejectsRowsWithoutJsonRepresentation(Type row)
    {
        Assert.IsNotNull(row);
        // System.Text.Json does not serialize System.Type instances.
        Assert.ThrowsExactly<ArgumentException>(() => Cassette.ForCurrentTest(context, "cassettes"));
    }

    [TestMethod]
    public void RequiresATestContextForARunningTest()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => Cassette.ForCurrentTest(null!, "cassettes"));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            Cassette.ForCurrentTest(new DiagnosticContext(context) { Name = null }, "cassettes"));
    }

    [TestMethod]
    public void ReplacesCharactersOutsideThePortableFileNameSet()
    {
        // A nested class name contains '+', which becomes '_' in the readable prefix.
        var renamed = new DiagnosticContext(context) { ClassName = "Synthetic.Outer+Inner" };
        StringAssert.StartsWith(Path.GetFileName(Cassette.ForCurrentTest(renamed, "cassettes").Path),
            "test-Synthetic.Outer_Inner.ReplacesCharactersOutsideThePortableFileNameSet-", StringComparison.Ordinal);
    }

    public sealed record Row(int Zeta, string Alpha);

    private sealed class DiagnosticContext(TestContext original) : TestContext
    {
        public string? Output { get; private set; }
        public override IDictionary<string, object?> Properties => original.Properties;
        public string? ClassName { get; init; } = original.FullyQualifiedTestClassName;
        public string? Name { get; init; } = original.TestName;
        public override string FullyQualifiedTestClassName => ClassName!;
        public override string TestName => Name!;

        public override void AddResultFile(string fileName) => original.AddResultFile(fileName);
        public override void DisplayMessage(MessageLevel level, string message) => original.DisplayMessage(level, message);
        public override void Write(string? message) => original.Write(message);
        public override void Write(string format, params object?[] args) => original.Write(format, args);

        public override void WriteLine(string? message)
        {
            Output = message;
            original.WriteLine(message);
        }

        public override void WriteLine(string format, params object?[] args) =>
            WriteLine(string.Format(CultureInfo.InvariantCulture, format, args));
    }
}
