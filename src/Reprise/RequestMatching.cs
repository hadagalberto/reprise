using System.Globalization;
using System.Text;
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

    private JsonElement ReadJson(RequestSnapshot request)
    {
        var json = JsonElement.Parse(CassetteBody.GetEncoding(request.Charset).GetString(request.Body.Span));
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
        RequestSnapshot? closest, RequestDifference difference, string reason)
    {
        var message = new StringBuilder()
            .Append("Cassette miss for ").Append(actual.Method).Append(' ').Append(Preview(actual.Url.AbsoluteUri))
            .Append(". ").Append(reason);
        if (closest is null)
        {
            message.Append(" No recorded exchanges are eligible.");
            return new CassetteMissException(message.ToString());
        }

        message.Append("\nClosest eligible recorded request: ").Append(closest.Method).Append(' ').Append(Preview(closest.Url.AbsoluteUri));
        AppendDifference(message, "method", closest.Method, actual.Method, difference.Method);
        AppendDifference(message, "URL", closest.Url.AbsoluteUri, actual.Url.AbsoluteUri, difference.Url);
        if (!difference.Body)
        {
            AppendDifference(message, "body", PreviewBody(closest), PreviewBody(actual), matches: false);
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

    private static string PreviewBody(RequestSnapshot request)
    {
        if (request.Body.IsEmpty)
        {
            return "(empty)";
        }
        try
        {
            // A recorded JSON value may be formatted over multiple lines in the cassette.
            if (CassetteHttp.IsJson(request.MediaType) && request.Body.Length <= 4096 && !request.IsContentEncoded)
            {
                try
                {
                    var element = JsonElement.Parse(CassetteBody.GetEncoding(request.Charset).GetString(request.Body.Span));
                    return CassetteBody.CompactJson(element);
                }
                catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException)
                {
                    // Fall through to an opaque preview.
                }
            }

            // Limit the number of bytes inspected, and allow a truncated UTF-8 character at the cut.
            return request.Body.Length > PreviewLimit
                ? Encoding.UTF8.GetString(request.Body.Span[..PreviewLimit]) + "…"
                : StrictUtf8.GetString(request.Body.Span);
        }
        catch (DecoderFallbackException)
        {
            return "base64 " + Convert.ToBase64String(request.Body.Span);
        }
    }

    private static string Preview(string value)
    {
        string text = value.Length > PreviewLimit ? value[..PreviewLimit] + "…" : value;
        return text.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
    }
}
