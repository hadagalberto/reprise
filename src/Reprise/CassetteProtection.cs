using System.Net.Http.Headers;

namespace Reprise;

internal sealed class CassetteProtection(RedactionOptions options)
{
    private readonly Redactor redactor = new(options);

    public string Url(Uri url) => redactor.Url(url);

    public CassetteExchange Exchange(CassetteExchange exchange)
    {
        var request = exchange.Request;
        var response = exchange.Response;
        redactor.Headers(request.Headers);
        redactor.Headers(response.Headers);
        redactor.Headers(response.Trailers);
        var requestBody = ProtectStoredBody(request.Body, request.ContentHeaders, out _);
        var responseBody = ProtectStoredBody(response.Body, response.ContentHeaders, out bool changed);
        return new CassetteExchange(
            request with { Url = redactor.Url(new Uri(request.Url, UriKind.Absolute)), Body = requestBody },
            response with { Body = responseBody!, Chunks = changed ? null : response.Chunks });
    }

    private CassetteBody? ProtectStoredBody(CassetteBody? body, Dictionary<string, string[]> headers, out bool changed)
    {
        var originalType = CassetteHttp.GetContentType(headers);
        byte[] original = body?.ToBytes(originalType?.CharSet) ?? [];
        byte[] safe = ProtectBody(original, headers);
        changed = !ReferenceEquals(original, safe);
        return body is not null && (changed || !Equals(originalType, CassetteHttp.GetContentType(headers)) ||
            (redactor.HasBodyRules && body.Kind is "sse" or "ndjson"))
            ? CaptureBody(safe, headers) : body;
    }

    public byte[] ProtectBody(byte[] original, Dictionary<string, string[]> headers)
    {
        byte[] safe = redactor.Body(original, CassetteHttp.GetContentType(headers), CassetteHttp.IsEncoded(headers));
        if (!ReferenceEquals(original, safe))
        {
            foreach (string name in headers.Keys)
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    (safe.Length == 0 && name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)))
                {
                    headers.Remove(name);
                }
            }
        }
        redactor.Headers(headers);
        return safe;
    }

    public Dictionary<string, string[]> CaptureHeaders(HttpHeaders headers) =>
        redactor.Headers(CassetteHttp.CaptureHeaders(headers));

    public Dictionary<string, string[]> ProtectHeaders(Dictionary<string, string[]> headers) => redactor.Headers(headers);

    public static CassetteBody CaptureBody(byte[] bytes, Dictionary<string, string[]> headers) =>
        CassetteBody.Capture(bytes, CassetteHttp.GetContentType(headers), CassetteHttp.IsEncoded(headers), parseStreams: true);
}
