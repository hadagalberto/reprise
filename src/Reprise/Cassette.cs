using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reprise;

internal sealed record Cassette(int FormatVersion, CassetteExchange[] Exchanges);
internal sealed record CassetteExchange(CassetteRequest Request, CassetteResponse Response);

internal sealed record CassetteRequest(
    string Method, string Url, Dictionary<string, string[]> Headers, Dictionary<string, string[]> ContentHeaders, CassetteBody? Body = null)
{
    public RequestSnapshot Snapshot()
    {
        var contentType = CassetteHttp.GetContentType(ContentHeaders);
        byte[] body = Body?.ToBytes(contentType?.CharSet) ?? [];
        bool encoded = CassetteHttp.IsEncoded(ContentHeaders);
        if (encoded && ContentCoding.TryDecode(body, ContentHeaders, out var decoded))
        {
            // Older cassettes kept encoded request bodies. Live requests are compared after decoding.
            body = decoded;
            encoded = false;
        }
        return new RequestSnapshot(Method, new Uri(Url, UriKind.Absolute), contentType?.MediaType,
            body, contentType?.CharSet, encoded);
    }
}

internal sealed record CassetteResponse(
    int StatusCode, string Version, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReasonPhrase, Dictionary<string, string[]> Headers,
    Dictionary<string, string[]> ContentHeaders, Dictionary<string, string[]> Trailers, CassetteBody Body,
    RecordedChunk[]? Chunks = null)
{
    public HttpResponseMessage Replay(HttpRequestMessage request, ReplayTiming timing, TimeProvider clock)
    {
        byte[] bytes = Body.ToBytes(CassetteHttp.GetContentType(ContentHeaders)?.CharSet);
        HttpContent content = timing.Enabled && Chunks is not null
            ? new StreamContent(new TimedReplayStream(bytes, Chunks, timing, clock))
            : new ByteArrayContent(bytes);
        if (content is StreamContent)
        {
            content.Headers.ContentLength = bytes.Length;
        }
        var response = new HttpResponseMessage((HttpStatusCode)StatusCode)
        {
            Version = System.Version.Parse(Version),
            ReasonPhrase = ReasonPhrase,
            RequestMessage = request,
            Content = content,
        };
        CassetteHttp.ApplyHeaders(Headers, response.Headers);
        CassetteHttp.ApplyHeaders(ContentHeaders, content.Headers, recalculateLength: content is StreamContent || Body.Kind == "json");
        CassetteHttp.ApplyHeaders(Trailers, response.TrailingHeaders);
        return response;
    }
}

internal static class CassetteHttp
{
    private static readonly SearchValues<char> ProhibitedFieldCharacters = SearchValues.Create("\r\n\0");

    public static Dictionary<string, string[]> CaptureHeaders(HttpHeaders? headers) =>
        headers?.NonValidated.OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(header => header.Key, header => header.Value.Select(NormalizeFieldValue).ToArray(),
                StringComparer.OrdinalIgnoreCase) ?? [];

    public static bool IsValidFieldValue(string value) => !value.AsSpan().ContainsAny(ProhibitedFieldCharacters);

    private static string NormalizeFieldValue(string value) => IsValidFieldValue(value) ? value :
        value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ');

    public static void ApplyHeaders(Dictionary<string, string[]> headers, HttpHeaders destination, bool recalculateLength = false)
    {
        foreach (var (name, values) in headers)
        {
            if (!recalculateLength || !name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                destination.TryAddWithoutValidation(name, values);
            }
        }
    }

    public static MediaTypeHeaderValue? GetContentType(Dictionary<string, string[]> headers)
    {
        foreach (var (name, values) in headers)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                MediaTypeHeaderValue.TryParse(values.FirstOrDefault(), out var value))
            {
                return value;
            }
        }
        return null;
    }

    public static bool IsJson(string? mediaType) =>
        string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
        mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true;

    public static bool IsNdjson(string? mediaType) =>
        string.Equals(mediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mediaType, "application/ndjson", StringComparison.OrdinalIgnoreCase);

    public static bool IsText(string? mediaType) =>
        mediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true ||
        mediaType?.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) == true ||
        string.Equals(mediaType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    public static bool IsEncoded(HttpContentHeaders? headers) =>
        headers is not null && ContentCoding.Codings(headers.ContentEncoding).Any();

    public static bool IsEncoded(Dictionary<string, string[]> headers) =>
        ContentCoding.Codings(headers).Any();
}

internal sealed record CassetteBody(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Json = default,
    string? Text = null,
    byte[]? Base64 = null,
    SseFrame[]? Sse = null,
    NdjsonLine[]? Ndjson = null)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static CassetteBody Capture(byte[] bytes, HttpContentHeaders? headers, bool parseStreams) =>
        Capture(bytes, headers?.ContentType, CassetteHttp.IsEncoded(headers), parseStreams);

    public static CassetteBody Capture(byte[] bytes, MediaTypeHeaderValue? contentType, bool encoded, bool parseStreams)
    {
        var mediaType = contentType?.MediaType;
        if (encoded)
        {
            return new CassetteBody("base64", Base64: bytes);
        }

        try
        {
            if (CassetteHttp.IsJson(mediaType))
            {
                var encoding = GetEncoding(contentType?.CharSet);
                return new CassetteBody("json", Json: ParseJson(encoding.GetString(bytes)));
            }
            if (parseStreams && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                var frames = SseCodec.Parse(bytes);
                // A single wire ID can be inherited by every subsequent frame. Keep the
                // wire opaque if the redundant IDs would grow the cassette disproportionately.
                return frames.Sum(frame => (long)(frame.Id?.Length ?? 0)) <= 4L * bytes.Length + 64 * 1024
                    ? new CassetteBody("sse", Sse: frames)
                    : new CassetteBody("base64", Base64: bytes);
            }
            if (parseStreams && CassetteHttp.IsNdjson(mediaType))
            {
                return new CassetteBody("ndjson", Ndjson: NdjsonCodec.Parse(bytes));
            }
            if (CassetteHttp.IsText(mediaType) || contentType?.CharSet is not null)
            {
                var encoding = GetEncoding(contentType?.CharSet);
                string value = encoding.GetString(bytes);
                if (bytes.AsSpan().SequenceEqual(encoding.GetBytes(value)))
                {
                    return new CassetteBody("text", Text: value);
                }
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
        {
            // Unrecognized charsets and malformed declared formats still have reproducible wire bytes.
        }

        return new CassetteBody("base64", Base64: bytes);
    }

    public byte[] ToBytes(string? charset) => Kind switch
    {
        "json" => GetEncoding(charset).GetBytes(CompactJson(Json)),
        "text" => GetEncoding(charset).GetBytes(Text!),
        "base64" => Base64!,
        "sse" => SseCodec.Serialize(Sse!),
        "ndjson" => NdjsonCodec.Serialize(Ndjson!),
        _ => throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Unknown cassette body kind '{Kind}'.")),
    };

    internal static JsonElement ParseJson(ReadOnlySpan<char> text)
    {
        var json = JsonElement.Parse(text);
        ValidateJsonStrings(json, text);
        return json;
    }

    internal static void ValidateJsonStrings(JsonElement json, ReadOnlySpan<char> text)
    {
        if (!text.Contains("\\u", StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            ReadStrings(json);
        }
        catch (InvalidOperationException error)
        {
            // The parser can retain escaped lone surrogates (RFC 8259 §8.2), but the JSON
            // writer and comparator cannot use them. Let callers handle this as opaque data.
            throw new JsonException("JSON contains invalid Unicode escapes.", error);
        }

        static void ReadStrings(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var member in value.EnumerateObject())
                    {
                        _ = member.Name;
                        ReadStrings(member.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                    {
                        ReadStrings(item);
                    }
                    break;
                case JsonValueKind.String:
                    _ = value.GetString();
                    break;
            }
        }
    }

    internal static string CompactJson(JsonElement json)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            json.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static Encoding GetEncoding(string? charset)
    {
        charset = charset?.Trim('"');
        return string.IsNullOrEmpty(charset)
            ? StrictUtf8
            : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    NewLine = "\n",
    MaxDepth = 128,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(Cassette))]
internal sealed partial class CassetteJsonContext : JsonSerializerContext;
