namespace Reprise.Tests;

// The payloads are hand-written from the cited API schemas. All IDs, model inputs,
// output text, usage counts and tool arguments are synthetic.
internal static class ProviderFixtures
{
    // https://platform.openai.com/docs/api-reference/chat/create
    // https://learn.microsoft.com/en-us/azure/foundry/openai/latest
    // https://docs.ollama.com/api/openai-compatibility
    public const string Chat = """
        {"id":"chatcmpl_synthetic","object":"chat.completion","created":1700000000,"model":"synthetic-model","choices":[{"index":0,"message":{"role":"assistant","content":"Checking","tool_calls":[{"id":"call_synthetic","type":"function","function":{"name":"lookup","arguments":"{\"code\":\"LAB\"}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}
        """;

    public static readonly string[] ChatStream =
    [
        """data: {"id":"chatcmpl_synthetic","object":"chat.completion.chunk","created":1700000000,"model":"synthetic-model","choices":[{"index":0,"delta":{"role":"assistant","content":"Check"},"finish_reason":null}],"usage":null}""",
        """data: {"id":"chatcmpl_synthetic","object":"chat.completion.chunk","created":1700000000,"model":"synthetic-model","choices":[{"index":0,"delta":{"content":"ing","tool_calls":[{"index":0,"id":"call_synthetic","type":"function","function":{"name":"lookup","arguments":"{\"code\":"}}]},"finish_reason":null}],"usage":null}""",
        """data: {"id":"chatcmpl_synthetic","object":"chat.completion.chunk","created":1700000000,"model":"synthetic-model","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"LAB\"}"}}]},"finish_reason":null}],"usage":null}""",
        """data: {"id":"chatcmpl_synthetic","object":"chat.completion.chunk","created":1700000000,"model":"synthetic-model","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":null}""",
        """data: {"id":"chatcmpl_synthetic","object":"chat.completion.chunk","created":1700000000,"model":"synthetic-model","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}""",
        "data: [DONE]",
    ];

    // https://platform.openai.com/docs/api-reference/responses/create
    // https://developers.openai.com/api/reference/resources/responses/streaming-events
    // The text delta and done events carry a required logprobs list, and response.in_progress
    // follows response.created: https://github.com/openai/openai-python/tree/main/src/openai/types/responses
    private const string OutputMessage = """
        {"type":"message","id":"msg_synthetic","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Checking","annotations":[]}]}
        """;
    private const string FunctionCall = """
        {"type":"function_call","id":"fc_synthetic","call_id":"call_synthetic","name":"lookup","arguments":"{\"code\":\"LAB\"}","status":"completed"}
        """;
    private const string ResponseFields = """
        "id":"resp_synthetic","object":"response","created_at":1700000000,"model":"synthetic-model","error":null,"incomplete_details":null,"instructions":null,"parallel_tool_calls":true,"previous_response_id":null,"store":false,"temperature":1,"text":{"format":{"type":"text"}},"tool_choice":"auto","tools":[],"top_p":1,"truncation":"disabled","metadata":{}
        """;
    public const string Response = "{" + ResponseFields + """
        ,"status":"completed","usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":0},"output_tokens":7,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":18},"output":[
        """ + OutputMessage + "," + FunctionCall + "]}";
    private const string InitialResponse = "{" + ResponseFields + ""","status":"in_progress","usage":null,"output":[]}""";
    public static readonly string[] ResponseStream =
    [
        Event("response.created", $$"""{"type":"response.created","sequence_number":0,"response":{{InitialResponse}}}"""),
        Event("response.in_progress", $$"""{"type":"response.in_progress","sequence_number":1,"response":{{InitialResponse}}}"""),
        Event("response.output_item.added", """{"type":"response.output_item.added","sequence_number":2,"output_index":0,"item":{"type":"message","id":"msg_synthetic","status":"in_progress","role":"assistant","content":[]}}"""),
        Event("response.content_part.added", """{"type":"response.content_part.added","sequence_number":3,"item_id":"msg_synthetic","output_index":0,"content_index":0,"part":{"type":"output_text","text":"","annotations":[]}}"""),
        Event("response.output_text.delta", """{"type":"response.output_text.delta","sequence_number":4,"item_id":"msg_synthetic","output_index":0,"content_index":0,"delta":"Check","logprobs":[]}"""),
        Event("response.output_text.delta", """{"type":"response.output_text.delta","sequence_number":5,"item_id":"msg_synthetic","output_index":0,"content_index":0,"delta":"ing","logprobs":[]}"""),
        Event("response.output_text.done", """{"type":"response.output_text.done","sequence_number":6,"item_id":"msg_synthetic","output_index":0,"content_index":0,"text":"Checking","logprobs":[]}"""),
        Event("response.content_part.done", """{"type":"response.content_part.done","sequence_number":7,"item_id":"msg_synthetic","output_index":0,"content_index":0,"part":{"type":"output_text","text":"Checking","annotations":[]}}"""),
        Event("response.output_item.done", $$"""{"type":"response.output_item.done","sequence_number":8,"output_index":0,"item":{{OutputMessage}}}"""),
        Event("response.output_item.added", """{"type":"response.output_item.added","sequence_number":9,"output_index":1,"item":{"type":"function_call","id":"fc_synthetic","call_id":"call_synthetic","name":"lookup","arguments":"","status":"in_progress"}}"""),
        Event("response.function_call_arguments.delta", """{"type":"response.function_call_arguments.delta","sequence_number":10,"item_id":"fc_synthetic","output_index":1,"delta":"{\"code\":"}"""),
        Event("response.function_call_arguments.delta", """{"type":"response.function_call_arguments.delta","sequence_number":11,"item_id":"fc_synthetic","output_index":1,"delta":"\"LAB\"}"}"""),
        Event("response.function_call_arguments.done", """{"type":"response.function_call_arguments.done","sequence_number":12,"item_id":"fc_synthetic","output_index":1,"arguments":"{\"code\":\"LAB\"}","name":"lookup"}"""),
        Event("response.output_item.done", $$"""{"type":"response.output_item.done","sequence_number":13,"output_index":1,"item":{{FunctionCall}}}"""),
        Event("response.completed", $$"""{"type":"response.completed","sequence_number":14,"response":{{Response}}}"""),
    ];

    // https://platform.openai.com/docs/api-reference/embeddings/create
    public const string Embeddings = """
        {"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.25,-0.5,1.0]}],"model":"synthetic-model","usage":{"prompt_tokens":3,"total_tokens":3}}
        """;

    // https://platform.claude.com/docs/en/api/messages/create
    // https://platform.claude.com/docs/en/build-with-claude/streaming
    public const string Anthropic = """
        {"id":"msg_synthetic","type":"message","role":"assistant","model":"synthetic-model","content":[{"type":"text","text":"Checking"},{"type":"tool_use","id":"toolu_synthetic","name":"lookup","input":{"code":"LAB"}}],"stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":11,"output_tokens":7}}
        """;

    public static readonly string[] AnthropicStream =
    [
        Event("message_start", """{"type":"message_start","message":{"id":"msg_synthetic","type":"message","role":"assistant","model":"synthetic-model","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":11,"output_tokens":1}}}"""),
        Event("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
        Event("ping", """{"type":"ping"}"""),
        Event("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Check"}}"""),
        Event("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ing"}}"""),
        Event("content_block_stop", """{"type":"content_block_stop","index":0}"""),
        Event("content_block_start", """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_synthetic","name":"lookup","input":{}}}"""),
        Event("content_block_delta", """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":""}}"""),
        Event("content_block_delta", """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"code\":"}}"""),
        Event("content_block_delta", """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"LAB\"}"}}"""),
        Event("content_block_stop", """{"type":"content_block_stop","index":1}"""),
        Event("message_delta", """{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":7}}"""),
        Event("message_stop", """{"type":"message_stop"}"""),
    ];

    // https://ai.google.dev/api/generate-content
    // https://ai.google.dev/gemini-api/docs/function-calling
    // LoopbackProvider separates streamed Gemini events with CRLF. The official js-genai client
    // splits frames on LF, CR and CRLF blank lines, so CRLF framing exercises those WHATWG line endings.
    // https://github.com/googleapis/js-genai/blob/main/src/_api_client.ts
    public const string Gemini = """
        {"candidates":[{"content":{"role":"model","parts":[{"text":"Checking"},{"functionCall":{"name":"lookup","args":{"code":"LAB"}}}]},"index":0,"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":11,"candidatesTokenCount":7,"totalTokenCount":18},"modelVersion":"synthetic-model"}
        """;

    public static readonly string[] GeminiStream =
    [
        """data: {"candidates":[{"content":{"role":"model","parts":[{"text":"Check"}]},"index":0}],"modelVersion":"synthetic-model"}""",
        """data: {"candidates":[{"content":{"role":"model","parts":[{"text":"ing"},{"functionCall":{"name":"lookup","args":{"code":"LAB"}}}]},"index":0,"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":11,"candidatesTokenCount":7,"totalTokenCount":18},"modelVersion":"synthetic-model"}""",
    ];

    // https://docs.ollama.com/api/chat
    // https://docs.ollama.com/api/generate
    // https://docs.ollama.com/api/streaming
    private const string OllamaFields = """
        "model":"synthetic-model","created_at":"2025-01-01T00:00:00Z",
        """;
    private const string OllamaDone = """
        "done":true,"done_reason":"stop","prompt_eval_count":11,"eval_count":7,"total_duration":1200,"load_duration":50,"prompt_eval_duration":100,"eval_duration":200
        """;
    public const string OllamaChat = "{" + OllamaFields + """
        "message":{"role":"assistant","content":"Checking","tool_calls":[{"function":{"name":"lookup","arguments":{"code":"LAB"}}}]},
        """ + OllamaDone + "}";
    public const string OllamaGenerate = "{" + OllamaFields + "\"response\":\"Checking\"," + OllamaDone + "}";
    public static readonly string[] OllamaChatStream =
    [
        "{" + OllamaFields + """
        "message":{"role":"assistant","content":"Check"},"done":false}
        """,
        "{" + OllamaFields + """
        "message":{"role":"assistant","content":"ing","tool_calls":[{"function":{"name":"lookup","arguments":{"code":"LAB"}}}]},"done":false}
        """,
        "{" + OllamaFields + "\"message\":{\"role\":\"assistant\",\"content\":\"\"}," + OllamaDone + "}",
    ];
    public static readonly string[] OllamaGenerateStream =
    [
        "{" + OllamaFields + "\"response\":\"Check\",\"done\":false}",
        "{" + OllamaFields + "\"response\":\"ing\",\"done\":false}",
        "{" + OllamaFields + "\"response\":\"\"," + OllamaDone + "}",
    ];

    private static string Event(string name, string json) => $"event: {name}\ndata: {json}";
}
