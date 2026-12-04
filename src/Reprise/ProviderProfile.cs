namespace Reprise;

/// <summary>Chooses provider-specific matching rules for documented HTTP operations.</summary>
public enum ProviderProfile
{
    /// <summary>Apply ordinary HTTP and JSON matching.</summary>
    None,

    /// <summary>Match OpenAI Chat Completions, Responses and Embeddings requests.</summary>
    OpenAI,

    /// <summary>Match Azure OpenAI deployment and v1 requests.</summary>
    AzureOpenAI,

    /// <summary>Match Anthropic Messages requests.</summary>
    Anthropic,

    /// <summary>Match Gemini generateContent and streamGenerateContent requests.</summary>
    Gemini,

    /// <summary>Match native Ollama chat and generate requests.</summary>
    Ollama,

    /// <summary>Match the OpenAI HTTP contract at a compatible server.</summary>
    OpenAICompatible,
}

internal static class ProviderMatching
{
    // https://platform.openai.com/docs/api-reference/chat/create
    // https://platform.openai.com/docs/api-reference/responses/create
    // https://platform.openai.com/docs/api-reference/embeddings/create
    private static readonly string[] OpenAIChat = ["user", "safety_identifier", "metadata", "stream_options"];
    private static readonly string[] OpenAIResponses = ["user", "safety_identifier", "metadata"];
    private static readonly string[] OpenAIEmbeddings = ["user"];
    // https://platform.claude.com/docs/en/api/messages/create
    private static readonly string[] AnthropicMetadata = ["user_id"];
    // https://ai.google.dev/api/generate-content
    // https://cloud.google.com/vertex-ai/generative-ai/docs/reference/rest/v1/projects.locations.publishers.models/generateContent
    private static readonly string[] GeminiLabels = ["labels"];

    public static bool IsChatCompletion(ProviderProfile profile, string method, Uri url) =>
        method == "POST" &&
        profile is ProviderProfile.OpenAI or ProviderProfile.AzureOpenAI or ProviderProfile.OpenAICompatible &&
        url.AbsolutePath.TrimEnd('/').EndsWith("/chat/completions", StringComparison.Ordinal);

    public static (string[] Fields, string? Container) Ignored(ProviderProfile profile, RequestSnapshot request)
    {
        if (request.Method != "POST")
        {
            return ([], null);
        }

        string path = request.Url.AbsolutePath.TrimEnd('/');
        if (request.Url.Scheme == "reprise-ai")
        {
            return (profile, path) switch
            {
                (ProviderProfile.OpenAI or ProviderProfile.AzureOpenAI or ProviderProfile.OpenAICompatible, "/chat" or "/chat-stream") =>
                    (OpenAIChat, null),
                (ProviderProfile.OpenAI or ProviderProfile.AzureOpenAI or ProviderProfile.OpenAICompatible, "/embeddings") =>
                    (OpenAIEmbeddings, null),
                (ProviderProfile.Anthropic, "/chat" or "/chat-stream") => (AnthropicMetadata, "metadata"),
                (ProviderProfile.Gemini, "/chat" or "/chat-stream") => (GeminiLabels, null),
                _ => ([], null),
            };
        }
        switch (profile)
        {
            // https://learn.microsoft.com/en-us/azure/foundry/openai/latest
            // https://docs.ollama.com/api/openai-compatibility
            case ProviderProfile.OpenAI or ProviderProfile.AzureOpenAI or ProviderProfile.OpenAICompatible:
                if (IsChatCompletion(profile, request.Method, request.Url))
                {
                    return (OpenAIChat, null);
                }
                if (path.EndsWith("/responses", StringComparison.Ordinal))
                {
                    return (OpenAIResponses, null);
                }
                if (path.EndsWith("/embeddings", StringComparison.Ordinal))
                {
                    return (OpenAIEmbeddings, null);
                }
                break;
            case ProviderProfile.Anthropic when path.EndsWith("/messages", StringComparison.Ordinal):
                return (AnthropicMetadata, "metadata");
            case ProviderProfile.Gemini when path.Contains("/projects/", StringComparison.Ordinal) &&
                (path.EndsWith(":generateContent", StringComparison.Ordinal) ||
                    path.EndsWith(":streamGenerateContent", StringComparison.Ordinal)):
                return (GeminiLabels, null);
        }

        // Ollama documents functional options such as seed, keep_alive and stream.
        // https://docs.ollama.com/api/chat
        // https://docs.ollama.com/api/generate
        return ([], null);
    }
}
