namespace Reprise;

/// <summary>Controls when a handler replays or sends a request.</summary>
public enum RepriseMode
{
    /// <summary>Replay available exchanges and send misses when allowed.</summary>
    Auto,
    /// <summary>Send every request and replace the previous cassette on the first completed recording.</summary>
    Record,
    /// <summary>Serve recorded responses without invoking the inner handler.</summary>
    Replay,
    /// <summary>Forward requests without reading or writing a cassette.</summary>
    Passthrough,
}

/// <summary>Configures a cassette session.</summary>
public sealed class RepriseOptions
{
    /// <summary>Gets the mode used when REPRISE_MODE is unset.</summary>
    public RepriseMode Mode { get; init; }

    /// <summary>Gets whether exchanges can replay out of cassette order.</summary>
    public bool AnyOrder { get; init; }

    /// <summary>Gets whether Auto misses throw when CI is true.</summary>
    public bool FailOnCi { get; init; } = true;

    /// <summary>Gets the case-sensitive top-level JSON property names ignored by the default matcher.</summary>
    public IReadOnlyCollection<string> IgnoredJsonProperties { get; init; } = [];

    /// <summary>Gets a matcher that replaces the default request comparison.</summary>
    public IRequestMatcher? RequestMatcher { get; init; }

    /// <summary>Gets the provider-specific matching policy.</summary>
    public ProviderProfile Profile { get; init; }

    /// <summary>Gets additional redaction rules for this session.</summary>
    public RedactionOptions Redaction { get; init; } = new();

    /// <summary>Gets whether to save timing for SSE and NDJSON reads.</summary>
    public bool RecordTiming { get; init; }

    /// <summary>Gets the delay policy for replaying timed streams.</summary>
    public ReplayTiming ReplayTiming { get; init; }

    /// <summary>Gets the clock used for recording and replaying timing.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>Configures additional rules applied before recording or matching.</summary>
public sealed class RedactionOptions
{
    /// <summary>Gets extra HTTP header names to remove, compared without regard to case.</summary>
    public IReadOnlyCollection<string> HeaderNames { get; init; } = [];

    /// <summary>Gets extra query and form field names whose values are redacted, compared without regard to case.</summary>
    public IReadOnlyCollection<string> QueryKeys { get; init; } = [];

    /// <summary>Gets absolute JSONPath expressions selecting values to redact.</summary>
    public IReadOnlyCollection<string> BodyJsonPaths { get; init; } = [];

    /// <summary>Gets .NET regular expression patterns whose matches in bodies are redacted.</summary>
    public IReadOnlyCollection<string> BodyRegexPatterns { get; init; } = [];
}

/// <summary>Decides whether two requests represent the same exchange.</summary>
public interface IRequestMatcher
{
    /// <summary>Compares a recorded request and the current request.</summary>
    bool IsMatch(RequestSnapshot recorded, RequestSnapshot actual);
}

/// <summary>Provides the request details used for matching.</summary>
public sealed class RequestSnapshot
{
    internal RequestSnapshot(string method, Uri url, string? mediaType, ReadOnlyMemory<byte> body,
        string? charset = null, bool isContentEncoded = false)
    {
        Method = method;
        Url = url;
        MediaType = mediaType;
        Body = body;
        Charset = charset;
        IsContentEncoded = isContentEncoded;
    }

    /// <summary>Gets the case-sensitive HTTP method.</summary>
    public string Method { get; }
    /// <summary>Gets the absolute request URI after redaction.</summary>
    public Uri Url { get; }
    /// <summary>Gets the declared media type without parameters, if supplied.</summary>
    public string? MediaType { get; }
    /// <summary>Gets the redacted body. Recorded JSON may have different formatting from the original.</summary>
    public ReadOnlyMemory<byte> Body { get; }
    internal string? Charset { get; }
    internal bool IsContentEncoded { get; }
}

/// <summary>Reports an offline request with no eligible recorded exchange.</summary>
public sealed class CassetteMissException : InvalidOperationException
{
    /// <inheritdoc/>
    public CassetteMissException()
    {
    }

    /// <inheritdoc/>
    public CassetteMissException(string message) : base(message)
    {
    }

    /// <inheritdoc/>
    public CassetteMissException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
