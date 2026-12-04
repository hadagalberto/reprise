using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class ProfileTests
{
    // Profiles may ignore documented attribution/usage-reporting fields, while routing and
    // model behavior fields such as stream, api-version, seed and tools remain significant.
    // https://platform.openai.com/docs/api-reference/chat/create
    // https://platform.openai.com/docs/api-reference/responses/create
    // https://platform.openai.com/docs/api-reference/embeddings/create
    // https://learn.microsoft.com/en-us/azure/foundry/openai/latest
    // https://platform.claude.com/docs/en/api/messages/create
    // https://ai.google.dev/api/generate-content
    // https://cloud.google.com/vertex-ai/generative-ai/docs/reference/rest/v1/projects.locations.publishers.models/generateContent
    // https://docs.ollama.com/api/chat
    // https://docs.ollama.com/api/generate
    // https://docs.ollama.com/api/openai-compatibility
    [Theory]
    [InlineData(ProviderProfile.OpenAI, "/v1/chat/completions", """{"user":"old","stream_options":{"include_usage":false}}""",
        """{"user":"new","stream_options":{"include_usage":true}}""")]
    [InlineData(ProviderProfile.OpenAI, "/v1/responses", """{"metadata":{"trace":"old"},"safety_identifier":"old"}""",
        """{"metadata":{"trace":"new"},"safety_identifier":"new"}""")]
    [InlineData(ProviderProfile.OpenAI, "/v1/embeddings", """{"user":"old"}""", """{"user":"new"}""")]
    [InlineData(ProviderProfile.AzureOpenAI, "/openai/deployments/synthetic/chat/completions?api-version=2024-10-21",
        """{"user":"old"}""", """{"user":"new"}""")]
    [InlineData(ProviderProfile.Anthropic, "/v1/messages", """{"metadata":{"user_id":"old","keep":1}}""", """{"metadata":{"user_id":"new","keep":1}}""")]
    [InlineData(ProviderProfile.Gemini, "/v1/projects/synthetic/locations/global/publishers/google/models/synthetic:streamGenerateContent?alt=sse",
        """{"labels":{"trace":"old"}}""", """{"labels":{"trace":"new"}}""")]
    [InlineData(ProviderProfile.Ollama, "/api/chat", "{}", "{}")]
    [InlineData(ProviderProfile.Ollama, "/api/generate", "{}", "{}")]
    [InlineData(ProviderProfile.OpenAICompatible, "/proxy/chat/completions", """{"user":"old"}""", """{"user":"new"}""")]
    public async Task IgnoresOnlyConfiguredMetadataAndPreservesOperation(ProviderProfile profile, string path, string before, string after)
    {
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test" + path);
        using (var record = Client(cassette, profile, RepriseMode.Record))
        {
            Assert.Equal("profile response", await Send(record, endpoint, before));
        }

        using var replay = Client(cassette, profile, RepriseMode.Replay);
        await Assert.ThrowsAsync<CassetteMissException>(() => Send(replay, endpoint, after.Insert(1, "\"stream\":true" + (after.Length > 2 ? "," : ""))));
        await Assert.ThrowsAsync<CassetteMissException>(() => Send(replay, new Uri(endpoint, endpoint.AbsolutePath + "?api-version=other"), after));
        Assert.Equal("profile response", await Send(replay, endpoint, after));

        using var strict = Client(cassette, ProviderProfile.None, RepriseMode.Replay);
        if (before != after)
        {
            await Assert.ThrowsAsync<CassetteMissException>(() => Send(strict, endpoint, after));
        }
        Assert.Equal("profile response", await Send(strict, endpoint, before));
    }

    [Theory]
    [InlineData(ProviderProfile.OpenAI, "/custom", """{"user":"a"}""", """{"user":"b"}""")]
    [InlineData(ProviderProfile.OpenAI, "/v1/embeddings", """{"metadata":"a"}""", """{"metadata":"b"}""")]
    [InlineData(ProviderProfile.Anthropic, "/v1/messages", """{"metadata":{"user_id":"a","keep":1}}""", """{"metadata":{"user_id":"b","keep":2}}""")]
    [InlineData(ProviderProfile.Gemini, "/v1beta/models/synthetic:generateContent", """{"labels":{"trace":"a"}}""", """{"labels":{"trace":"b"}}""")]
    [InlineData(ProviderProfile.Ollama, "/api/generate", """{"options":{"seed":1}}""", """{"options":{"seed":2}}""")]
    public async Task DoesNotOmitRelevantOrUndocumentedFields(ProviderProfile profile, string path, string before, string after)
    {
        using var cassette = new TestCassette();
        var endpoint = new Uri("https://api.example.test" + path);
        using (var record = Client(cassette, profile, RepriseMode.Record))
        {
            await Send(record, endpoint, before);
        }
        using var replay = Client(cassette, profile, RepriseMode.Replay);
        await Assert.ThrowsAsync<CassetteMissException>(() => Send(replay, endpoint, after));
        Assert.Equal("profile response", await Send(replay, endpoint, before));
    }

    private static HttpClient Client(TestCassette cassette, ProviderProfile profile, RepriseMode mode)
    {
        var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = mode, Profile = profile });
        if (mode == RepriseMode.Record)
        {
            handler.InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply("profile response")));
        }
        return new HttpClient(handler);
    }

    private static async Task<string> Send(HttpClient client, Uri endpoint, string body)
    {
        var token = TestContext.Current.CancellationToken;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(endpoint, content, token);
        return await response.Content.ReadAsStringAsync(token);
    }
}
