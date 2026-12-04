using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;

namespace Reprise.NUnit.Tests;

public sealed class CassetteTests
{
    [TestCase(1, "one")]
    [TestCase(2, "two")]
    public async Task NamesRowsAndReportsMisses(int number, string value)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        var fixture = Cassette.ForCurrentTest(directory);
        // Hash the literal UTF-8 JSON identity, independently of the fixture's serializer.
        string identity = FormattableString.Invariant($"""["Reprise.NUnit.Tests.CassetteTests","NamesRowsAndReportsMisses",[{number},"{value}"]]""");
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.That(fixture.Path, Is.EqualTo(Path.Combine(directory, $"test-Reprise.NUnit.Tests.CassetteTests.NamesRowsAndReportsMisses-{hash}.json")));
        using var client = new HttpClient(fixture.CreateHandler(new RepriseOptions { Mode = RepriseMode.Replay }));
        var miss = await Assert.ThrowsAsync<CassetteMissException>(() => client.GetAsync(new Uri("https://example.test/")));
        Assert.That(miss!.Message, Does.Contain("Replay is offline."));
        Assert.That(global::NUnit.Framework.Internal.TestExecutionContext.CurrentContext.CurrentResult.Output, Does.Contain(miss.Message));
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

    private static IEnumerable<TestCaseData> PortableRows() =>
        Portable.Select(entry => new TestCaseData(entry.Key, entry.Value.Value));

    [TestCaseSource(nameof(PortableRows))]
    public void NamesRowsIndependentlyOfTimeZoneAndSpecialValues(string label, object row)
    {
        Assert.That(row, Is.Not.Null);
        string identity = """["Reprise.NUnit.Tests.CassetteTests","NamesRowsIndependentlyOfTimeZoneAndSpecialValues",[""" +
            "\"" + label + "\"," + Portable[label].Json + "]]";
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        Assert.That(Path.GetFileName(Cassette.ForCurrentTest("cassettes").Path),
            Is.EqualTo($"test-Reprise.NUnit.Tests.CassetteTests.NamesRowsIndependentlyOfTimeZoneAndSpecialValues-{hash}.json"));
    }

    [TestCase(typeof(string))]
    public void RejectsRowsWithoutJsonRepresentation(Type row)
    {
        Assert.That(row, Is.Not.Null);
        // System.Text.Json does not serialize System.Type instances.
        Assert.That(() => Cassette.ForCurrentTest("cassettes"), Throws.ArgumentException);
    }

    public sealed record Row(int Zeta, string Alpha);

    public sealed class Nested
    {
        private Exception? suiteError;

        [OneTimeSetUp]
        public void CaptureSuiteContext() =>
            suiteError = Assert.Catch(() => Cassette.ForCurrentTest("cassettes"));

        [Test]
        public void RequiresARunningTestCase() =>
            // During one-time setup NUnit's current context describes the fixture, not a test case.
            Assert.That(suiteError, Is.InstanceOf<InvalidOperationException>());

        [Test]
        public void ReplacesCharactersOutsideThePortableFileNameSet() =>
            // A nested class name contains '+', which becomes '_' in the readable prefix.
            Assert.That(Path.GetFileName(Cassette.ForCurrentTest("cassettes").Path),
                Does.StartWith("test-Reprise.NUnit.Tests.CassetteTests_Nested.ReplacesCharactersOutsideThePortableFileNameSet-"));
    }
}
