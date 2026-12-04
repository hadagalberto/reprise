using System.IO.Compression;

namespace Reprise;

// RFC 9110 §8.4.1: content codings are listed in the order they were applied, so a recipient
// decodes them in reverse order. "gzip" and its alias "x-gzip" use RFC 1952, "deflate" uses the
// RFC 1950 zlib format and "br" (IANA content coding registry) uses RFC 7932.
// https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4.1
internal static class ContentCoding
{
    public static bool TryDecode(byte[] bytes, Dictionary<string, string[]> headers, out byte[] decoded)
    {
        decoded = bytes;
        var codings = new List<string>();
        foreach (var (name, values) in headers)
        {
            if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string value in values)
                {
                    foreach (string coding in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!coding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                        {
                            codings.Add(coding);
                        }
                    }
                }
            }
        }
        if (codings.Count == 0)
        {
            return false;
        }

        try
        {
            for (int i = codings.Count - 1; i >= 0; i--)
            {
                using var input = new MemoryStream(decoded, writable: false);
                using Stream? decoder = codings[i].ToLowerInvariant() switch
                {
                    "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
                    "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                    "br" => new BrotliStream(input, CompressionMode.Decompress),
                    _ => null,
                };
                if (decoder is null)
                {
                    decoded = bytes;
                    return false;
                }
                using var output = new MemoryStream();
                decoder.CopyTo(output);
                decoded = output.ToArray();
            }
            return true;
        }
        // GZipStream and ZLibStream report corrupt input with InvalidDataException. BrotliStream
        // reports it with InvalidOperationException ("Decoder ran into invalid data").
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            decoded = bytes;
            return false;
        }
    }

    public static void RemoveTransportHeaders(Dictionary<string, string[]> headers)
    {
        foreach (string name in headers.Keys)
        {
            if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                headers.Remove(name);
            }
        }
    }
}
