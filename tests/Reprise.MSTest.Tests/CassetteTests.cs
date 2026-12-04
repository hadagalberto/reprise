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

    private sealed class DiagnosticContext(TestContext original) : TestContext
    {
        public string? Output { get; private set; }
        public override IDictionary<string, object?> Properties => original.Properties;
        public override string FullyQualifiedTestClassName => original.FullyQualifiedTestClassName;
        public override string TestName => original.TestName;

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
