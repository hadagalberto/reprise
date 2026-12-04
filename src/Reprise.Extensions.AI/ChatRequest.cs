using Microsoft.Extensions.AI;

namespace Reprise.Extensions.AI;

// ChatOptions omits tools from its JSON contract. Include their declarations without executable delegates.
internal sealed record ChatRequest(ChatMessage[] Messages, ChatOptions? Options, ChatRequest.ToolDeclaration[]? Tools)
{
    public static ChatRequest Capture(ChatMessage[] messages, ChatOptions? options, CassetteProtection protection) =>
        new(messages, options, options?.Tools?.Select(tool => ToolDeclaration.Capture(tool, protection)).ToArray());

    internal sealed record ToolDeclaration(string? Kind, string Name, string Description,
        IReadOnlyDictionary<string, object?> AdditionalProperties, object? Configuration)
    {
        public static ToolDeclaration Capture(AITool tool, CassetteProtection protection)
        {
            object? configuration = tool switch
            {
                AIFunctionDeclaration function => new { function.JsonSchema, function.ReturnJsonSchema },
                HostedMcpServerTool mcp => new
                {
                    mcp.ServerName,
                    ServerAddress = Uri.TryCreate(mcp.ServerAddress, UriKind.Absolute, out var address) ? protection.Url(address) : null,
                    mcp.ServerDescription,
                    mcp.AllowedTools,
                    ApprovalMode = mcp.ApprovalMode is { } mode ? new { Kind = mode.GetType().Name, Options = (object)mode } : null,
                    Headers = mcp.Headers is { } headers
                        ? protection.ProtectHeaders(headers.ToDictionary(header => header.Key, header => new[] { header.Value }, StringComparer.Ordinal))
                        : null,
                },
                HostedCodeInterpreterTool interpreter => new { interpreter.Inputs },
                HostedFileSearchTool search => new { search.Inputs, search.MaximumResultCount },
                HostedImageGenerationTool image => new { image.Options },
                _ => null,
            };
            string? kind = tool is AIFunctionDeclaration ? "function" : tool.GetType().FullName;
            return new ToolDeclaration(kind, tool.Name, tool.Description, tool.AdditionalProperties, configuration);
        }
    }
}
