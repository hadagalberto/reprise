using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reprise;

internal sealed record SseFrame(
    string? Wire = null, byte[]? Base64 = null, string? Event = null, string? Data = null,
    string? Id = null, string? Retry = null);

internal sealed record NdjsonLine(
    string Wire,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Json = default);

internal static class SseCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static SseFrame[] Parse(ReadOnlySpan<byte> bytes)
    {
        var frames = new List<SseFrame>();
        var data = new StringBuilder();
        string? eventType = null;
        string id = "";
        string? retry = null;
        int frameStart = 0;
        int position = bytes.StartsWith("\uFEFF"u8) ? 3 : 0;

        while (position < bytes.Length)
        {
            int length = bytes[position..].IndexOfAny((byte)'\r', (byte)'\n');
            if (length < 0)
            {
                break;
            }

            var line = bytes.Slice(position, length);
            position += length + 1;
            if (bytes[position - 1] == '\r' && position < bytes.Length && bytes[position] == '\n')
            {
                position++;
            }

            if (line.IsEmpty)
            {
                bool dispatch = data.Length > 0;
                frames.Add(CreateFrame(bytes[frameStart..position],
                    dispatch ? (string.IsNullOrEmpty(eventType) ? "message" : eventType) : null,
                    dispatch ? data.ToString(0, data.Length - 1) : null,
                    id, retry));
                frameStart = position;
                data.Clear();
                eventType = null;
                retry = null;
                continue;
            }

            int colon = line.IndexOf((byte)':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? ReadOnlySpan<byte>.Empty : line[(colon + 1)..];
            if (value.StartsWith(" "u8))
            {
                value = value[1..];
            }

            if (field.SequenceEqual("data"u8))
            {
                data.Append(Encoding.UTF8.GetString(value)).Append('\n');
            }
            else if (field.SequenceEqual("event"u8))
            {
                eventType = Encoding.UTF8.GetString(value);
            }
            else if (field.SequenceEqual("id"u8) && !value.Contains((byte)0))
            {
                id = Encoding.UTF8.GetString(value);
            }
            else if (field.SequenceEqual("retry"u8) && IsDecimal(value))
            {
                while (value.Length > 1 && value[0] == '0')
                {
                    value = value[1..];
                }
                retry = Encoding.UTF8.GetString(value);
            }
        }

        if (frameStart < bytes.Length)
        {
            frames.Add(CreateFrame(bytes[frameStart..], null, null, null, retry));
        }
        return [.. frames];
    }

    public static byte[] Serialize(IEnumerable<SseFrame> frames)
    {
        using var output = new MemoryStream();
        foreach (var frame in frames)
        {
            output.Write(frame.Base64 ?? Encoding.UTF8.GetBytes(frame.Wire!));
        }
        return output.ToArray();
    }

    private static bool IsDecimal(ReadOnlySpan<byte> value) =>
        !value.IsEmpty && value.IndexOfAnyExceptInRange((byte)'0', (byte)'9') == -1;

    private static SseFrame CreateFrame(ReadOnlySpan<byte> wire, string? eventType, string? data, string? id, string? retry)
    {
        try
        {
            return new SseFrame(StrictUtf8.GetString(wire), null, eventType, data, id, retry);
        }
        catch (DecoderFallbackException)
        {
            return new SseFrame(null, wire.ToArray(), eventType, data, id, retry);
        }
    }
}

internal static class NdjsonCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static NdjsonLine[] Parse(ReadOnlySpan<byte> bytes)
    {
        var lines = new List<NdjsonLine>();
        while (!bytes.IsEmpty)
        {
            int lf = bytes.IndexOf((byte)'\n');
            if (lf < 0)
            {
                throw new JsonException("NDJSON records must end with LF.");
            }

            var line = bytes[..lf];
            int delimiterLength = 1;
            if (line.EndsWith("\r"u8))
            {
                line = line[..^1];
                delimiterLength++;
            }
            if (line.Contains((byte)'\r'))
            {
                throw new JsonException("An NDJSON record cannot contain a literal CR.");
            }

            string wire;
            try
            {
                wire = StrictUtf8.GetString(bytes[..(lf + 1)]);
            }
            catch (DecoderFallbackException error)
            {
                throw new JsonException("NDJSON must be UTF-8.", error);
            }

            JsonElement json = line.IsEmpty ? default : CassetteBody.ParseJson(wire.AsSpan(0, wire.Length - delimiterLength));
            lines.Add(new NdjsonLine(wire, json));
            bytes = bytes[(lf + 1)..];
        }
        return [.. lines];
    }

    public static byte[] Serialize(IEnumerable<NdjsonLine> lines)
    {
        using var output = new MemoryStream();
        foreach (var line in lines)
        {
            output.Write(Encoding.UTF8.GetBytes(line.Wire));
        }
        return output.ToArray();
    }
}
