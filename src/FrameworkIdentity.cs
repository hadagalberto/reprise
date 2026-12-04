using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reprise;

internal static class FrameworkIdentity
{
    // Test rows must name the same cassette on every machine. JSON has no number form for
    // IEEE 754 NaN and infinities (RFC 8259 section 6), so they are written as strings, and a
    // local DateTime is written as its wall-clock value instead of with the machine's UTC offset.
    private static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new PortableDateTimeConverter() },
    };

    public static string Name(string className, string methodName, object?[] arguments)
    {
        byte[] identity;
        try
        {
            var json = JsonSerializer.SerializeToElement<object?[]>([className, methodName, arguments], Options);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteCanonical(json, writer);
            }
            identity = buffer.ToArray();
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            throw new ArgumentException("Test row arguments must support JSON serialization for cassette naming.", nameof(arguments));
        }

        string readable = className + "." + methodName;
        var name = readable.AsSpan(0, Math.Min(160, readable.Length)).ToArray();
        for (int i = 0; i < name.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(name[i]) && name[i] is not ('.' or '-' or '_'))
            {
                name[i] = '_';
            }
        }
        string hash = Convert.ToHexStringLower(SHA256.HashData(identity))[..16];
        return $"test-{new string(name)}-{hash}.json";
    }

    private static void WriteCanonical(JsonElement json, Utf8JsonWriter writer)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in json.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(property.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in json.EnumerateArray())
                {
                    WriteCanonical(element, writer);
                }
                writer.WriteEndArray();
                break;
            default:
                json.WriteTo(writer);
                break;
        }
    }

    private sealed class PortableDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
        {
            if (value.Kind == DateTimeKind.Local)
            {
                string wallClock = value.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss.FFFFFFF", CultureInfo.InvariantCulture);
                writer.WriteStringValue(wallClock + " (local)");
            }
            else
            {
                writer.WriteStringValue(value);
            }
        }
    }
}
