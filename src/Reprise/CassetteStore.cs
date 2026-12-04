using System.Text.Json;

namespace Reprise;

internal static class CassetteStore
{
    internal const int CurrentVersion = 1;

    public static CassetteExchange[] Read(string path, bool allowMissing = true)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var cassette = JsonSerializer.Deserialize(input, CassetteJsonContext.Default.Cassette);
            if (cassette is null || cassette.FormatVersion != CurrentVersion || cassette.Exchanges is null ||
                !cassette.Exchanges.All(IsValid))
            {
                throw new InvalidDataException($"Invalid or unsupported Reprise cassette '{path}'.");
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
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid Reprise cassette '{path}'.", error);
        }
    }

    public static void Write(string path, CassetteExchange[] exchanges)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".reprise-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                JsonSerializer.Serialize(output, new Cassette(CurrentVersion, exchanges), CassetteJsonContext.Default.Cassette);
                output.WriteByte((byte)'\n');
                output.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static bool IsValid(CassetteExchange? exchange) =>
        exchange?.Request is { } request &&
        !string.IsNullOrEmpty(request.Method) &&
        Uri.TryCreate(request.Url, UriKind.Absolute, out _) &&
        ValidHeaders(request.Headers) &&
        ValidHeaders(request.ContentHeaders) &&
        (request.Body is null || ValidBody(request.Body, request.ContentHeaders)) &&
        exchange.Response is { StatusCode: >= 100 and <= 599 } response &&
        Version.TryParse(response.Version, out _) &&
        response.ReasonPhrase?.IndexOfAny(['\r', '\n']) is not >= 0 &&
        ValidHeaders(response.Headers) &&
        ValidHeaders(response.ContentHeaders) &&
        ValidHeaders(response.Trailers) &&
        ValidBody(response.Body, response.ContentHeaders) &&
        ValidChunks(response);

    private static bool ValidChunks(CassetteResponse response) =>
        response.Chunks is null ||
        (response.Chunks is [{ DelayTicks: 0 }, ..] &&
            response.Chunks.All(chunk => chunk is { Length: > 0, DelayTicks: >= 0 }) &&
            response.Chunks.Sum(chunk => (long)chunk.Length) ==
                response.Body.ToBytes(CassetteHttp.GetContentType(response.ContentHeaders)?.CharSet).Length);

    private static bool ValidHeaders(Dictionary<string, string[]>? headers) =>
        headers is not null && headers.All(header => header.Value is not null && header.Value.All(value => value is not null));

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
            "json" => body.Json.ValueKind != JsonValueKind.Undefined && ValidEncoding(headers, body.Json.GetRawText()),
            "text" => body.Text is not null && ValidEncoding(headers, body.Text),
            "base64" => body.Base64 is not null,
            "sse" => body.Sse?.All(frame => frame is not null && (frame.Wire is null) != (frame.Base64 is null)) == true,
            "ndjson" => body.Ndjson?.All(line => line?.Wire is not null) == true,
            _ => false,
        };
    }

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
}
