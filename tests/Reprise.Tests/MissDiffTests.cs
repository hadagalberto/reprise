using System.Text;
using Xunit;

namespace Reprise.Tests;

public sealed class MissDiffTests
{
    private const string Address = "https://api.example.test/v1/chat/completions";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // LLM requests repeat a long prompt, so a body preview that starts at the first byte shows two
    // identical prefixes. The miss must locate the first difference. Paths use the RFC 9535 §2.7
    // normalized path syntax: https://www.rfc-editor.org/rfc/rfc9535.html#section-2.7
    private static string Chat(string last, string user = "first-user", string model = "m") =>
        "{\"model\":\"" + model + "\",\"user\":\"" + user + "\",\"messages\":[{\"role\":\"system\",\"content\":\"" + new string('x', 5000) +
        "\"},{\"role\":\"user\",\"content\":\"" + last + "\"}]}";

    [Fact]
    public async Task ReportsTheFirstDifferingJsonPathBeyondThePreview()
    {
        var miss = await Miss(Chat("alpha"), Chat("beta"), "application/json");
        Assert.Contains("first body difference at $['messages'][1]['content']", miss, StringComparison.Ordinal);
        Assert.Contains("- \"alpha\"", miss, StringComparison.Ordinal);
        Assert.Contains("+ \"beta\"", miss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowsAWindowAroundADifferenceInsideALongString()
    {
        // Offsets count from zero. The strings share 4990 characters.
        string recorded = new string('x', 4990) + "alpha-tail";
        string actual = new string('x', 4990) + "omega-tail";
        var miss = await Miss(Chat(recorded), Chat(actual), "application/json");
        Assert.Contains("first body difference at $['messages'][1]['content'], character offset 4990", miss, StringComparison.Ordinal);
        Assert.Contains("alpha-tail", miss, StringComparison.Ordinal);
        Assert.Contains("omega-tail", miss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsMissingMembersAndArrayLengths()
    {
        var missing = await Miss("{\"a\":1,\"b\":2}", "{\"a\":1}", "application/json");
        Assert.Contains("first body difference at $['b']: present only in the recorded request", missing, StringComparison.Ordinal);
        var added = await Miss("{\"a\":[1]}", "{\"a\":[1,2]}", "application/json");
        Assert.Contains("first body difference at $['a']: recorded 1 item, actual 2 items", added, StringComparison.Ordinal);
        var kind = await Miss("{\"a\":1}", "{\"a\":\"1\"}", "application/json");
        Assert.Contains("first body difference at $['a']", kind, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IgnoresFieldsThatTheProfileExcludesFromMatching()
    {
        // OpenAI documents "user" as an end-user identifier, which the OpenAI profile ignores.
        // https://platform.openai.com/docs/api-reference/chat/create
        const string recorded = """{"user":"synthetic-recipient-first","model":"same"}""";
        const string actual = """{"user":"synthetic-recipient-second","model":"other"}""";
        var miss = await Miss(recorded, actual, "application/json", ProviderProfile.OpenAI);
        Assert.Contains("first body difference at $['model']", miss, StringComparison.Ordinal);
        Assert.DoesNotContain("$['user']", miss, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-recipient-", miss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiagnosticSizeDoesNotScaleWithPropertyNameLength()
    {
        // RFC 8259 §4 allows string member names without a length bound. Displaying the full
        // name would defeat the documented diagnostic bound, even for otherwise tiny values.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-4
        string name = new('x', 64 * 1024);
        var miss = await Miss($$"""{"{{name}}":1}""", $$"""{"{{name}}":2}""", "application/json");
        Assert.Contains("first body difference at", miss, StringComparison.Ordinal);
        Assert.Contains("\n- 1\n+ 2", miss, StringComparison.Ordinal);
        Assert.True(miss.Length < 4096, $"Diagnostic had {miss.Length} characters.");
    }

    [Fact]
    public async Task AChangedEarlierDuplicateMemberStillGetsADifference()
    {
        // RFC 8259 §4 warns that duplicate member handling varies. Reprise's comparator
        // distinguishes occurrences in order. Identical last values cannot erase the miss detail.
        // https://www.rfc-editor.org/rfc/rfc8259.html#section-4
        var miss = await Miss("""{"key":"first-a","key":"last"}""", """{"key":"first-b","key":"last"}""", "application/json");
        Assert.Contains("first body difference at $['key']", miss, StringComparison.Ordinal);
        Assert.Contains("\n- \"first-a\"\n+ \"first-b\"", miss, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReportsTheFirstDifferingOffsetInTextBodies()
    {
        string prefix = new string('y', 5000);
        // Offsets count from zero. The bodies share 5000 bytes.
        var miss = await Miss(prefix + "A recorded ending", prefix + "B replayed ending", "text/plain");
        Assert.Contains("first body difference at byte offset 5000", miss, StringComparison.Ordinal);
        Assert.Contains("A recorded ending", miss, StringComparison.Ordinal);
        Assert.Contains("B replayed ending", miss, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json")]
    public async Task EscapesTerminalControlsInMissDiagnostics(string mediaType)
    {
        // ECMA-48 §5.4 defines both ESC-[ and C1 CSI as terminal command introducers.
        // https://ecma-international.org/publications-and-standards/standards/ecma-48/
        bool json = mediaType == "application/json";
        string recorded = json ? """{"\u001b[2J\u009b2J":1}""" : "hello\u001b[2J\u009b2J";
        string actual = json ? """{"\u001b[2J\u009b2J":2}""" : "world";
        string miss = await Miss(recorded, actual, mediaType);
        Assert.DoesNotContain('\u001b', miss);
        Assert.DoesNotContain('\u009b', miss);
        Assert.Contains(@"\u001", miss, StringComparison.Ordinal);
        Assert.Contains("2J", miss, StringComparison.Ordinal);
    }

    private static async Task<string> Miss(string recorded, string actual, string media, ProviderProfile profile = ProviderProfile.None)
    {
        using var cassette = new TestCassette();
        using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Record, Profile = profile })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) => Task.FromResult(HandlerTests.Reply("ok"))),
        }))
        {
            using var response = await record.PostAsync(new Uri(Address), new StringContent(recorded, Encoding.UTF8, media), Token);
        }
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay, Profile = profile }));
        var error = await Assert.ThrowsAsync<CassetteMissException>(() =>
            replay.PostAsync(new Uri(Address), new StringContent(actual, Encoding.UTF8, media), Token));
        return error.Message;
    }
}
