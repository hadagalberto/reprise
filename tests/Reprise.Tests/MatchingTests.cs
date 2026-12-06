using System.Globalization;
using System.Text;
using FsCheck.Xunit;
using Xunit;

namespace Reprise.Tests;

public sealed class MatchingTests
{
    // RFC 3986 §6.2 and RFC 8259 §4–5: objects are unordered, arrays are ordered.
    // Query pairs are sorted by Reprise's cassette matching contract.
    [Theory]
    [InlineData("https://API.example.test:443/a?b=2&a=1", "https://api.example.test/a?a=1&b=2", true)]
    [InlineData("http://api.example.test:80/%7ea?q=%41#local", "http://api.example.test/~a?q=A", true)]
    [InlineData("https://api.example.test:444/a", "https://api.example.test/a", false)]
    [InlineData("https://api.example.test/a%2Fb", "https://api.example.test/a/b", false)]
    [InlineData("https://api.example.test/a?q=a+b", "https://api.example.test/a?q=a%20b", false)]
    [InlineData("https://api.example.test/a?k=1&k=1", "https://api.example.test/a?k=1", false)]
    [InlineData("https://api.example.test/a?k=1&k=2", "https://api.example.test/a?k=2&k=1", true)]
    public void NormalizesUrlWithoutLosingMeaning(string left, string right, bool expected)
    {
        Assert.Equal(expected, Matches(left, right, "{}", "{}"));
    }

    // RFC 8259 §8.2 permits implementations to encounter isolated surrogate escapes with
    // unpredictable results. Reprise's opaque-body contract compares those bytes exactly.
    // https://www.rfc-editor.org/rfc/rfc8259.html#section-8.2
    [Theory]
    [InlineData("{\"a\":1,\"b\":[2,3]}", "{\"b\":[2,3],\"a\":1.0}", true)]
    [InlineData("{\"a\":1,\"b\":[2,3]}", "{\"b\":[3,2],\"a\":1}", false)]
    [InlineData("{\"a\":\"\\u03bc\"}", "{\"a\":\"μ\"}", true)]
    [InlineData("{\"a\":1}", "{\"a\":\"1\"}", false)]
    [InlineData("{\"a\":null}", "{}", false)]
    [InlineData("{oops}", "{oops}", true)]
    [InlineData("{oops}", "{ oops }", false)]
    [InlineData("\"\\uD800\"", "\"\\uD800\"", true)]
    [InlineData("\"\\uD800\"", "\"\\uD801\"", false)]
    [InlineData("{\"volatile\":1,\"a\":3}", "{\"a\":3}", true)]
    [InlineData("{\"nested\":{\"volatile\":1}}", "{\"nested\":{\"volatile\":2}}", false)]
    public void MatchesJsonOrFallsBackToExactBytes(string left, string right, bool expected)
    {
        const string url = "https://api.example.test/";
        Assert.Equal(expected, Matches(url, url, left, right));
    }

    [Fact]
    public void HttpMethodMatchingIsCaseSensitive()
    {
        // RFC 9110 §9.1: https://www.rfc-editor.org/rfc/rfc9110.html#section-9.1
        var address = new Uri("https://api.example.test/");
        var matcher = new DefaultRequestMatcher([]);
        Assert.False(matcher.IsMatch(new RequestSnapshot("query", address, null, ReadOnlyMemory<byte>.Empty),
            new RequestSnapshot("QUERY", address, null, ReadOnlyMemory<byte>.Empty)));
    }

    [Property(MaxTest = 250, Replay = "623,701")]
    public bool PermutingQueryAndObjectMembersKeepsMatching(int a, int b)
    {
        var first = a.ToString(CultureInfo.InvariantCulture);
        var second = b.ToString(CultureInfo.InvariantCulture);
        var left = $"https://api.example.test:443/?a={first}&b={second}";
        var right = $"https://API.example.test/?b={second}&a={first}";
        // Renumber one repeated value by using an extra query pair. Multiplicity is significant.
        return Matches(left, right, $$"""{"a":{{first}},"b":{{second}}}""", $$"""{"b":{{second}},"a":{{first}}}""")
            && !Matches(left, right + "&a=" + first, "{}", "{}");
    }

    private static bool Matches(string leftUrl, string rightUrl, string left, string right)
    {
        var matcher = new DefaultRequestMatcher(["volatile"]);
        return matcher.IsMatch(
            new RequestSnapshot("POST", new Uri(leftUrl), "application/json", Encoding.UTF8.GetBytes(left)),
            new RequestSnapshot("POST", new Uri(rightUrl), "application/json", Encoding.UTF8.GetBytes(right)));
    }
}
