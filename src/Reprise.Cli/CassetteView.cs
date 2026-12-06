using System.Text.Json;

namespace Reprise.Cli;

internal static class CassetteView
{
    public static string Render(CassetteResponse response)
    {
        var body = response.Body;
        if (body.Kind == "base64")
        {
            return Convert.ToBase64String(body.Base64!);
        }
        if (body.Kind == "json")
        {
            return CassetteBody.CompactJson(body.Json);
        }
        if (body.Kind == "text")
        {
            return body.Text!;
        }
        string[] data = StreamData(body).ToArray();
        string text = string.Concat(data.SelectMany(item => TextParts(Parse(item))));
        return text.Length != 0 ? text : string.Join('\n', data);
    }

    public static IEnumerable<JsonElement> Values(CassetteBody body) => body.Kind == "json"
        ? [body.Json] : StreamData(body).Select(Parse).Where(value => value.ValueKind == JsonValueKind.Object);

    public static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    public static string? String(JsonElement value, string name)
    {
        var field = Field(value, name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    public static JsonElement.ArrayEnumerator Items(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : EmptyArray.EnumerateArray();

    private static readonly JsonElement EmptyArray = JsonElement.Parse("[]");

    private static IEnumerable<string> StreamData(CassetteBody body) => body.Kind switch
    {
        "sse" => SseCodec.Parse(body.ToBytes(null)).Select(frame => frame.Data)
            .OfType<string>().Where(data => data != "[DONE]"),
        "ndjson" => body.Ndjson!.Select(line => line.Wire.TrimEnd('\r', '\n')).Where(line => line.Length > 0),
        _ => [],
    };

    private static JsonElement Parse(string value)
    {
        try
        {
            return CassetteBody.ParseJson(value);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static IEnumerable<string> TextParts(JsonElement json)
    {
        // OpenAI chat and Responses, Anthropic Messages, Gemini and native Ollama have distinct delta shapes.
        foreach (var choice in Items(Field(json, "choices")))
        {
            if (String(Field(choice, "delta"), "content") is { } text)
            {
                yield return text;
            }
        }
        foreach (var candidate in Items(Field(json, "candidates")))
        {
            foreach (var part in Items(Field(Field(candidate, "content"), "parts")))
            {
                if (String(part, "text") is { } text)
                {
                    yield return text;
                }
            }
        }
        foreach (var content in Items(Field(json, "contents")))
        {
            if (String(content, "text") is { } text)
            {
                yield return text;
            }
        }
        string? delta = String(json, "type") switch
        {
            "response.output_text.delta" => String(json, "delta"),
            "content_block_delta" when String(Field(json, "delta"), "type") == "text_delta" => String(Field(json, "delta"), "text"),
            "content_block_start" when String(Field(json, "content_block"), "type") == "text" => String(Field(json, "content_block"), "text"),
            _ => null,
        };
        if ((delta ?? String(Field(json, "message"), "content") ?? String(json, "response")) is { } direct)
        {
            yield return direct;
        }
    }
}
