namespace Reprise;

// A session owns the startup snapshot, replay cursor and atomic recording order for one cassette.
internal sealed class CassetteSession
{
    private readonly Lock gate = new();
    private readonly string path;
    public RepriseMode Mode { get; }
    private readonly bool anyOrder;
    private readonly bool failOnCi;
    private readonly Action<CassetteMissException>? onMiss;
    public ProviderProfile Profile { get; }
    public CassetteProtection Protection { get; }
    public TimeProvider Clock { get; }
    public bool RecordTiming { get; }
    public ReplayTiming ReplayTiming { get; }
    private readonly DefaultRequestMatcher defaultMatcher;
    private readonly IRequestMatcher matcher;
    private readonly CassetteExchange[] existing;
    private readonly RequestSnapshot[] recordedRequests;
    private readonly bool[] consumed;
    private readonly SortedDictionary<(int Position, long Reservation), CassetteExchange> recordings = [];
    private int nextReplay;
    private long nextRecording;
    public CassetteSession(string cassettePath, RepriseOptions? options, Action<CassetteMissException>? onMiss = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cassettePath);
        path = Path.GetFullPath(cassettePath);
        this.onMiss = onMiss;
        options ??= new RepriseOptions();
        Mode = ResolveMode(options.Mode);
        anyOrder = options.AnyOrder;
        failOnCi = options.FailOnCi && string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        if (!Enum.IsDefined(options.Profile))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown provider profile.");
        }
        ArgumentNullException.ThrowIfNull(options.Redaction);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        Protection = new CassetteProtection(options.Redaction);
        Profile = options.Profile;
        Clock = options.TimeProvider;
        RecordTiming = options.RecordTiming;
        ReplayTiming = options.ReplayTiming;
        defaultMatcher = new DefaultRequestMatcher(options.IgnoredJsonProperties, options.Profile);
        matcher = options.RequestMatcher ?? defaultMatcher;
        existing = Mode is RepriseMode.Auto or RepriseMode.Replay
            ? Array.ConvertAll(CassetteStore.Read(path), Protection.Exchange) : [];
        recordedRequests = Array.ConvertAll(existing, exchange => exchange.Request.Snapshot());
        consumed = new bool[existing.Length];
    }

    public CassetteResponse? SelectReplay(RequestSnapshot actual, CancellationToken cancellationToken,
        out int position)
    {
        cancellationToken.ThrowIfCancellationRequested();
        position = 0;
        if (Mode == RepriseMode.Record)
        {
            return null;
        }

        CassetteMissException miss;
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
                bool isMatch = matcher.IsMatch(recorded, actual);
                cancellationToken.ThrowIfCancellationRequested();
                if (isMatch)
                {
                    var response = existing[i].Response;
                    consumed[i] = true;
                    while (nextReplay < consumed.Length && consumed[nextReplay])
                    {
                        nextReplay++;
                    }
                    return response;
                }

                if (Mode == RepriseMode.Replay || failOnCi)
                {
                    var difference = defaultMatcher.Compare(recorded, actual);
                    if (closest is null || difference.Distance < closestDifference.Distance)
                    {
                        closest = recorded;
                        closestDifference = difference;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (Mode != RepriseMode.Replay && !failOnCi)
            {
                position = anyOrder ? existing.Length : nextReplay;
                return null;
            }
            miss = RequestDiff.Miss(actual, closest, closestDifference,
                Mode == RepriseMode.Replay ? "Replay is offline." : "Auto recording is disabled on CI.",
                defaultMatcher);
        }
        cancellationToken.ThrowIfCancellationRequested();
        onMiss?.Invoke(miss);
        throw miss;
    }

    public long ReserveRecording() =>
        Mode == RepriseMode.Replay ? 0 : Interlocked.Increment(ref nextRecording);

    public void Commit(CassetteRequest request, CassetteResponse response, (int Position, long Reservation) key,
        CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            recordings.Add(key, new CassetteExchange(request, response));
            try
            {
                CassetteStore.Write(path, MergeExchanges(), cancellationToken);
            }
            catch
            {
                recordings.Remove(key);
                throw;
            }
        }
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

            throw new ArgumentException("Invalid REPRISE_MODE. Use Auto, Record, Replay or Passthrough.");
        }
        if (!Enum.IsDefined(configured))
        {
            throw new ArgumentOutOfRangeException(nameof(configured));
        }
        return configured;
    }
}
