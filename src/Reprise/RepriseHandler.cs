namespace Reprise;

/// <summary>Records or replays HTTP exchanges using one cassette per handler session.</summary>
public sealed class RepriseHandler : DelegatingHandler
{
    private readonly Lock gate = new();
    private readonly CassetteSession session;
    private volatile bool disposed;

    /// <summary>Starts a cassette session and reads the cassette in Replay and Auto modes.</summary>
    public RepriseHandler(string cassettePath, RepriseOptions? options = null)
        : this(cassettePath, options, null)
    {
    }

    internal RepriseHandler(string cassettePath, RepriseOptions? options, Action<CassetteMissException>? onMiss)
    {
        session = new CassetteSession(cassettePath, options, onMiss);
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (session.Mode == RepriseMode.Passthrough)
        {
            EnsureInnerHandler();
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        long reservation = session.ReserveRecording();
        var content = request.Content;
        byte[] bytes = content is null ? [] : await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var captured = CaptureRequest(request, bytes, out var actual);
        var replay = SelectReplay(request, actual, cancellationToken, out int position);
        if (replay is not null)
        {
            return replay;
        }

        EnsureInnerHandler();
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return RecordResponse(captured, response, (position, reservation), cancellationToken);
    }

    /// <inheritdoc/>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (session.Mode == RepriseMode.Passthrough)
        {
            EnsureInnerHandler();
            return base.Send(request, cancellationToken);
        }

        long reservation = session.ReserveRecording();
        var original = request.Content;
        using var buffer = new MemoryStream();
        original?.CopyTo(buffer, null, cancellationToken);
        byte[] bytes = buffer.ToArray();
        var captured = CaptureRequest(request, bytes, out var actual);
        var replay = SelectReplay(request, actual, cancellationToken, out int position);
        if (replay is not null)
        {
            return replay;
        }

        using var copy = original is null ? null : new ByteArrayContent(bytes);
        if (copy is not null)
        {
            foreach (var header in original!.Headers.NonValidated)
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            request.Content = copy;
        }
        try
        {
            EnsureInnerHandler();
            return RecordResponse(captured, base.Send(request, cancellationToken), (position, reservation), cancellationToken);
        }
        finally
        {
            request.Content = original;
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        disposed = true;
        base.Dispose(disposing);
    }

    private HttpResponseMessage? SelectReplay(HttpRequestMessage request, RequestSnapshot actual, CancellationToken cancellationToken,
        out int position) =>
        session.SelectReplay(actual, cancellationToken, out position)?.Replay(request, session.ReplayTiming, session.Clock);

    private CassetteRequest CaptureRequest(HttpRequestMessage request, byte[] bytes, out RequestSnapshot actual)
    {
        string url = session.Protection.Url(request.RequestUri!);
        var headers = session.Protection.CaptureHeaders(request.Headers);
        var contentHeaders = CassetteHttp.CaptureHeaders(request.Content?.Headers);
        byte[] safe = session.Protection.ProtectBody(bytes, contentHeaders);
        var contentType = CassetteHttp.GetContentType(contentHeaders);
        bool encoded = CassetteHttp.IsEncoded(contentHeaders);
        actual = new RequestSnapshot(request.Method.Method, new Uri(url, UriKind.Absolute), contentType?.MediaType,
            safe, contentType?.CharSet, encoded);
        return new CassetteRequest(request.Method.Method, url, headers, contentHeaders,
            request.Content is null ? null : CassetteBody.Capture(safe, contentType, encoded, parseStreams: true));
    }

    private HttpResponseMessage RecordResponse(CassetteRequest request, HttpResponseMessage response,
        (int Position, long Reservation) key, CancellationToken cancellationToken)
    {
        var original = response.Content;
        void Commit(byte[] bytes, RecordedChunk[]? chunks, CancellationToken token)
        {
            var contentHeaders = CassetteHttp.CaptureHeaders(original.Headers);
            byte[] safe = session.Protection.ProtectBody(bytes, contentHeaders);
            var recorded = new CassetteResponse((int)response.StatusCode, response.Version.ToString(), response.ReasonPhrase,
                session.Protection.CaptureHeaders(response.Headers), contentHeaders, session.Protection.CaptureHeaders(response.TrailingHeaders),
                CassetteProtection.CaptureBody(safe, contentHeaders), ReferenceEquals(bytes, safe) ? chunks : null);
            session.Commit(request, recorded, key, token);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            int status = (int)response.StatusCode;
            if (request.Method == "HEAD" || status is >= 100 and < 200 || (request.Method == "CONNECT" && status is >= 200 and < 300) ||
                response.StatusCode is System.Net.HttpStatusCode.NoContent or System.Net.HttpStatusCode.ResetContent or System.Net.HttpStatusCode.NotModified)
            {
                Commit([], null, cancellationToken);
            }
            else
            {
                string? mediaType = original.Headers.ContentType?.MediaType;
                bool unencoded = !CassetteHttp.IsEncoded(original.Headers);
                bool sse = unencoded && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
                bool timed = session.RecordTiming && (sse || (unencoded && CassetteHttp.IsNdjson(mediaType)));
                bool checkChatTerminator = sse && ProviderMatching.IsChatCompletion(session.Profile, request.Method, new Uri(request.Url, UriKind.Absolute));
                response.Content = new RecordingContent(original, Commit, timed ? session.Clock : null, checkChatTerminator);
            }
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private void EnsureInnerHandler()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            InnerHandler ??= new HttpClientHandler();
        }
    }
}
