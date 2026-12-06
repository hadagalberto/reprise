using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reprise;

internal static class CassetteStore
{
    internal const int CurrentVersion = 1;
    private static readonly CassetteJsonContext ReadContext = new(new JsonSerializerOptions(CassetteJsonContext.Default.Options)
    {
        AllowDuplicateProperties = false,
        Converters = { new PayloadJsonConverter() },
    });

    public static CassetteExchange[] Read(string path, bool allowMissing = true)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var cassette = JsonSerializer.Deserialize(input, ReadContext.Cassette);
            if (cassette is not null && cassette.FormatVersion != CurrentVersion)
            {
                throw new InvalidDataException(FormattableString.Invariant(
                    $"Reprise cassette '{DiagnosticText.Escape(path)}' uses unsupported format version {cassette.FormatVersion}. This build supports format version {CurrentVersion}."));
            }
            if (cassette?.Exchanges is null || !cassette.Exchanges.All(IsValid))
            {
                throw new InvalidDataException($"Invalid Reprise cassette '{DiagnosticText.Escape(path)}'.");
            }
            return cassette.Exchanges;
        }
        catch (FileNotFoundException) when (allowMissing)
        {
            return [];
        }
        catch (DirectoryNotFoundException) when (allowMissing)
        {
            return [];
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // System.Text.Json can defer Unicode decoding until validation reads a string.
            throw new InvalidDataException($"Invalid Reprise cassette '{DiagnosticText.Escape(path)}'.", error);
        }
    }

    public static void Write(string path, CassetteExchange[] exchanges, CancellationToken cancellationToken = default) =>
        WriteAtomically(path, output =>
        {
            JsonSerializer.Serialize(output, new Cassette(CurrentVersion, exchanges), CassetteJsonContext.Default.Cassette);
            output.WriteByte((byte)'\n');
        }, cancellationToken);

    internal static void WriteAtomically(string path, Action<FileStream> write, CancellationToken cancellationToken = default)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".reprise-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                write(output);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    private static bool IsValid(CassetteExchange? exchange) =>
        exchange?.Request is { } request &&
        ValidHttpToken(request.Method) &&
        Uri.TryCreate(request.Url, UriKind.Absolute, out _) &&
        ValidHeaders(request.Headers) &&
        ValidHeaders(request.ContentHeaders) &&
        (request.Body is null || ValidBody(request.Body, request.ContentHeaders)) &&
        exchange.Response is { StatusCode: >= 100 and <= 599 } response &&
        Version.TryParse(response.Version, out _) &&
        response.Version.All(character => char.IsAsciiDigit(character) || character == '.') &&
        response.ReasonPhrase?.IndexOfAny(['\r', '\n']) is not >= 0 &&
        ValidHeaders(response.Headers) &&
        ValidHeaders(response.ContentHeaders) &&
        ValidHeaders(response.Trailers) &&
        ValidBody(response.Body, response.ContentHeaders) &&
        ValidChunks(response);

    private static bool ValidHttpToken(string token) => token.Length > 0 &&
        token.All(character => char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character, StringComparison.Ordinal));

    private static bool ValidChunks(CassetteResponse response) =>
        response.Chunks is null ||
        (response.Chunks is [{ DelayTicks: 0 }, ..] &&
            response.Chunks.All(chunk => chunk is { Length: > 0, DelayTicks: >= 0 }) &&
            response.Chunks.Sum(chunk => (long)chunk.Length) ==
                response.Body.ToBytes(CassetteHttp.GetContentType(response.ContentHeaders)?.CharSet).Length);

    private static bool ValidHeaders(Dictionary<string, string[]>? headers)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return headers is not null && headers.All(header => ValidHttpToken(header.Key) && names.Add(header.Key) &&
            header.Value is not null && header.Value.All(value => value is not null && CassetteHttp.IsValidFieldValue(value)));
    }

    private static bool ValidBody(CassetteBody? body, Dictionary<string, string[]> headers)
    {
        if (body is null)
        {
            return false;
        }

        int payloads = Convert.ToInt32(body.Json.ValueKind != JsonValueKind.Undefined)
            + Convert.ToInt32(body.Text is not null) + Convert.ToInt32(body.Base64 is not null)
            + Convert.ToInt32(body.Sse is not null) + Convert.ToInt32(body.Ndjson is not null);
        if (payloads != 1)
        {
            return false;
        }

        return body.Kind switch
        {
            "json" => body.Json.ValueKind != JsonValueKind.Undefined && ValidStoredJson(body.Json, headers),
            "text" => body.Text is not null && ValidEncoding(headers, body.Text),
            "base64" => body.Base64 is not null,
            "sse" => body.Sse?.All(ValidSseFrame) == true,
            "ndjson" => body.Ndjson?.All(line => line?.Wire is not null && ValidStoredJson(line.Json) &&
                NdjsonCodec.Parse(Encoding.UTF8.GetBytes(line.Wire)).Length == 1) == true,
            _ => false,
        };
    }

    private static bool ValidStoredJson(JsonElement json, Dictionary<string, string[]>? headers = null)
    {
        if (json.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }
        string text = json.GetRawText();
        CassetteBody.ValidateJsonStrings(json, text);
        return headers is null || ValidEncoding(headers, text);
    }

    private static bool ValidSseFrame(SseFrame? frame) =>
        frame is not null && (frame.Wire is null) != (frame.Base64 is null) &&
        ((frame.Event is null && frame.Data is null) || (frame.Event is not null && frame.Data is not null && frame.Id is not null)) &&
        (frame.Retry is null || (frame.Retry.Length > 0 && (frame.Retry.Length == 1 || frame.Retry[0] != '0') &&
            frame.Retry.All(char.IsAsciiDigit)));

    private static bool ValidEncoding(Dictionary<string, string[]> headers, string text)
    {
        try
        {
            CassetteBody.GetEncoding(CassetteHttp.GetContentType(headers)?.CharSet).GetByteCount(text);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    // Payload values belong to the provider. Keep their duplicate members for existing
    // cassettes while rejecting duplicate cassette metadata that could hide stored data.
    private sealed class PayloadJsonConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonElement.ParseValue(ref reader);

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) =>
            value.WriteTo(writer);
    }
}
