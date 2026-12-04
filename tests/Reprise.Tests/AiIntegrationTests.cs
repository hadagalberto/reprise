using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Reprise.Extensions.AI;
using Xunit;

namespace Reprise.Tests;

public sealed class AiIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ChatReplaysWithSharedRedactionAndMatching()
    {
        using var cassette = new TestCassette();
        var fixture = Reprise.Xunit.Cassette.ForCurrentTest(Path.GetDirectoryName(cassette.Pathname)!);
        var token = TestContext.Current.CancellationToken;
        string credential = "example-credential-" + "123456";
        var rules = new RedactionOptions
        {
            BodyRegexPatterns = ["example-credential-[0-9]+"],
            BodyJsonPaths = ["$.options.additionalProperties.private"],
        };
        using var record = new ChatClientBuilder(new SyntheticChat())
            .UseReprise(fixture, Options(RepriseMode.Record)).Build();
        var response = await record.GetResponseAsync(Messages("hello", credential), ChatOptions("first"), token);
        Assert.Equal("reply " + credential, response.Text);

        string contents = await File.ReadAllTextAsync(fixture.Path, token);
        Assert.DoesNotContain(credential, contents, StringComparison.Ordinal);
        Assert.DoesNotContain("private-first", contents, StringComparison.Ordinal);
        Assert.DoesNotContain("unconfigured-raw-metadata", contents, StringComparison.Ordinal);

        using var replay = new ChatClientBuilder(new SyntheticChat(offline: true))
            .UseReprise(fixture, Options(RepriseMode.Replay)).Build();
        var miss = await Assert.ThrowsAsync<CassetteMissException>(() =>
            replay.GetResponseAsync(Messages("different", "example-credential-" + "765432"), ChatOptions("second"), token));
        Assert.Contains("different", miss.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("765432", miss.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-second", miss.Message, StringComparison.Ordinal);
        Assert.Contains(miss.Message, output.Output, StringComparison.Ordinal);

        response = await replay.GetResponseAsync(Messages("hello", "example-credential-" + "765432"), ChatOptions("second"), token);
        Assert.Equal("reply [REDACTED]", response.Text);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.Equal(11, response.Usage?.InputTokenCount);
        Assert.Equal("synthetic-chat", response.ModelId);
        Assert.Null(response.RawRepresentation);
        AssertUsage(fixture.Path, "synthetic-chat\t11\t7\t18");

        RepriseOptions Options(RepriseMode mode) => new()
        {
            Mode = mode,
            Redaction = rules,
        };
    }

    [Fact]
    public async Task StreamsReplayIndividualUpdatesAndOnlyCommitOnCompletion()
    {
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        string credential = "typed-stream-credential-" + "7346";
        var redaction = new RedactionOptions
        {
            BodyRegexPatterns = ["typed-stream-credential-[0-9]+"],
            BodyJsonPaths = ["$.additionalProperties.private"],
        };
        ChatMessage[] messages = [new(ChatRole.User, "hello")];
        using var record = new ChatClientBuilder(new SyntheticChat(streamCredential: credential))
            .UseReprise(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = redaction }).Build();
        await foreach (var update in record.GetStreamingResponseAsync(messages, cancellationToken: token))
        {
            Assert.Equal("one", update.Text);
            break;
        }
        Assert.False(File.Exists(cassette.Pathname));

        await VerifyStream(record, " two " + credential);
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain(credential, disk, StringComparison.Ordinal);
        Assert.DoesNotContain("private-stream-value", disk, StringComparison.Ordinal);
        using var replay = new ChatClientBuilder(new SyntheticChat(offline: true))
            .UseReprise(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = redaction }).Build();
        await VerifyStream(replay, " two [REDACTED]");
        AssertUsage(cassette.Pathname, "synthetic-chat\t11\t7\t18");

        async Task VerifyStream(IChatClient client, string secondText)
        {
            // Each element is an update from the synthetic client, including the usage-only update.
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync(messages, cancellationToken: token))
            {
                updates.Add(update);
            }
            Assert.Collection(updates, first => Assert.Equal("one", first.Text), second =>
            {
                Assert.Equal(secondText, second.Text);
                Assert.Equal(ChatFinishReason.Stop, second.FinishReason);
            }, last => Assert.Equal(7, Assert.IsType<UsageContent>(Assert.Single(last.Contents)).Details.OutputTokenCount));
        }
    }

    [Fact]
    public async Task TypedStreamTimingUsesTheConfiguredClock()
    {
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        var recordingClock = new FakeTimeProvider();
        var clock = new FakeTimeProvider();
        ChatMessage[] messages = [new(ChatRole.User, "hello")];
        using var record = new ChatClientBuilder(new SyntheticChat())
            .UseReprise(cassette.Pathname, new RepriseOptions
            {
                Mode = RepriseMode.Record,
                RecordTiming = true,
                TimeProvider = recordingClock,
            }).Build();
        await foreach (var update in record.GetStreamingResponseAsync(messages, cancellationToken: token))
        {
            if (update.Text == "one")
            {
                recordingClock.Advance(TimeSpan.FromSeconds(2));
            }
        }

        using var replay = new ChatClientBuilder(new SyntheticChat(offline: true))
            .UseReprise(cassette.Pathname, new RepriseOptions
            {
                Mode = RepriseMode.Replay,
                ReplayTiming = ReplayTiming.Scaled(0.5),
                TimeProvider = clock,
            }).Build();
        await using var updates = replay.GetStreamingResponseAsync(messages, cancellationToken: token).GetAsyncEnumerator(token);
        Assert.True(await updates.MoveNextAsync());
        Assert.Equal("one", updates.Current.Text);
        var next = updates.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(next.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await next.WaitAsync(token));
        Assert.Equal(" two", updates.Current.Text);
    }

    [Fact]
    public async Task EmbeddingsPreserveOrderVectorsOptionsAndUsage()
    {
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        var redaction = new RedactionOptions { BodyRegexPatterns = ["embedding-credential-[0-9]+"] };
        using var record = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new SyntheticEmbedding())
            .UseReprise(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Redaction = redaction }).Build();
        var options = new EmbeddingGenerationOptions { ModelId = "synthetic-embedding", Dimensions = 2 };
        var live = await record.GenerateAsync(["first embedding-credential-123", "second"], options, token);
        Assert.Equal("embedding-credential-456", live.AdditionalProperties!["label"]);
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain("embedding-credential-123", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("embedding-credential-456", disk, StringComparison.Ordinal);

        using var replay = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new SyntheticEmbedding(offline: true))
            .UseReprise(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Redaction = redaction }).Build();
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.GenerateAsync(["second", "first embedding-credential-789"], options, token));
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.GenerateAsync(["first embedding-credential-789", "second"],
            new EmbeddingGenerationOptions { ModelId = "synthetic-embedding", Dimensions = 3 }, token));
        var result = await replay.GenerateAsync(["first embedding-credential-789", "second"], options, token);
        Assert.Collection(result, first => Assert.Equal([0.25f, -0.5f], first.Vector.ToArray()),
            second => Assert.Equal([1f, 2f], second.Vector.ToArray()));
        Assert.Equal("synthetic-embedding", result[0].ModelId);
        Assert.Equal(3, result.Usage?.InputTokenCount);
        Assert.Equal("[REDACTED]", result.AdditionalProperties!["label"]?.ToString());
        AssertUsage(cassette.Pathname, "synthetic-embedding\t3\t0\t3");
    }

    [Fact]
    public async Task MatchesProviderOptionsAndToolDeclarations()
    {
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        ChatMessage[] messages = [new(ChatRole.User, "find inventory")];
        var endpoint = "https://example.test/tool?api_key=";
        const string responseText = "tool response";
        using var record = new ChatClientBuilder(new DelegateChat(options =>
        {
            Assert.Equal("synthetic-private-header", Assert.IsType<HostedMcpServerTool>(options.Tools![1]).Headers!["Authorization"]);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new TextContent(responseText), new FunctionCallContent("call-test", "lookup", new Dictionary<string, object?> { ["code"] = "LAB" })]));
        })).UseReprise(cassette.Pathname, Options(RepriseMode.Record)).Build();
        await record.GetResponseAsync(messages, Request("string", "one", "stable"), token);

        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain("synthetic-private-header", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-endpoint-key-one", disk, StringComparison.Ordinal);
        using var replay = new ChatClientBuilder(new SyntheticChat(offline: true))
            .UseReprise(cassette.Pathname, Options(RepriseMode.Replay)).Build();
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.GetResponseAsync(messages, Request("number", "two", "stable"), token));
        await Assert.ThrowsAsync<CassetteMissException>(() => replay.GetResponseAsync(messages, Request("string", "two", "changed"), token));
        var response = await replay.GetResponseAsync(messages, Request("string", "two", "stable"), token);
        Assert.Equal(responseText, response.Text);
        var call = Assert.IsType<FunctionCallContent>(response.Messages[0].Contents[1]);
        Assert.Equal("lookup", call.Name);
        Assert.Equal("LAB", Assert.IsType<JsonElement>(call.Arguments!["code"]).GetString());

        // The tool declaration JSON schema is a functional option, while OpenAI's user field
        // identifies an end user and the MCP transport authorization is a credential.
        // https://platform.openai.com/docs/api-reference/chat/create
        ChatOptions Request(string schemaType, string user, string stable) => new()
        {
            Tools =
            [
                new SyntheticFunction(JsonElement.Parse("{\"type\":\"" + schemaType + "\"}")),
                new HostedMcpServerTool("synthetic", endpoint + "synthetic-endpoint-key-" + user)
                {
                    Headers = new Dictionary<string, string> { ["Authorization"] = "synthetic-private-header" },
                },
            ],
            AdditionalProperties = new() { ["user"] = user, ["stable"] = stable },
        };
        static RepriseOptions Options(RepriseMode mode) => new() { Mode = mode, Profile = ProviderProfile.OpenAI };
    }

    private static void AssertUsage(string path, string expected)
    {
        string directory = Path.GetDirectoryName(path)!;
        string prices = Path.Combine(directory, "prices.json");
        File.WriteAllText(prices, "{}");
        using var report = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, Reprise.Cli.CliApplication.Run(["stats", directory, "--prices", prices], report, error));
        Assert.Contains(expected, report.ToString(), StringComparison.Ordinal);
    }

    private static ChatMessage[] Messages(string text, string credential) => [new(ChatRole.User, text + " " + credential)];
    private static ChatOptions ChatOptions(string value) => new() { AdditionalProperties = new() { ["private"] = "private-" + value } };
    private static UsageDetails Usage() => new() { InputTokenCount = 11, OutputTokenCount = 7, TotalTokenCount = 18 };

    private sealed class SyntheticChat(bool offline = false, string? streamCredential = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Assert.False(offline);
            cancellationToken.ThrowIfCancellationRequested();
            string credential = Assert.Single(messages).Text.Split(' ')[1];
            Assert.Equal("private-first", options!.AdditionalProperties!["private"]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "reply " + credential))
            {
                FinishReason = ChatFinishReason.Stop,
                ModelId = "synthetic-chat",
                Usage = Usage(),
                RawRepresentation = "unconfigured-raw-metadata",
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Assert.False(offline);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "one")
            {
                ModelId = "synthetic-chat",
                Contents = [new TextContent("one"), new UsageContent(new UsageDetails { InputTokenCount = 11, TotalTokenCount = 11 })],
            };
            yield return new ChatResponseUpdate(ChatRole.Assistant, streamCredential is null ? " two" : " two " + streamCredential)
            {
                FinishReason = ChatFinishReason.Stop,
                AdditionalProperties = new() { ["private"] = "private-stream-value" },
            };
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { OutputTokenCount = 7 })] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SyntheticFunction(JsonElement schema) : AIFunctionDeclaration
    {
        public override string Name => "lookup";
        public override JsonElement JsonSchema => schema;
    }

    private sealed class DelegateChat(Func<ChatOptions, ChatResponse> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(respond(options!));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected streaming request.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SyntheticEmbedding(bool offline = false) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private static readonly float[] FirstVector = [0.25f, -0.5f];
        private static readonly float[] SecondVector = [1f, 2f];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Assert.False(offline);
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(["first embedding-credential-123", "second"], values);
            Assert.Equal(2, options?.Dimensions);
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                [new(FirstVector) { ModelId = "synthetic-embedding" }, new(SecondVector)])
            {
                Usage = new() { InputTokenCount = 3, TotalTokenCount = 3 },
                AdditionalProperties = new() { ["label"] = "embedding-credential-456" },
            });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
