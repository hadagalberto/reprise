using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OllamaSharp.Models;
using OpenAI;
using OpenAI.Responses;
using Xunit;
using AnthropicMessage = Anthropic.Models.Messages.Message;
using OpenAIChat = OpenAI.Chat;
using GoogleTypes = Google.GenAI.Types;
using OllamaChat = OllamaSharp.Models.Chat;

namespace Reprise.Tests;

public sealed class SdkInteropTests
{
    private const string Model = "synthetic-model";
    private const string Prompt = "Check sample";
    private const string ToolName = "lookup";
    private const string Parameters = """{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]}""";
    private static readonly float[] Vector = [0.25f, -0.5f, 1f];

    // Expected observations are derived from the literals and provider references in
    // ProviderFixtures.cs. Assert them in both runs so identical SDK failures can't pass.
    [Theory]
    [InlineData("OpenAI Chat", ProviderProfile.OpenAI, false, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Chat", ProviderProfile.OpenAI, true, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Chat", ProviderProfile.AzureOpenAI, false, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Chat", ProviderProfile.AzureOpenAI, true, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Chat", ProviderProfile.OpenAICompatible, false, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Chat", ProviderProfile.OpenAICompatible, true, "ToolCalls", "call_synthetic")]
    [InlineData("OpenAI Responses", ProviderProfile.OpenAI, false, "Completed", "call_synthetic")]
    [InlineData("OpenAI Responses", ProviderProfile.OpenAI, true, "Completed", "call_synthetic")]
    [InlineData("Microsoft.Extensions.AI", ProviderProfile.OpenAI, false, "tool_calls", "call_synthetic")]
    [InlineData("Microsoft.Extensions.AI", ProviderProfile.OpenAI, true, "tool_calls", "call_synthetic")]
    [InlineData("Anthropic", ProviderProfile.Anthropic, false, "tool_use", "toolu_synthetic")]
    [InlineData("Anthropic", ProviderProfile.Anthropic, true, "tool_use", "toolu_synthetic")]
    [InlineData("Gemini", ProviderProfile.Gemini, false, "STOP", "")]
    [InlineData("Gemini", ProviderProfile.Gemini, true, "STOP", "")]
    [InlineData("Ollama Chat", ProviderProfile.Ollama, false, "stop", "")]
    [InlineData("Ollama Chat", ProviderProfile.Ollama, true, "stop", "")]
    [InlineData("Ollama Generate", ProviderProfile.Ollama, false, "stop", "")]
    [InlineData("Ollama Generate", ProviderProfile.Ollama, true, "stop", "")]
    public async Task SdkRecordsThenReplaysWithNoTransport(string sdk, ProviderProfile profile, bool streaming, string finish, string id)
    {
        bool usesTool = sdk != "Ollama Generate";
        var expected = new Observation("Checking", usesTool ? ToolName : "", id, usesTool ? "LAB" : "", 11, 7, finish);
        await RecordReplay(profile, streaming ? (profile == ProviderProfile.Ollama ? "ndjson" : "sse") : "json", expected,
            (client, credential, token) => sdk switch
            {
                "OpenAI Chat" => ReadChat(ChatClient(client, credential, profile), streaming, token),
                "OpenAI Responses" => ReadResponses(client, credential, streaming, token),
                "Microsoft.Extensions.AI" => ReadExtensions(ChatClient(client, credential, profile), streaming, token),
                "Anthropic" => ReadAnthropic(client, credential, streaming, token),
                "Gemini" => ReadGemini(client, credential, streaming, token),
                "Ollama Chat" => ReadOllamaChat(client, streaming, token),
                "Ollama Generate" => ReadOllamaGenerate(client, streaming, token),
                _ => throw new ArgumentOutOfRangeException(nameof(sdk)),
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmbeddingsRoundTrip(bool useExtensions) =>
        RecordReplay(ProviderProfile.OpenAI, "json", "0.25,-0.5,1:3", async (client, credential, token) =>
        {
            var oracle = new OpenAIClient(new ApiKeyCredential(credential), OpenAIOptions(client, ProviderProfile.OpenAI))
                .GetEmbeddingClient(Model);
            ReadOnlyMemory<float> values;
            long? usage;
            if (useExtensions)
            {
                using var generator = oracle.AsIEmbeddingGenerator();
                var result = await generator.GenerateAsync([Prompt], cancellationToken: token);
                values = Assert.Single(result).Vector;
                usage = result.Usage?.InputTokenCount;
            }
            else
            {
                var result = (await oracle.GenerateEmbeddingsAsync([Prompt], cancellationToken: token)).Value;
                values = Assert.Single(result).ToFloats();
                usage = result.Usage.InputTokenCount;
            }
            Assert.Equal(Vector, values.ToArray());
            return FormattableString.Invariant($"{values.Span[0]},{values.Span[1]},{values.Span[2]}:{usage}");
        });

    private static async Task RecordReplay<T>(ProviderProfile profile, string kind, T expected,
        Func<HttpClient, string, CancellationToken, Task<T>> invoke)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var cassette = new TestCassette();
        string recordCredential = "synthetic-" + "record-credential";
        Uri address;
        T recorded;
        await using (var server = await LoopbackProvider.StartAsync(token))
        {
            address = server.Address;
            using var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Profile = profile })
            {
                InnerHandler = new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(5),
                    ConnectCallback = (context, ct) => ConnectLoopback(context, address.Port, ct),
                },
            })
            { BaseAddress = address };
            recorded = await invoke(record, recordCredential, token);
            Assert.Equal(expected, recorded);
            Assert.Equal(1, server.Exchanges);
        }

        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        Assert.DoesNotContain(recordCredential, disk, StringComparison.Ordinal);
        var entry = Assert.Single(JsonElement.Parse(disk).GetProperty("exchanges").EnumerateArray());
        Assert.Equal(kind, entry.GetProperty("response").GetProperty("body").GetProperty("kind").GetString());
        if (kind == "sse" && profile == ProviderProfile.Gemini)
        {
            // LoopbackProvider frames Gemini events with CRLF. The cassette keeps the wire delimiters.
            foreach (var frame in entry.GetProperty("response").GetProperty("body").GetProperty("sse").EnumerateArray())
            {
                Assert.EndsWith("\r\n\r\n", frame.GetProperty("wire").GetString(), StringComparison.Ordinal);
            }
        }
        using var replayHandler = new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Profile = profile });
        using var replay = new HttpClient(replayHandler, disposeHandler: false) { BaseAddress = address };
        Assert.Null(replayHandler.InnerHandler);
        T replayed = await invoke(replay, "synthetic-" + "replay-credential", token);
        Assert.Null(replayHandler.InnerHandler);
        Assert.Equal(expected, replayed);
        Assert.Equal(recorded, replayed);
    }

    private static async ValueTask<Stream> ConnectLoopback(SocketsHttpConnectionContext context, int port, CancellationToken token)
    {
        Assert.Equal(IPAddress.Loopback.ToString(), context.DnsEndPoint.Host);
        Assert.Equal(port, context.DnsEndPoint.Port);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static OpenAIClientOptions OpenAIOptions(HttpClient client, ProviderProfile profile)
    {
        string route = profile switch
        {
            ProviderProfile.AzureOpenAI => "openai/v1",
            ProviderProfile.OpenAICompatible => "compatible",
            _ => "v1",
        };
        return new OpenAIClientOptions
        {
            Endpoint = new Uri(client.BaseAddress!, route),
            Transport = new HttpClientPipelineTransport(client),
            RetryPolicy = new ClientRetryPolicy(0),
        };
    }

    private static OpenAIChat.ChatClient ChatClient(HttpClient client, string credential, ProviderProfile profile) =>
        new(Model, new ApiKeyCredential(credential), OpenAIOptions(client, profile));

    private static async Task<Observation> ReadChat(OpenAIChat.ChatClient client, bool streaming, CancellationToken token)
    {
        OpenAIChat.ChatMessage[] messages = [new OpenAIChat.UserChatMessage(Prompt)];
        var options = new OpenAIChat.ChatCompletionOptions
        {
            Tools = { OpenAIChat.ChatTool.CreateFunctionTool(ToolName, "Look up a sample.", BinaryData.FromString(Parameters)) },
        };
        if (!streaming)
        {
            var reply = (await client.CompleteChatAsync(messages, options, token)).Value;
            var tool = Assert.Single(reply.ToolCalls);
            return new Observation(Assert.Single(reply.Content).Text, tool.FunctionName, tool.Id,
                Code(tool.FunctionArguments.ToString()), reply.Usage.InputTokenCount, reply.Usage.OutputTokenCount, reply.FinishReason.ToString());
        }

        var text = new StringBuilder();
        var arguments = new StringBuilder();
        string name = "", id = "";
        OpenAIChat.ChatFinishReason? finish = null;
        OpenAIChat.ChatTokenUsage? usage = null;
        await foreach (var update in client.CompleteChatStreamingAsync(messages, options, token))
        {
            foreach (var content in update.ContentUpdate)
            {
                text.Append(content.Text);
            }
            foreach (var tool in update.ToolCallUpdates)
            {
                Assert.Equal(0, tool.Index);
                name = tool.FunctionName ?? name;
                id = tool.ToolCallId ?? id;
                arguments.Append(tool.FunctionArgumentsUpdate?.ToString());
            }
            finish = update.FinishReason ?? finish;
            usage = update.Usage ?? usage;
        }
        return new Observation(text.ToString(), name, id, Code(arguments.ToString()), usage?.InputTokenCount, usage?.OutputTokenCount, finish.ToString());
    }

    private static async Task<Observation> ReadExtensions(OpenAIChat.ChatClient client, bool streaming, CancellationToken token)
    {
        using var adapted = client.AsIChatClient();
        ChatMessage[] messages = [new(ChatRole.User, Prompt)];
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(static (string code) => code, ToolName)] };
        ChatResponse response;
        if (streaming)
        {
            response = await adapted.GetStreamingResponseAsync(messages, options, token).ToChatResponseAsync(token);
        }
        else
        {
            response = await adapted.GetResponseAsync(messages, options, token);
        }
        var tool = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        return new Observation(response.Text, tool.Name, tool.CallId, tool.Arguments!["code"]!.ToString()!,
            response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.FinishReason.ToString());
    }

    private static async Task<Observation> ReadAnthropic(HttpClient transport, string credential, bool streaming, CancellationToken token)
    {
        var client = new AnthropicClient(new ClientOptions
        {
            BaseUrl = transport.BaseAddress!.AbsoluteUri,
            HttpClient = transport,
            ApiKey = credential,
            MaxRetries = 0,
        });
        var request = new MessageCreateParams
        {
            Model = Model,
            MaxTokens = 64,
            Messages = [new UserMessageParam(Prompt)],
            Tools = [new Tool
            {
                Name = ToolName,
                InputSchema = new() { Properties = new Dictionary<string, JsonElement> { ["code"] = JsonElement.Parse("""{"type":"string"}""") } },
            }],
        };
        AnthropicMessage message = streaming
            ? await client.Messages.CreateStreaming(request, token).Aggregate()
            : await client.Messages.Create(request, token);
        Assert.Equal(2, message.Content.Count);
        var text = message.Content[0].Value as TextBlock;
        var tool = Assert.IsType<ToolUseBlock>(message.Content[1].Value);
        return new Observation(Assert.IsType<TextBlock>(text).Text, tool.Name, tool.ID, tool.Input!["code"].GetString()!,
            message.Usage.InputTokens, message.Usage.OutputTokens, message.StopReason?.ToString().Trim('"'));
    }

    private static async Task<Observation> ReadGemini(HttpClient transport, string credential, bool streaming, CancellationToken token)
    {
        using var client = new Google.GenAI.Client(vertexAI: false, apiKey: credential,
            httpOptions: new GoogleTypes.HttpOptions { BaseUrl = transport.BaseAddress!.GetLeftPart(UriPartial.Authority), ApiVersion = "v1beta" },
            clientOptions: new GoogleTypes.ClientOptions { HttpClientFactory = () => transport });
        var options = new GoogleTypes.GenerateContentConfig
        {
            Tools = [new GoogleTypes.Tool
            {
                FunctionDeclarations = [new() { Name = ToolName, ParametersJsonSchema = JsonElement.Parse(Parameters) }],
            }],
        };
        var text = new StringBuilder();
        GoogleTypes.FunctionCall? call = null;
        GoogleTypes.GenerateContentResponseUsageMetadata? usage = null;
        GoogleTypes.FinishReason? finish = null;
        if (streaming)
        {
            await foreach (var result in client.Models.GenerateContentStreamAsync(Model, Prompt, options, token))
            {
                Read(result);
            }
        }
        else
        {
            Read(await client.Models.GenerateContentAsync(Model, Prompt, options, token));
        }
        var tool = Assert.IsType<GoogleTypes.FunctionCall>(call);
        return new Observation(text.ToString(), tool.Name!, tool.Id ?? "", tool.Args!["code"]!.ToString()!,
            usage?.PromptTokenCount, usage?.CandidatesTokenCount, finish.ToString());

        void Read(GoogleTypes.GenerateContentResponse result)
        {
            var candidate = Assert.Single(result.Candidates!);
            foreach (var part in candidate.Content!.Parts!)
            {
                text.Append(part.Text);
                call = part.FunctionCall ?? call;
            }
            usage = result.UsageMetadata ?? usage;
            finish = candidate.FinishReason ?? finish;
        }
    }

    private static async Task<Observation> ReadOllamaChat(HttpClient transport, bool streaming, CancellationToken token)
    {
        using var client = new OllamaApiClient(transport, Model);
        var request = new OllamaChat.ChatRequest
        {
            Stream = streaming,
            Messages = [new(OllamaChat.ChatRole.User, Prompt)],
            Tools = [new OllamaChat.Tool { Type = "function", Function = new() { Name = ToolName } }],
        };
        var text = new StringBuilder();
        OllamaChat.Message.ToolCall? call = null;
        OllamaChat.ChatDoneResponseStream? done = null;
        await foreach (var result in client.ChatAsync(request, token))
        {
            Assert.NotNull(result);
            text.Append(result.Message.Content);
            if (result.Message.ToolCalls?.Any() == true)
            {
                call = Assert.Single(result.Message.ToolCalls);
            }
            done = result as OllamaChat.ChatDoneResponseStream ?? done;
        }
        var tool = Assert.IsType<OllamaChat.Message.ToolCall>(call);
        return new Observation(text.ToString(), tool.Function!.Name!, tool.Id ?? "", tool.Function.Arguments!["code"]!.ToString()!,
            done?.PromptEvalCount, done?.EvalCount, done?.DoneReason);
    }

    private static async Task<Observation> ReadOllamaGenerate(HttpClient transport, bool streaming, CancellationToken token)
    {
        using var client = new OllamaApiClient(transport, Model);
        var request = new GenerateRequest { Stream = streaming, Prompt = Prompt };
        var text = new StringBuilder();
        GenerateDoneResponseStream? done = null;
        await foreach (var result in client.GenerateAsync(request, token))
        {
            Assert.NotNull(result);
            text.Append(result.Response);
            done = result as GenerateDoneResponseStream ?? done;
        }
        return new Observation(text.ToString(), "", "", "", done?.PromptEvalCount, done?.EvalCount, done?.DoneReason);
    }

    // The pinned OpenAI SDK marks its typed Responses API as experimental.
#pragma warning disable OPENAI001
    private static async Task<Observation> ReadResponses(HttpClient transport, string credential, bool streaming, CancellationToken token)
    {
        var client = new OpenAIClient(new ApiKeyCredential(credential), OpenAIOptions(transport, ProviderProfile.OpenAI)).GetResponsesClient();
        var options = new CreateResponseOptions
        {
            Model = Model,
            StreamingEnabled = streaming,
            InputItems = { ResponseItem.CreateUserMessageItem(Prompt) },
            Tools = { ResponseTool.CreateFunctionTool(ToolName, BinaryData.FromString(Parameters), true, "Look up a sample.") },
        };
        if (!streaming)
        {
            var result = (await client.CreateResponseAsync(options, token)).Value;
            var tool = Assert.Single(result.OutputItems.OfType<FunctionCallResponseItem>());
            return new Observation(result.GetOutputText(), tool.FunctionName, tool.CallId, Code(tool.FunctionArguments.ToString()),
                result.Usage?.InputTokenCount, result.Usage?.OutputTokenCount, result.Status.ToString());
        }

        var text = new StringBuilder();
        var args = new StringBuilder();
        ResponseResult? completed = null;
        await foreach (var update in await client.CreateResponseStreamingAsync(options, token))
        {
            switch (update)
            {
                case StreamingResponseOutputTextDeltaUpdate delta:
                    text.Append(delta.Delta);
                    break;
                case StreamingResponseFunctionCallArgumentsDeltaUpdate delta:
                    args.Append(delta.Delta);
                    break;
                case StreamingResponseCompletedUpdate final:
                    completed = final.Response;
                    break;
            }
        }
        Assert.NotNull(completed);
        var streamedTool = Assert.Single(completed.OutputItems.OfType<FunctionCallResponseItem>());
        return new Observation(text.ToString(), streamedTool.FunctionName, streamedTool.CallId, Code(args.ToString()),
            completed.Usage?.InputTokenCount, completed.Usage?.OutputTokenCount, completed.Status.ToString());
    }
#pragma warning restore OPENAI001

    private static string Code(string json) => JsonElement.Parse(json).GetProperty("code").GetString()!;

    private sealed record Observation(string Text, string Tool, string CallId, string Code, long? Input, long? Output, string? Finish);
}
