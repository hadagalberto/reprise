using System.Text.Json;
using Xunit;

namespace Reprise.Tests;

public sealed class ReadmeExample
{
    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    public async Task ExecutesPublishedSnippet(string filename)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await AssertPublishedSnippet(filename, "Snippet", cancellationToken);

        // This fixture comes from a synthetic provider with a fixed response.
        using var cassette = new TestCassette();
        using (var record = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply("example response"))))
        {
            await HandlerTests.GetAsync(record);
        }
        string cassettePath = cassette.Pathname;

        // Snippet start
        using var handler = new RepriseHandler(cassettePath, new RepriseOptions
        {
            Mode = RepriseMode.Replay,
        });
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync("https://api.example.test/v1", cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        // Snippet end

        Assert.Equal("example response", text);
    }

    [Fact]
    public async Task ExecutesRedactionExample()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await AssertPublishedSnippet("redaction.md", "Redaction example", cancellationToken);

        // Redaction example start
        var options = new RepriseOptions
        {
            Mode = RepriseMode.Record,
            Profile = ProviderProfile.OpenAI,
            Redaction = new RedactionOptions
            {
                HeaderNames = ["X-Test-Credential"],
                QueryKeys = ["session"],
                BodyJsonPaths = ["$.credentials.token"],
                BodyRegexPatterns = ["synthetic-identifier-[0-9]+"],
            },
        };
        // Redaction example end

        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test/v1/chat/completions?session=sample-session");
        const string reply = """{"credentials":{"token":"sample-credential"},"description":"synthetic-identifier-123"}""";
        using var record = new HttpClient(new RepriseHandler(cassette.Pathname, options)
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply(reply, "application/json"))),
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("X-Test-Credential", "sample-header");
        using var response = await record.SendAsync(request, cancellationToken);
        Assert.Equal(reply, await response.Content.ReadAsStringAsync(cancellationToken));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, cancellationToken);
        Assert.DoesNotContain("sample-header", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-session", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("sample-credential", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-identifier-123", disk, StringComparison.Ordinal);

        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname,
            new RepriseOptions { Mode = RepriseMode.Replay, Profile = options.Profile, Redaction = options.Redaction }));
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
        using var replayResponse = await replay.SendAsync(replayRequest, cancellationToken);
        var json = JsonElement.Parse(await replayResponse.Content.ReadAsByteArrayAsync(cancellationToken));
        Assert.Equal("[REDACTED]", json.GetProperty("credentials").GetProperty("token").GetString());
        Assert.Equal("[REDACTED]", json.GetProperty("description").GetString());
    }

    private static async Task AssertPublishedSnippet(string filename, string marker, CancellationToken token)
    {
        var markdown = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, filename), token)).ReplaceLineEndings("\n");
        var source = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ReadmeExample.cs"), token)).ReplaceLineEndings("\n");
        string[] blocks = markdown.Split("```", StringSplitOptions.None);
        Assert.Equal(3, blocks.Length);
        string start = $"        // {marker} start\n";
        string end = $"        // {marker} end";
        int from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0);
        from += start.Length;
        int to = source.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from);
        var snippet = string.Join('\n', source[from..to].TrimEnd().Split('\n').Select(line => line[8..]));
        Assert.Equal("csharp\n" + snippet + "\n", blocks[1]);
    }
}
