using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Path;

namespace Reprise;

internal sealed class Redactor(RedactionOptions options)
{
    private const string Mask = "[REDACTED]";
    private const string EscapedMask = "%5BREDACTED%5D";
    private const string SseType = "text/event-stream";
    private static readonly string[] BuiltInHeaders =
    [
        "Authorization", "Proxy-Authorization", "x-api-key", "api-key", "x-goog-api-key", "Cookie", "Set-Cookie",
        "OpenAI-Organization", "OpenAI-Organization-Id", "OpenAI-Project", "OpenAI-Project-Id",
        "Anthropic-Organization", "Anthropic-Organization-Id", "Anthropic-Workspace", "Anthropic-Workspace-Id",
        "Anthropic-Project", "Anthropic-Project-Id", "x-stainless-api-key",
    ];
    private static readonly string[] BuiltInKeys =
    [
        "key", "api_key", "api-key", "apikey", "access_token", "refresh_token", "id_token",
        "token", "password", "client_secret", "sig", "signature",
    ];
    private readonly HashSet<string> headers = new(BuiltInHeaders.Concat(options.HeaderNames), StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> keys = new(BuiltInKeys.Concat(options.QueryKeys), StringComparer.OrdinalIgnoreCase);
    private readonly JsonPath[] paths = options.BodyJsonPaths.Select(path => JsonPath.TryParse(path, out var parsed)
        ? parsed : throw new ArgumentException("Invalid absolute JSONPath redaction rule.", nameof(options))).ToArray();
    private readonly Regex[] patterns = options.BodyRegexPatterns.Select(pattern =>
        new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))).ToArray();

    public bool HasBodyRules => paths.Length > 0 || patterns.Length > 0;

    public string Url(Uri uri)
    {
        // Fragments are not part of the HTTP request target. User information can contain credentials.
        string target = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        string query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        return query.Length == 0 ? target : target + "?" + RewritePairs(query, form: false);
    }

    public Dictionary<string, string[]> Headers(Dictionary<string, string[]> captured)
    {
        foreach (string header in captured.Keys)
        {
            if (headers.Contains(header))
            {
                captured.Remove(header);
            }
        }
        return captured;
    }

    public byte[] Body(byte[] bytes, MediaTypeHeaderValue? contentType, bool encoded)
    {
        string? mediaType = contentType?.MediaType;
        bool form = string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
        if (bytes.Length == 0 || (!HasBodyRules && !form))
        {
            return bytes;
        }
        if (encoded)
        {
            return [];
        }

        try
        {
            bool sse = string.Equals(mediaType, SseType, StringComparison.OrdinalIgnoreCase);
            bool ndjson = CassetteHttp.IsNdjson(mediaType);
            var encoding = CassetteBody.GetEncoding(sse || ndjson ? null : contentType?.CharSet);
            string original = encoding.GetString(bytes);
            string rewritten;
            if (sse)
            {
                rewritten = RewriteSse(original);
            }
            else if (ndjson)
            {
                rewritten = RewriteNdjson(original);
            }
            else if (form)
            {
                rewritten = ReplaceMatches(RewritePairs(original, form: true));
            }
            else
            {
                rewritten = RewriteValue(original, CassetteHttp.IsJson(mediaType), decodeBase64: true);
            }
            return rewritten == original ? bytes : encoding.GetBytes(rewritten);
        }
        catch (Exception error) when (IsUnsafeRepresentation(error))
        {
            // No opaque fallback may carry the original bytes into a cassette or a miss.
            return [];
        }
    }

    private static bool IsUnsafeRepresentation(Exception error) =>
        error is JsonException or ArgumentException or InvalidOperationException or NotSupportedException or RegexMatchTimeoutException;

    private string RewritePairs(string input, bool form)
    {
        string[] pairs = input.Split('&');
        for (int i = 0; i < pairs.Length; i++)
        {
            string pair = pairs[i];
            int separator = pair.IndexOf('=', StringComparison.Ordinal);
            string key = separator < 0 ? pair : pair[..separator];
            string decodedKey = WebUtility.UrlDecode(key);
            string safeKey = form ? ReplaceMatches(decodedKey) : decodedKey;
            string writtenKey = decodedKey == safeKey ? key : WebUtility.UrlEncode(safeKey);
            if (keys.Contains(decodedKey))
            {
                pairs[i] = writtenKey + "=" + EscapedMask;
            }
            else if (form)
            {
                string? value = separator < 0 ? null : pair[(separator + 1)..];
                pairs[i] = value is null ? writtenKey : writtenKey + "=" + RewriteFormValue(value);
            }
        }
        return string.Join('&', pairs);
    }

    private string RewriteFormValue(string encoded)
    {
        if (!HasBodyRules)
        {
            return encoded;
        }
        string decoded = WebUtility.UrlDecode(encoded);
        string safe = RewriteValue(decoded, json: false, decodeBase64: true, allowPlainText: true);
        return safe == decoded ? encoded : WebUtility.UrlEncode(safe);
    }

    private string RewriteValue(string value, bool json, bool decodeBase64, bool allowPlainText = false)
    {
        var trimmed = value.AsSpan().TrimStart().TrimStart('\uFEFF');
        bool possibleJson = !trimmed.IsEmpty && trimmed[0] is '{' or '[' && value is not (Mask or "[DONE]");
        if (json || (possibleJson && (!allowPlainText || IsJsonValue(value))))
        {
            if (value.Length != 0)
            {
                return RewriteJson(value, decodeBase64);
            }
            return value;
        }
        return RewriteText(value, decodeBase64);
    }

    private static bool IsJsonValue(string value)
    {
        try
        {
            _ = CassetteBody.ParseJson(value.TrimStart('\uFEFF'));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private string RewriteText(string text, bool decodeBase64)
    {
        string safe = ReplaceMatches(text);
        if (!decodeBase64 || !TryDecodeBase64(text, out var bytes, out bool urlSafe))
        {
            return safe;
        }

        string rewritten;
        try
        {
            string decoded = CassetteBody.GetEncoding(null).GetString(bytes);
            rewritten = RewriteValue(decoded, json: false, decodeBase64: false);
            if (decoded == rewritten)
            {
                return safe;
            }
        }
        catch (DecoderFallbackException)
        {
            // Replacement decoding locates textual secrets surrounded by non-UTF-8 bytes.
            // Drop the decoded payload when a configured regex detects such a secret.
            string lossy = Encoding.UTF8.GetString(bytes);
            if (ReplaceMatches(lossy) == lossy)
            {
                return safe;
            }
            rewritten = Mask;
        }

        if (safe != text)
        {
            // Both views contained matches. Re-encoding could restore the matched text,
            // while substituting into the original could keep encoded fragments intact.
            return Mask;
        }

        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(rewritten));
        if (urlSafe)
        {
            encoded = encoded.Replace('+', '-').Replace('/', '_');
        }
        return text.EndsWith('=') || (!urlSafe && text.Length % 4 == 0) ? encoded : encoded.TrimEnd('=');
    }

    private static bool TryDecodeBase64(string text, out byte[] bytes, out bool urlSafe)
    {
        bytes = [];
        urlSafe = false;
        if (text.Length < 2 || text.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '-' or '_' or '=')))
        {
            return false;
        }
        urlSafe = text.Contains('-', StringComparison.Ordinal) || text.Contains('_', StringComparison.Ordinal);
        string normalized = urlSafe ? text.Replace('-', '+').Replace('_', '/') : text;
        int remainder = normalized.Length % 4;
        if (remainder is 2 or 3 && !normalized.EndsWith('='))
        {
            normalized = normalized.PadRight(normalized.Length + 4 - remainder, '=');
        }
        var buffer = new byte[normalized.Length / 4 * 3];
        if (!Convert.TryFromBase64String(normalized, buffer, out int written))
        {
            return false;
        }
        bytes = buffer[..written];
        return true;
    }

    private string RewriteJson(string text, bool decodeBase64)
    {
        var root = JsonNode.Parse(text.TrimStart('\uFEFF'), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        var selected = new HashSet<JsonPath>();
        foreach (var path in paths)
        {
            foreach (var match in path.Evaluate(root).Matches)
            {
                selected.Add(match.Location!);
            }
        }

        var result = RewriteNode(root, JsonPath.Root, selected, decodeBase64, out bool changed);
        if (changed)
        {
            text = result?.ToJsonString() ?? "null";
        }
        string safe = ReplaceMatches(text);
        if (safe != text)
        {
            _ = CassetteBody.ParseJson(safe);
        }
        return safe;
    }

    private JsonNode? RewriteNode(JsonNode? node, JsonPath location, HashSet<JsonPath> selected, bool decodeBase64, out bool changed)
    {
        changed = true;
        if (selected.Contains(location))
        {
            if (node is JsonValue existing && existing.TryGetValue<string>(out var masked) && masked == Mask)
            {
                changed = false;
                return node;
            }
            return JsonValue.Create(Mask);
        }

        switch (node)
        {
            case JsonObject obj:
                changed = RewriteObject(obj, location, selected, decodeBase64);
                break;
            case JsonArray array:
                changed = false;
                for (int i = 0; i < array.Count; i++)
                {
                    var rewritten = RewriteNode(array[i], location.Append(i), selected, decodeBase64, out bool childChanged);
                    if (!ReferenceEquals(rewritten, array[i]))
                    {
                        array[i] = rewritten;
                    }
                    changed |= childChanged;
                }
                break;
            case JsonValue value when value.TryGetValue<string>(out var text):
                string safe = RewriteText(text, decodeBase64);
                if (safe != text)
                {
                    return JsonValue.Create(safe);
                }
                changed = false;
                break;
            default:
                changed = false;
                break;
        }
        return node;
    }

    private bool RewriteObject(JsonObject obj, JsonPath location, HashSet<JsonPath> selected, bool decodeBase64)
    {
        bool changed = false;
        foreach (var (name, child) in obj.ToArray())
        {
            var rewritten = RewriteNode(child, location.Append(name), selected, decodeBase64, out bool childChanged);
            string safeName = ReplaceMatches(name);
            if (safeName != name)
            {
                obj.Remove(name);
                obj.Add(safeName, rewritten);
                changed = true;
            }
            else if (!ReferenceEquals(rewritten, child))
            {
                obj[name] = rewritten;
            }
            changed |= childChanged;
        }
        return changed;
    }

    private string RewriteNdjson(string text)
    {
        var output = new StringBuilder(text.Length);
        int start = 0;
        while (start < text.Length)
        {
            int lf = text.IndexOf('\n', start);
            if (lf < 0)
            {
                throw new JsonException("Unterminated NDJSON record.");
            }
            int end = lf > start && text[lf - 1] == '\r' ? lf - 1 : lf;
            string line = text[start..end];
            if (line.Contains('\r', StringComparison.Ordinal))
            {
                throw new JsonException("Unexpected CR in NDJSON record.");
            }
            output.Append(RewriteValue(line, json: true, decodeBase64: true)).Append(text.AsSpan(end, lf + 1 - end));
            start = lf + 1;
        }
        return output.ToString();
    }

    // WHATWG HTML §9.2.5–6: data values end up LF-joined, including in mixed-delimiter frames.
    // https://html.spec.whatwg.org/multipage/server-sent-events.html#parsing-an-event-stream
    private string RewriteSse(string text)
    {
        var output = new StringBuilder(text.Length);
        var lines = new List<(string Line, string Ending, string? Data)>();
        int position = 0;
        if (text.StartsWith('\uFEFF'))
        {
            output.Append('\uFEFF');
            position++;
        }
        while (position < text.Length)
        {
            int end = text.AsSpan(position).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : position + end;
            int next = end;
            if (next < text.Length && text[next++] == '\r' && next < text.Length && text[next] == '\n')
            {
                next++;
            }

            string line = text[position..end];
            string ending = text[end..next];
            position = next;
            if (line.Length == 0)
            {
                RewriteSseFrame(lines, output);
                output.Append(ending);
                lines.Clear();
                continue;
            }
            string? data = line == "data" ? "" : line.StartsWith("data:", StringComparison.Ordinal) ? line[5..] : null;
            lines.Add((line, ending, data?.StartsWith(' ') == true ? data[1..] : data));
        }
        RewriteSseFrame(lines, output);
        return output.ToString();
    }

    private void RewriteSseFrame(List<(string Line, string Ending, string? Data)> lines, StringBuilder output)
    {
        var dataLines = lines.Where(line => line.Data is not null).ToArray();
        string data = string.Join('\n', dataLines.Select(line => line.Data));
        string safe;
        try
        {
            safe = RewriteValue(data, json: false, decodeBase64: true);
            if (dataLines.Length > 1)
            {
                // A substitution in the joined view can leave a second match split over lines.
                string compact = safe.Replace("\n", "", StringComparison.Ordinal);
                if (RewriteText(compact, decodeBase64: true) != compact)
                {
                    safe = Mask;
                }
            }
        }
        catch (Exception error) when (IsUnsafeRepresentation(error))
        {
            safe = Mask;
        }
        int remainingData = dataLines.Length;
        foreach (var (line, ending, dataValue) in lines)
        {
            if (dataValue is null)
            {
                output.Append(RewriteSseField(line)).Append(ending);
            }
            else if (safe == data)
            {
                output.Append(line).Append(ending);
            }
            else if (--remainingData == 0)
            {
                string[] safeLines = safe.Split('\n');
                for (int i = 0; i < safeLines.Length; i++)
                {
                    output.Append("data: ").Append(safeLines[i]).Append(i == safeLines.Length - 1 ? ending : "\n");
                }
            }
        }
    }

    private string RewriteSseField(string line)
    {
        if (line.StartsWith("id:", StringComparison.Ordinal) || line.StartsWith("event:", StringComparison.Ordinal))
        {
            int start = line.IndexOf(':', StringComparison.Ordinal) + 1;
            if (start < line.Length && line[start] == ' ')
            {
                start++;
            }
            line = line[..start] + RewriteText(line[start..], decodeBase64: true);
        }
        return ReplaceMatches(line);
    }

    private string ReplaceMatches(string text)
    {
        foreach (var pattern in patterns)
        {
            string input = text;
            text = input.Contains(Mask, StringComparison.Ordinal)
                ? pattern.Replace(input, match => InsideMask(input, match) ? match.Value : Mask)
                : pattern.Replace(input, Mask);
        }
        return text;
    }

    private static bool InsideMask(string input, Match match)
    {
        int start = Math.Max(0, match.Index - Mask.Length + 1);
        int end = (int)Math.Min(input.Length, (long)match.Index + Mask.Length);
        int marker = input.AsSpan(start, end - start).IndexOf(Mask, StringComparison.Ordinal);
        return marker >= 0 && start + marker <= match.Index && match.Index + match.Length <= start + marker + Mask.Length;
    }
}
