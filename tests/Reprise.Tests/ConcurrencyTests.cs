using System.Globalization;
using Xunit;

namespace Reprise.Tests;

public sealed class ConcurrencyTests
{
    [Fact]
    public async Task RecordingSessionsAtDifferentPathsStayIndependent()
    {
        var token = TestContext.Current.CancellationToken;
        using var first = new TestCassette();
        using var second = new TestCassette();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstWriter = HandlerTests.Create(first, RepriseMode.Record, async (_, cancellation) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            return HandlerTests.Reply("first provider");
        });
        using var secondWriter = HandlerTests.Create(second, RepriseMode.Record,
            (_, _) => Task.FromResult(HandlerTests.Reply("second provider")));

        // Both sessions use the same URL. Only the chosen cassette can distinguish them.
        Task<string> pending = HandlerTests.GetAsync(firstWriter);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.Equal("second provider", await HandlerTests.GetAsync(secondWriter));
            Assert.False(File.Exists(first.Pathname));
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal("first provider", await pending);

        using var firstReader = HandlerTests.Create(first, RepriseMode.Replay);
        using var secondReader = HandlerTests.Create(second, RepriseMode.Replay);
        Assert.Equal(["first provider", "second provider"], await Task.WhenAll(
            HandlerTests.GetAsync(firstReader), HandlerTests.GetAsync(secondReader)));
    }

    [Fact]
    public async Task ConcurrentReplayConsumesEachIdenticalRequestExactlyOnce()
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        string[] expected = Enumerable.Range(1, 16).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        int calls = 0;
        using (var writer = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply(expected[Interlocked.Increment(ref calls) - 1]))))
        {
            foreach (string value in expected)
            {
                Assert.Equal(value, await HandlerTests.GetAsync(writer));
            }
        }

        // One response per request by construction. Scheduling may assign them to different callers.
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string>[] readers = expected.Select(async _ =>
        {
            await start.Task;
            return await HandlerTests.GetAsync(replay);
        }).ToArray();
        start.SetResult();
        string[] values = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30), token);
        Assert.Equal(expected.Order(StringComparer.Ordinal), values.Order(StringComparer.Ordinal));
        await Assert.ThrowsAsync<CassetteMissException>(() => HandlerTests.GetAsync(replay));
    }

    [Fact]
    public async Task CancelledMatchLeavesTheExchangeAvailable()
    {
        using var cassette = new TestCassette();
        using (var writer = HandlerTests.Create(cassette, RepriseMode.Record, (_, _) =>
            Task.FromResult(HandlerTests.Reply("available"))))
        {
            Assert.Equal("available", await HandlerTests.GetAsync(writer));
        }
        using var firstCall = new CancellationTokenSource();
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Replay,
            RequestMatcher = new CancelOnMatch(firstCall),
        }));
        var endpoint = new Uri("https://api.example.test/v1");

        // Cancellation is requested inside the matcher, before the session can consume the result.
        // A second request with a fresh token still owns the first eligible exchange.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.GetStringAsync(endpoint, firstCall.Token));
        Assert.Equal("available", await replay.GetStringAsync(endpoint, TestContext.Current.CancellationToken));
    }

    private sealed class CancelOnMatch(CancellationTokenSource firstCall) : IRequestMatcher
    {
        public bool IsMatch(RequestSnapshot recorded, RequestSnapshot actual)
        {
            firstCall.Cancel();
            return recorded.Url == actual.Url;
        }
    }
}
