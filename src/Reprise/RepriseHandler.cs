namespace Reprise;

/// <summary>Records or replays HTTP exchanges using one cassette per handler session.</summary>
public sealed class RepriseHandler : DelegatingHandler
{
    private readonly Lock gate = new();
    private readonly string path;
    private readonly RepriseMode mode;
    private readonly bool anyOrder;
    private readonly bool failOnCi;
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
        defaultMatcher = new DefaultRequestMatcher(options.IgnoredJsonProperties);
        matcher = options.RequestMatcher ?? defaultMatcher;
        existing = mode is RepriseMode.Auto or RepriseMode.Replay ? CassetteStore.Read(path) : [];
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
        var replay = SelectReplay(request, bytes, cancellationToken, out int position);
        if (replay is not null)
        {
            return replay;
        }

        var captured = CaptureRequest(request, bytes);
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
        var replay = SelectReplay(request, bytes, cancellationToken, out int position);
        if (replay is not null)
        {
            return replay;
        }

        var captured = CaptureRequest(request, bytes);
        using var copy = original is null ? null : new ByteArrayContent(bytes);
        if (copy is not null)
        {
            CassetteHttp.ApplyHeaders(captured.ContentHeaders, copy.Headers);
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

    private HttpResponseMessage? SelectReplay(HttpRequestMessage request, byte[] body, CancellationToken cancellationToken,
        out int position)
    {
        cancellationToken.ThrowIfCancellationRequested();
        position = 0;
        if (mode == RepriseMode.Record)
        {
            return null;
        }

        var headers = request.Content?.Headers;
        var mediaType = headers?.ContentType;
        var actual = new RequestSnapshot(request.Method.Method, request.RequestUri!, mediaType?.MediaType, body,
            mediaType?.CharSet, CassetteHttp.IsEncoded(headers));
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
                    var response = existing[i].Response.Replay(request);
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

    private static CassetteRequest CaptureRequest(HttpRequestMessage request, byte[] body) =>
        new(request.Method.Method, request.RequestUri!.AbsoluteUri, CassetteHttp.CaptureHeaders(request.Headers),
            CassetteHttp.CaptureHeaders(request.Content?.Headers),
            request.Content is null ? null : CassetteBody.Capture(body, request.Content.Headers, parseStreams: false));

    private HttpResponseMessage RecordResponse(CassetteRequest request, HttpResponseMessage response,
        (int Position, long Reservation) key)
    {
        var original = response.Content;
        void Commit(byte[] bytes)
        {
            var recorded = new CassetteResponse((int)response.StatusCode, response.Version.ToString(), response.ReasonPhrase,
                CassetteHttp.CaptureHeaders(response.Headers), CassetteHttp.CaptureHeaders(original.Headers),
                CassetteHttp.CaptureHeaders(response.TrailingHeaders), CassetteBody.Capture(bytes, original.Headers, parseStreams: true));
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
                Commit([]);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
        else
        {
            response.Content = new RecordingContent(original, Commit);
        }
        return response;
    }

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
