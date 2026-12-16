using Xunit;

namespace Reprise.Tests;

[CollectionDefinition("Process environment", DisableParallelization = true)]
public sealed class ProcessEnvironment;

[Collection("Process environment")]
public sealed class EnvironmentTests
{
    [Theory]
    [InlineData("rEpLaY")]
    [InlineData(" Replay ")]
    public async Task ReplayOverridePreventsNetworkEvenWithRecordConfigured(string value)
    {
        using var variable = new EnvironmentVariable("REPRISE_MODE", value);
        using var cassette = new TestCassette();
        using var client = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            throw new InvalidOperationException("Replay must never invoke the provider."));
        await Assert.ThrowsAsync<CassetteMissException>(() => HandlerTests.GetAsync(client));
        Assert.False(File.Exists(cassette.Pathname));
    }

    [Theory]
    [InlineData("4")]
    [InlineData("1")]
    [InlineData("offline-ish")]
    public void RejectsInvalidOverrideBeforeAnyNetworkUse(string value)
    {
        using var variable = new EnvironmentVariable("REPRISE_MODE", value);
        using var cassette = new TestCassette();
        var error = Assert.Throws<ArgumentException>(() => new RepriseHandler(cassette.Pathname));
        Assert.Contains("REPRISE_MODE", error.Message, StringComparison.Ordinal);
        Assert.Contains("Auto, Record, Replay or Passthrough", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidOverrideDoesNotEchoTheEnvironmentValue()
    {
        // Environment settings can contain sensitive text or ECMA-48 escape sequences.
        // https://ecma-international.org/publications-and-standards/standards/ecma-48/
        using var variable = new EnvironmentVariable("REPRISE_MODE", "\u001b[2Jsynthetic-private-value");
        using var cassette = new TestCassette();
        var error = Assert.Throws<ArgumentException>(() => new RepriseHandler(cassette.Pathname));
        Assert.Contains("REPRISE_MODE", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-private-value", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', error.Message);
    }

    [Fact]
    public async Task AutoOnCiReplaysHitsAndBlocksNetworkMissesByDefault()
    {
        using var mode = new EnvironmentVariable("REPRISE_MODE", null);
        using var ci = new EnvironmentVariable("CI", "TRUE");
        using var cassette = new TestCassette();
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply("cached"))))
        {
            await HandlerTests.GetAsync(record);
        }
        using var handler = new RepriseHandler(cassette.Pathname)
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => throw new InvalidOperationException("CI must stay offline.")),
        };
        using var auto = new HttpClient(handler);
        Assert.Equal("cached", await HandlerTests.GetAsync(auto));
        await Assert.ThrowsAsync<CassetteMissException>(() => HandlerTests.GetAsync(auto, "/miss"));
    }

    [Fact]
    public async Task AutoCanExplicitlyRecordOnCi()
    {
        // The CI gate applies only when FailOnCi is true. The synthetic transport
        // defines the response that both the recording and offline replay must serve.
        using var mode = new EnvironmentVariable("REPRISE_MODE", null);
        using var ci = new EnvironmentVariable("CI", "true");
        using var cassette = new TestCassette();
        using (var auto = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { FailOnCi = false })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply("CI opt-in"))),
        }))
        {
            Assert.Equal("CI opt-in", await HandlerTests.GetAsync(auto));
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal("CI opt-in", await HandlerTests.GetAsync(replay));
    }

    private sealed class EnvironmentVariable(string key, string? value) : IDisposable
    {
        private readonly string? previous = Set(key, value);

        public void Dispose() => Environment.SetEnvironmentVariable(key, previous);

        private static string? Set(string key, string? value)
        {
            string? original = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
            return original;
        }
    }
}
