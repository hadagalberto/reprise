using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reprise.Tests;

internal sealed class LoopbackProvider : IAsyncDisposable
{
    private readonly WebApplication application;
    private int exchanges;

    private LoopbackProvider()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxRequestBodySize = 128 * 1024;
        });
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));
        application = builder.Build();
        application.Run(RespondAsync);
    }

    public Uri Address => new(application.Urls.Single());
    public int Exchanges => Volatile.Read(ref exchanges);

    public static async Task<LoopbackProvider> StartAsync(CancellationToken cancellationToken)
    {
        var provider = new LoopbackProvider();
        try
        {
            await provider.application.StartAsync(cancellationToken);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await application.DisposeAsync();

    private async Task RespondAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var token = context.RequestAborted;
        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: token);
        var body = document.RootElement;
        string? path = context.Request.Path.Value;
        bool streaming = body.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        if (path?.EndsWith(":streamGenerateContent", StringComparison.Ordinal) == true)
        {
            streaming = context.Request.Query["alt"] == "sse";
        }

        (string Json, string[] Stream, string Input, bool UsesTools, bool Ndjson)? route = path switch
        {
            "/v1/chat/completions" or "/openai/v1/chat/completions" or "/compatible/chat/completions" =>
                (ProviderFixtures.Chat, ProviderFixtures.ChatStream, "messages", true, false),
            "/v1/responses" => (ProviderFixtures.Response, ProviderFixtures.ResponseStream, "input", true, false),
            "/v1/embeddings" => (ProviderFixtures.Embeddings, [], "input", false, false),
            "/v1/messages" => (ProviderFixtures.Anthropic, ProviderFixtures.AnthropicStream, "messages", true, false),
            "/v1beta/models/synthetic-model:generateContent" or "/v1beta/models/synthetic-model:streamGenerateContent" =>
                (ProviderFixtures.Gemini, ProviderFixtures.GeminiStream, "contents", true, false),
            "/api/chat" => (ProviderFixtures.OllamaChat, ProviderFixtures.OllamaChatStream, "messages", true, true),
            "/api/generate" => (ProviderFixtures.OllamaGenerate, ProviderFixtures.OllamaGenerateStream, "prompt", false, true),
            _ => null,
        };

        if (route is not { } fixture)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = new { message = "Unknown fixture route " + path } }, token);
            return;
        }
        if (!body.TryGetProperty(fixture.Input, out var input) || !input.GetRawText().Contains("Check sample", StringComparison.Ordinal) ||
            (fixture.UsesTools && (!body.TryGetProperty("tools", out var tools) ||
                !tools.GetRawText().Contains("\"lookup\"", StringComparison.Ordinal))) || (streaming && fixture.Stream.Length == 0))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        Interlocked.Increment(ref exchanges);
        if (!streaming)
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(fixture.Json, token);
            return;
        }

        context.Response.ContentType = fixture.Ndjson ? "application/x-ndjson" : "text/event-stream";
        bool gemini = path!.EndsWith(":streamGenerateContent", StringComparison.Ordinal);
        string delimiter = fixture.Ndjson ? "\n" : gemini ? "\r\n\r\n" : "\n\n";
        foreach (string part in fixture.Stream)
        {
            await context.Response.WriteAsync(part + delimiter, token);
            await context.Response.Body.FlushAsync(token);
        }
    }
}
