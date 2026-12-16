using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace Reprise;

// RFC 9110 §8.4.1: content codings are listed in the order they were applied, so a recipient
// decodes them in reverse order. "gzip" and its alias "x-gzip" use RFC 1952, "deflate" uses the
// RFC 1950 zlib format and "br" (IANA content coding registry) uses RFC 7932.
// https://www.rfc-editor.org/rfc/rfc9110.html#section-8.4.1
internal static class ContentCoding
{
    private const int MaxDecodedBytes = 64 * 1024 * 1024;
    private const int MaxLayers = 8;
    private static readonly uint[] CrcTable = CreateCrcTable();

    public static IEnumerable<string> Codings(Dictionary<string, string[]> headers) => Codings(headers
        .Where(header => header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
        .SelectMany(header => header.Value));

    public static IEnumerable<string> Codings(IEnumerable<string> values) => values
        .SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        .Where(coding => !coding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    public static bool TryDecode(byte[] bytes, Dictionary<string, string[]> headers, out byte[] decoded)
    {
        decoded = bytes;
        var codings = Codings(headers).Take(MaxLayers + 1).ToArray();
        if (bytes.Length == 0 || codings.Length is 0 or > MaxLayers)
        {
            return false;
        }

        byte[] current = bytes;
        for (int i = codings.Length - 1; i >= 0; i--)
        {
            var layer = DecodeLayer(current, codings[i].ToLowerInvariant());
            if (layer is null)
            {
                return false;
            }
            current = layer;
        }
        decoded = current;
        return true;
    }

    private static byte[]? DecodeLayer(byte[] source, string coding)
    {
        Span<byte> block = stackalloc byte[8192];
        using var output = new MemoryStream();
        if (coding == "br")
        {
            using var decoder = new BrotliDecoder();
            ReadOnlySpan<byte> remaining = source;
            OperationStatus status;
            do
            {
                status = decoder.Decompress(remaining, block, out int consumed, out int written);
                remaining = remaining[consumed..];
                if (!Append(output, block[..written]))
                {
                    return null;
                }
            }
            while (status == OperationStatus.DestinationTooSmall);
            return status == OperationStatus.Done && remaining.IsEmpty ? output.ToArray() : null;
        }

        bool gzip = coding is "gzip" or "x-gzip";
        if (gzip ? source.Length < 20 : coding != "deflate" || source.Length < 8)
        {
            return null;
        }
        try
        {
            using var input = new MemoryStream(source, writable: false);
            using Stream decoder = gzip ? new GZipStream(input, CompressionMode.Decompress) : new ZLibStream(input, CompressionMode.Decompress);
            int count;
            while ((count = decoder.Read(block)) != 0)
            {
                if (!Append(output, block[..count]))
                {
                    return null;
                }
            }
            // .NET's stream decoders can return EOF for a truncated member. Check the required
            // RFC 1952 CRC/size or RFC 1950 Adler-32 trailer before using the decoded bytes.
            return input.Position == input.Length && ValidTrailer(source, output.GetBuffer().AsSpan(0, (int)output.Length), gzip)
                ? output.ToArray() : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static bool Append(MemoryStream output, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxDecodedBytes - output.Length)
        {
            return false;
        }
        output.Write(bytes);
        return true;
    }

    private static bool ValidTrailer(ReadOnlySpan<byte> source, ReadOnlySpan<byte> decoded, bool gzip)
    {
        if (gzip)
        {
            // gzip may concatenate members. ISIZE in its final trailer describes only the last member.
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(source[^4..]);
            if (size > decoded.Length)
            {
                return false;
            }
            uint crc = uint.MaxValue;
            foreach (byte value in decoded[^((int)size)..])
            {
                crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
            }
            return ~crc == BinaryPrimitives.ReadUInt32LittleEndian(source[^8..]);
        }

        uint a = 1;
        uint b = 0;
        foreach (byte value in decoded)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16 | a) == BinaryPrimitives.ReadUInt32BigEndian(source[^4..]);
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint entry = i;
            for (int bit = 0; bit < 8; bit++)
            {
                entry = (entry >> 1) ^ ((entry & 1) == 1 ? 0xedb88320 : 0);
            }
            table[i] = entry;
        }
        return table;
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
