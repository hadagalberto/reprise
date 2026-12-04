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
    /// <summary>Gets the absolute request URI.</summary>
    public Uri Url { get; }
    /// <summary>Gets the declared media type without parameters, if supplied.</summary>
    public string? MediaType { get; }
    /// <summary>Gets the captured body. Recorded JSON may have different formatting from the original.</summary>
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
