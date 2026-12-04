using System.Security.Cryptography;
using System.Text.Json;

namespace Reprise;

internal static class FrameworkIdentity
{
    public static string Name(string className, string methodName, object?[] arguments)
    {
        byte[] identity;
        try
        {
            var json = JsonSerializer.SerializeToElement<object?[]>([className, methodName, arguments]);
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
}
