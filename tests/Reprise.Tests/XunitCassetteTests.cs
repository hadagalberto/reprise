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
}
