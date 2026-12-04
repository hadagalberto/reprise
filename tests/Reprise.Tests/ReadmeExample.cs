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
        var markdown = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, filename), cancellationToken)).ReplaceLineEndings("\n");
        var source = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ReadmeExample.cs"), cancellationToken)).ReplaceLineEndings("\n");
        string[] blocks = markdown.Split("```", StringSplitOptions.None);
        Assert.Equal(3, blocks.Length);
        const string start = "        // Snippet start\n";
        const string end = "        // Snippet end";
        int from = source.IndexOf(start, StringComparison.Ordinal) + start.Length;
        int to = source.IndexOf(end, from, StringComparison.Ordinal);
        var snippet = string.Join('\n', source[from..to].TrimEnd().Split('\n').Select(line => line[8..]));
        Assert.Equal("csharp\n" + snippet + "\n", blocks[1]);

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
}
