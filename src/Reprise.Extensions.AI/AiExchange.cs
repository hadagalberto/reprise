using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Reprise.Extensions.AI;

internal readonly record struct AiExchange(CassetteSession Session, CassetteRequest Request,
    (int Position, long Reservation) Key, CassetteResponse? Replay)
{
    private static readonly JsonSerializerOptions JsonOptions = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    public static AiExchange Begin<T>(CassetteSession session, string operation, T value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long reservation = session.ReserveRecording();
        var uri = new Uri($"reprise-ai://local/{operation}", UriKind.Absolute);
        var headers = ContentHeaders("application/json");
        byte[] bytes = session.Protection.ProtectBody(Serialize(value), headers);
        var request = new CassetteRequest("POST", uri.AbsoluteUri, [], headers, CassetteProtection.CaptureBody(bytes, headers));
        var snapshot = new RequestSnapshot("POST", uri, "application/json", bytes);
        var replay = session.SelectReplay(snapshot, token, out int position);
        return new AiExchange(session, request, (position, reservation), replay);
    }

    public void Commit(byte[] bytes, string mediaType, RecordedChunk[]? chunks, CancellationToken token)
    {
        var headers = ContentHeaders(mediaType);
        byte[] safe = Session.Protection.ProtectBody(bytes, headers);
        var response = new CassetteResponse(200, "1.1", null, [], headers, [], CassetteProtection.CaptureBody(safe, headers),
            ReferenceEquals(safe, bytes) ? chunks : null);
        Session.Commit(Request, response, Key, token);
    }

    public T Read<T>() where T : class => Deserialize<T>(Replay!.Body.ToBytes(null));

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    public static T Deserialize<T>(ReadOnlySpan<byte> bytes) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ??
                throw new InvalidDataException("The cassette contains a null AI response.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The cassette response cannot be restored as the expected AI type.", error);
        }
    }

    private static Dictionary<string, string[]> ContentHeaders(string mediaType) =>
        new(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = [mediaType] };
}
