using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Reprise;

internal sealed class DefaultRequestMatcher(IEnumerable<string> ignoredJsonProperties, ProviderProfile profile = ProviderProfile.None) : IRequestMatcher
{
    private readonly HashSet<string> ignored = new(ignoredJsonProperties, StringComparer.Ordinal);

    public bool IsMatch(RequestSnapshot recorded, RequestSnapshot actual) =>
        Compare(recorded, actual).IsMatch;

    public RequestDifference Compare(RequestSnapshot recorded, RequestSnapshot actual) =>
        new(recorded.Method == actual.Method,
            NormalizeUrl(recorded.Url) == NormalizeUrl(actual.Url),
            BodiesMatch(recorded, actual));

    private bool BodiesMatch(RequestSnapshot recorded, RequestSnapshot actual)
    {
        if (!recorded.IsContentEncoded && !actual.IsContentEncoded &&
            CassetteHttp.IsJson(recorded.MediaType) && CassetteHttp.IsJson(actual.MediaType))
        {
            try
            {
                return JsonElement.DeepEquals(ReadJson(recorded), ReadJson(actual));
            }
            catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
            {
                // Invalid JSON is still comparable as an opaque body.
            }
        }

        return recorded.Body.Span.SequenceEqual(actual.Body.Span);
    }

    // Locates the first difference in the same view of the bodies that matching uses, so fields
    // excluded by the profile or IgnoredJsonProperties are never reported.
    public string? DescribeBodyDifference(RequestSnapshot recorded, RequestSnapshot actual)
    {
        if (!recorded.IsContentEncoded && !actual.IsContentEncoded &&
            CassetteHttp.IsJson(recorded.MediaType) && CassetteHttp.IsJson(actual.MediaType))
        {
            try
            {
                return BodyDifference.Json(ReadJson(recorded), ReadJson(actual));
            }
            catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
            {
                // Invalid JSON is described as bytes.
            }
        }
        return BodyDifference.Bytes(recorded.Body.Span, actual.Body.Span);
    }

    public string PreviewBody(RequestSnapshot request)
    {
        if (!request.Body.IsEmpty && !request.IsContentEncoded && CassetteHttp.IsJson(request.MediaType))
        {
            if (request.Body.Length > 4096)
            {
                return "(large JSON body)";
            }
            try
            {
                return CassetteBody.CompactJson(ReadJson(request));
            }
            catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
            {
                // Invalid JSON is compared and displayed as bytes.
            }
        }
        return RequestDiff.PreviewBytes(request.Body.Span);
    }

    private JsonElement ReadJson(RequestSnapshot request)
    {
        var json = CassetteBody.ParseJson(CassetteBody.GetEncoding(request.Charset).GetString(request.Body.Span));
        var (fields, container) = ProviderMatching.Ignored(profile, request);
        if ((ignored.Count == 0 && fields.Length == 0) || json.ValueKind != JsonValueKind.Object)
        {
            return json;
        }

        using var buffer = new MemoryStream();
        bool typed = request.Url.Scheme == "reprise-ai";
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in json.EnumerateObject())
            {
                if (ignored.Contains(property.Name))
                {
                    continue;
                }
                if (!typed)
                {
                    WriteFilteredProperty(writer, property, fields, container);
                }
                else if (fields.Length != 0 && property.NameEquals("options") && property.Value.ValueKind == JsonValueKind.Object)
                {
                    WriteTypedOptions(writer, property.Value, fields, container);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }
        return JsonElement.Parse(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)));
    }

    private static void WriteTypedOptions(Utf8JsonWriter writer, JsonElement options, string[] fields, string? container)
    {
        writer.WriteStartObject("options");
        foreach (var option in options.EnumerateObject())
        {
            if (option.NameEquals("additionalProperties") && option.Value.ValueKind == JsonValueKind.Object)
            {
                using var buffer = new MemoryStream();
                using (var properties = new Utf8JsonWriter(buffer))
                {
                    properties.WriteStartObject();
                    foreach (var property in option.Value.EnumerateObject())
                    {
                        WriteFilteredProperty(properties, property, fields, container);
                    }
                    properties.WriteEndObject();
                }
                if (buffer.Length > 2)
                {
                    writer.WritePropertyName("additionalProperties");
                    writer.WriteRawValue(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), skipInputValidation: true);
                }
            }
            else
            {
                option.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteFilteredProperty(Utf8JsonWriter writer, JsonProperty property, string[] fields, string? container)
    {
        if (container is null && fields.Contains(property.Name, StringComparer.Ordinal))
        {
            return;
        }
        if (property.NameEquals(container) && property.Value.ValueKind == JsonValueKind.Object)
        {
            var remaining = property.Value.EnumerateObject().Where(member => !fields.Contains(member.Name, StringComparer.Ordinal)).ToArray();
            if (remaining.Length != 0)
            {
                writer.WriteStartObject(property.Name);
                foreach (var member in remaining)
                {
                    member.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
        }
        else
        {
            property.WriteTo(writer);
        }
    }

    internal static string NormalizeUrl(Uri url)
    {
        string target = url.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        string query = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        if (query.Length == 0)
        {
            return NormalizeEscapes(target);
        }

        string[] parameters = query.Split('&');
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i] = NormalizeEscapes(parameters[i]);
        }
        Array.Sort(parameters, StringComparer.Ordinal);
        return NormalizeEscapes(target) + "?" + string.Join('&', parameters);
    }

    private static string NormalizeEscapes(string value)
    {
        if (!value.Contains('%', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length &&
                byte.TryParse(value.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte code))
            {
                char character = (char)code;
                if (char.IsAsciiLetterOrDigit(character) || "-._~".Contains(character, StringComparison.Ordinal))
                {
                    builder.Append(character);
                }
                else
                {
                    builder.Append('%').Append(code.ToString("X2", CultureInfo.InvariantCulture));
                }
                i += 2;
            }
            else
            {
                builder.Append(value[i]);
            }
        }
        return builder.ToString();
    }
}

internal readonly record struct RequestDifference(bool Method, bool Url, bool Body)
{
    public bool IsMatch => Method && Url && Body;
    public int Distance => (Method ? 0 : 2) + (Url ? 0 : 4) + (Body ? 0 : 1);
}

internal static class RequestDiff
{
    private const int PreviewLimit = 384;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static CassetteMissException Miss(RequestSnapshot actual,
        RequestSnapshot? closest, RequestDifference difference, string reason, DefaultRequestMatcher matcher)
    {
        var message = new StringBuilder()
            .Append("Cassette miss for ").Append(Preview(actual.Method)).Append(' ').Append(Preview(actual.Url.AbsoluteUri))
            .Append(". ").Append(reason);
        if (closest is null)
        {
            message.Append(" No recorded exchanges are eligible.");
            return new CassetteMissException(message.ToString());
        }

        message.Append("\nClosest eligible recorded request: ").Append(Preview(closest.Method)).Append(' ').Append(Preview(closest.Url.AbsoluteUri));
        AppendDifference(message, "method", closest.Method, actual.Method, difference.Method);
        AppendDifference(message, "URL", closest.Url.AbsoluteUri, actual.Url.AbsoluteUri, difference.Url);
        if (!difference.Body)
        {
            AppendDifference(message, "body", matcher.PreviewBody(closest), matcher.PreviewBody(actual), matches: false);
            if (matcher.DescribeBodyDifference(closest, actual) is { } bodyDifference)
            {
                message.Append('\n').Append(bodyDifference);
            }
        }
        if (difference.IsMatch)
        {
            message.Append("\nThe configured request matcher rejected this exchange.");
        }
        return new CassetteMissException(message.ToString());
    }

    private static void AppendDifference(StringBuilder message, string field, string expected, string actual, bool matches)
    {
        if (!matches)
        {
            message.Append("\n- ").Append(field).Append(": ").Append(Preview(expected))
                .Append("\n+ ").Append(field).Append(": ").Append(Preview(actual));
        }
    }

    public static string PreviewBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return "(empty)";
        }
        try
        {
            // Limit the number of bytes inspected, and allow a truncated UTF-8 character at the cut.
            return bytes.Length > PreviewLimit
                ? Encoding.UTF8.GetString(bytes[..PreviewLimit]) + "…"
                : StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return "base64 " + Convert.ToBase64String(bytes);
        }
    }

    private static string Preview(string value)
    {
        string text = value.Length > PreviewLimit ? value[..PreviewLimit] + "…" : value;
        return text.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
    }
}

// Describes the first difference between two request bodies for miss diagnostics.
internal static class BodyDifference
{
    private const int Before = 40;
    private const int After = 80;
    private const int ShortValue = 120;
    private const int PathLimit = 384;
    private static readonly JsonWriterOptions DisplayOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string? Json(JsonElement recorded, JsonElement actual) => Find(recorded, actual, "$");

    public static string? Bytes(ReadOnlySpan<byte> recorded, ReadOnlySpan<byte> actual)
    {
        int offset = recorded.CommonPrefixLength(actual);
        if (offset == recorded.Length && offset == actual.Length)
        {
            return null;
        }
        return string.Create(CultureInfo.InvariantCulture, $"first body difference at byte offset {offset}") +
            "\n- " + Window(recorded, offset) + "\n+ " + Window(actual, offset);
    }

    private static string? Find(JsonElement recorded, JsonElement actual, string path)
    {
        if (recorded.ValueKind == JsonValueKind.Object && actual.ValueKind == JsonValueKind.Object)
        {
            var left = recorded.EnumerateObject().ToLookup(property => property.Name, property => property.Value, StringComparer.Ordinal);
            var right = actual.EnumerateObject().ToLookup(property => property.Name, property => property.Value, StringComparer.Ordinal);
            var names = left.Select(group => group.Key).Union(right.Select(group => group.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal);
            foreach (string name in names)
            {
                string child = ExtendPath(path, NameSelector(name));
                bool inRecorded = left.Contains(name);
                bool inActual = right.Contains(name);
                if (inRecorded != inActual)
                {
                    return "first body difference at " + child + ": present only in the " + (inRecorded ? "recorded" : "actual") + " request";
                }
                foreach (var (first, second) in left[name].Zip(right[name]))
                {
                    if (Find(first, second, child) is { } difference)
                    {
                        return difference;
                    }
                }
                if (left[name].Count() != right[name].Count())
                {
                    return "first body difference at " + child + ": different numbers of member occurrences";
                }
            }
            return null;
        }
        if (recorded.ValueKind == JsonValueKind.Array && actual.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var (first, second) in recorded.EnumerateArray().Zip(actual.EnumerateArray()))
            {
                string child = ExtendPath(path, "[" + i.ToString(CultureInfo.InvariantCulture) + "]");
                if (Find(first, second, child) is { } difference)
                {
                    return difference;
                }
                i++;
            }
            return recorded.GetArrayLength() == actual.GetArrayLength() ? null :
                string.Create(CultureInfo.InvariantCulture,
                    $"first body difference at {path}: recorded {Items(recorded.GetArrayLength())}, actual {Items(actual.GetArrayLength())}");
        }
        if (JsonElement.DeepEquals(recorded, actual))
        {
            return null;
        }
        if (recorded.ValueKind == JsonValueKind.String && actual.ValueKind == JsonValueKind.String)
        {
            string left = recorded.GetString()!;
            string right = actual.GetString()!;
            if (left.Length > ShortValue || right.Length > ShortValue)
            {
                int offset = left.AsSpan().CommonPrefixLength(right);
                return string.Create(CultureInfo.InvariantCulture, $"first body difference at {path}, character offset {offset}") +
                    "\n- " + Window(left, offset) + "\n+ " + Window(right, offset);
            }
        }
        return "first body difference at " + path + "\n- " + Display(recorded) + "\n+ " + Display(actual);
    }

    private static string Items(int count) =>
        count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " item" : " items");

    // RFC 9535 §2.7: normalized paths use single-quoted name selectors.
    private static string NameSelector(string name)
    {
        var builder = new StringBuilder("['");
        foreach (char character in name)
        {
            if (builder.Length >= PathLimit)
            {
                return builder.Append('…').ToString();
            }
            _ = character switch
            {
                '\'' => builder.Append("\\'"),
                '\\' => builder.Append("\\\\"),
                '\b' => builder.Append("\\b"),
                '\f' => builder.Append("\\f"),
                '\n' => builder.Append("\\n"),
                '\r' => builder.Append("\\r"),
                '\t' => builder.Append("\\t"),
                < ' ' => builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)character:x4}"),
                _ => builder.Append(character),
            };
        }
        return builder.Append("']").ToString();
    }

    private static string ExtendPath(string path, string selector)
    {
        if (path.EndsWith('…'))
        {
            return path;
        }
        string result = path + selector;
        if (result.Length <= PathLimit)
        {
            return result;
        }
        int length = char.IsHighSurrogate(result[PathLimit - 1]) ? PathLimit - 1 : PathLimit;
        return result[..length] + "…";
    }

    private static string Display(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return Quote(value.GetString()!);
        }
        string text = CassetteBody.CompactJson(value);
        return text.Length > ShortValue ? text[..ShortValue] + "…" : text;
    }

    private static string Window(string value, int offset)
    {
        int start = Math.Max(0, offset - Before);
        int end = Math.Min(value.Length, offset + After);
        return (start > 0 ? "…" : "") + Quote(value[start..end]) + (end < value.Length ? "…" : "");
    }

    private static string Window(ReadOnlySpan<byte> value, int offset)
    {
        int start = Math.Max(0, offset - Before);
        int end = Math.Min(value.Length, offset + After);
        return (start > 0 ? "…" : "") + Quote(Encoding.UTF8.GetString(value[start..end])) + (end < value.Length ? "…" : "");
    }

    private static string Quote(string value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, DisplayOptions))
        {
            writer.WriteStringValue(value);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
