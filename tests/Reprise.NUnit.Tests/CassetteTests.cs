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
}
