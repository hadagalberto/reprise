namespace Reprise;

/// <summary>Records or replays HTTP exchanges using one cassette per handler session.</summary>
public sealed class RepriseHandler : DelegatingHandler
{
    private readonly Lock gate = new();
    private readonly string path;
    private readonly RepriseMode mode;
    private readonly bool anyOrder;
    private readonly bool failOnCi;
    private readonly ProviderProfile profile;
    private readonly Redactor redactor;
    private readonly TimeProvider clock;
    private readonly bool recordTiming;
    private readonly ReplayTiming replayTiming;
    private readonly DefaultRequestMatcher defaultMatcher;
    private readonly IRequestMatcher matcher;
    private readonly CassetteExchange[] existing;
    private readonly RequestSnapshot[] recordedRequests;
    private readonly bool[] consumed;
    private readonly SortedDictionary<(int Position, long Reservation), CassetteExchange> recordings = [];
    private int nextReplay;
    private long nextRecording;
    private volatile bool disposed;

    /// <summary>Starts a cassette session and reads the cassette in Replay and Auto modes.</summary>
    public RepriseHandler(string cassettePath, RepriseOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cassettePath);
        path = Path.GetFullPath(cassettePath);
        options ??= new RepriseOptions();
        mode = ResolveMode(options.Mode);
        anyOrder = options.AnyOrder;
        failOnCi = options.FailOnCi && string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        if (!Enum.IsDefined(options.Profile))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown provider profile.");
        }
        ArgumentNullException.ThrowIfNull(options.Redaction);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        redactor = new Redactor(options.Redaction);
        profile = options.Profile;
        clock = options.TimeProvider;
        recordTiming = options.RecordTiming;
        replayTiming = options.ReplayTiming;
        defaultMatcher = new DefaultRequestMatcher(options.IgnoredJsonProperties, options.Profile);
        matcher = options.RequestMatcher ?? defaultMatcher;
        existing = mode is RepriseMode.Auto or RepriseMode.Replay
            ? Array.ConvertAll(CassetteStore.Read(path), ProtectExisting) : [];
        recordedRequests = Array.ConvertAll(existing, exchange => exchange.Request.Snapshot());
        consumed = new bool[existing.Length];
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == RepriseMode.Passthrough)
        {
            EnsureInnerHandler();
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        long reservation = ReserveRecording();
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
        return RecordResponse(captured, response, (position, reservation));
    }

    /// <inheritdoc/>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (mode == RepriseMode.Passthrough)
        {
            EnsureInnerHandler();
            return base.Send(request, cancellationToken);
        }

        long reservation = ReserveRecording();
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
            CassetteHttp.ApplyHeaders(CassetteHttp.CaptureHeaders(original!.Headers), copy.Headers);
            request.Content = copy;
        }
        try
        {
            EnsureInnerHandler();
            return RecordResponse(captured, base.Send(request, cancellationToken), (position, reservation));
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
        out int position)
    {
        cancellationToken.ThrowIfCancellationRequested();
        position = 0;
        if (mode == RepriseMode.Record)
        {
            return null;
        }

        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestSnapshot? closest = null;
            RequestDifference closestDifference = default;
            int until = anyOrder ? existing.Length : Math.Min(nextReplay + 1, existing.Length);
            for (int i = nextReplay; i < until; i++)
            {
                if (consumed[i])
                {
                    continue;
                }

                var recorded = recordedRequests[i];
                if (matcher.IsMatch(recorded, actual))
                {
                    var response = existing[i].Response.Replay(request, replayTiming, clock);
                    consumed[i] = true;
                    while (nextReplay < consumed.Length && consumed[nextReplay])
                    {
                        nextReplay++;
                    }
                    return response;
                }

                if (mode == RepriseMode.Replay || failOnCi)
                {
                    var difference = defaultMatcher.Compare(recorded, actual);
                    if (closest is null || difference.Distance < closestDifference.Distance)
                    {
                        closest = recorded;
                        closestDifference = difference;
                    }
                }
            }

            if (mode == RepriseMode.Replay || failOnCi)
            {
                throw RequestDiff.Miss(actual, closest, closestDifference,
                    mode == RepriseMode.Replay ? "Replay is offline." : "Auto recording is disabled on CI.");
            }
            position = anyOrder ? existing.Length : nextReplay;
            return null;
        }
    }

    private long ReserveRecording() =>
        mode == RepriseMode.Replay ? 0 : Interlocked.Increment(ref nextRecording);

    private CassetteRequest CaptureRequest(HttpRequestMessage request, byte[] bytes, out RequestSnapshot actual)
    {
        string url = redactor.Url(request.RequestUri!);
        var headers = CaptureHeaders(request.Headers);
        var contentHeaders = CassetteHttp.CaptureHeaders(request.Content?.Headers);
        byte[] safe = ProtectBody(bytes, contentHeaders);
        var contentType = CassetteHttp.GetContentType(contentHeaders);
        bool encoded = CassetteHttp.IsEncoded(contentHeaders);
        actual = new RequestSnapshot(request.Method.Method, new Uri(url, UriKind.Absolute), contentType?.MediaType,
            safe, contentType?.CharSet, encoded);
        return new CassetteRequest(request.Method.Method, url, headers, contentHeaders,
            request.Content is null ? null : CassetteBody.Capture(safe, contentType, encoded, parseStreams: true));
    }

    private HttpResponseMessage RecordResponse(CassetteRequest request, HttpResponseMessage response,
        (int Position, long Reservation) key)
    {
        var original = response.Content;
        void Commit(byte[] bytes, RecordedChunk[]? chunks)
        {
            var contentHeaders = CassetteHttp.CaptureHeaders(original.Headers);
            byte[] safe = ProtectBody(bytes, contentHeaders);
            var recorded = new CassetteResponse((int)response.StatusCode, response.Version.ToString(), response.ReasonPhrase,
                CaptureHeaders(response.Headers), contentHeaders, CaptureHeaders(response.TrailingHeaders),
                CaptureBody(safe, contentHeaders), ReferenceEquals(bytes, safe) ? chunks : null);
            lock (gate)
            {
                recordings.Add(key, new CassetteExchange(request, recorded));
                try
                {
                    CassetteStore.Write(path, MergeExchanges());
                }
                catch
                {
                    recordings.Remove(key);
                    throw;
                }
            }
        }

        if (request.Method == "HEAD" || response.StatusCode is System.Net.HttpStatusCode.NoContent or System.Net.HttpStatusCode.NotModified)
        {
            try
            {
                Commit([], null);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        else
        {
            string? mediaType = original.Headers.ContentType?.MediaType;
            bool unencoded = !CassetteHttp.IsEncoded(original.Headers);
            bool sse = unencoded && string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            bool timed = recordTiming && (sse || (unencoded && CassetteHttp.IsNdjson(mediaType)));
            bool checkChatTerminator = sse && ProviderMatching.IsChatCompletion(profile, request.Method, new Uri(request.Url, UriKind.Absolute));
            response.Content = new RecordingContent(original, Commit, timed ? clock : null, checkChatTerminator);
        }
        return response;
    }

    private CassetteExchange ProtectExisting(CassetteExchange exchange)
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

    private byte[] ProtectBody(byte[] original, Dictionary<string, string[]> headers)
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

    private Dictionary<string, string[]> CaptureHeaders(System.Net.Http.Headers.HttpHeaders headers) =>
        redactor.Headers(CassetteHttp.CaptureHeaders(headers));

    private static CassetteBody CaptureBody(byte[] bytes, Dictionary<string, string[]> headers) =>
        CassetteBody.Capture(bytes, CassetteHttp.GetContentType(headers), CassetteHttp.IsEncoded(headers), parseStreams: true);

    private CassetteExchange[] MergeExchanges()
    {
        var merged = new CassetteExchange[existing.Length + recordings.Count];
        int source = 0;
        int target = 0;
        foreach (var (key, exchange) in recordings)
        {
            while (source < key.Position)
            {
                merged[target++] = existing[source++];
            }
            merged[target++] = exchange;
        }
        existing.AsSpan(source).CopyTo(merged.AsSpan(target));
        return merged;
    }

    private void EnsureInnerHandler()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            InnerHandler ??= new HttpClientHandler();
        }
    }

    private static RepriseMode ResolveMode(RepriseMode configured)
    {
        string? value = Environment.GetEnvironmentVariable("REPRISE_MODE")?.Trim();
        if (!string.IsNullOrEmpty(value))
        {
            foreach (var name in Enum.GetNames<RepriseMode>())
            {
                if (string.Equals(name, value, StringComparison.OrdinalIgnoreCase))
                {
                    return Enum.Parse<RepriseMode>(name);
                }
            }

            throw new ArgumentException($"Invalid REPRISE_MODE '{value}'. Use Auto, Record, Replay or Passthrough.");
        }
        if (!Enum.IsDefined(configured))
        {
            throw new ArgumentOutOfRangeException(nameof(configured));
        }
        return configured;
    }
}
