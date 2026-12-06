using System.Net;
using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Reprise.Tests;

public sealed class TimingTests
{
    private static readonly Uri Endpoint = new("https://api.example.test/v1");
    private static readonly long[] DelayTicks = [0L, 400_000L, 200_000L];
    private static readonly int[] ChunkLengths = [11, 11, 11];

    // The synthetic transport advances exactly 40 and 20 ms between its successful reads.
    // A replay timer must hold the next chunk for those delays multiplied by the scale,
    // regardless of the buffer size used by the consumer.
    // https://learn.microsoft.com/en-us/dotnet/api/system.threading.tasks.task.delay
    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public async Task RecordsReadBoundariesAndScalesDelaysWithVirtualTime(double scale)
    {
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        var recordClock = new FakeTimeProvider();
        using (var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Record,
            RecordTiming = true,
            TimeProvider = recordClock,
        }))
        {
            handler.InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new TransportStream(recordClock)),
                };
                response.Content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(response);
            });
            using var record = new HttpClient(handler);
            Assert.Equal("data: one\n\ndata: two\n\ndata: end\n\n", await record.GetStringAsync(Endpoint, token));
        }

        string file = await File.ReadAllTextAsync(cassette.Pathname, token);
        var schema = JsonSchema.FromText(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "cassette.schema.json"), token));
        Assert.True(schema.Evaluate(JsonElement.Parse(file)).IsValid);
        var chunks = JsonElement.Parse(file).GetProperty("exchanges")[0].GetProperty("response").GetProperty("chunks");
        Assert.Equal(DelayTicks, chunks.EnumerateArray().Select(c => c.GetProperty("delayTicks").GetInt64()));
        Assert.Equal(ChunkLengths, chunks.EnumerateArray().Select(c => c.GetProperty("length").GetInt32()));

        var clock = new FakeTimeProvider();
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Replay,
            ReplayTiming = scale == 1 ? ReplayTiming.Recorded : ReplayTiming.Scaled(scale),
            TimeProvider = clock,
        }));
        using var reply = await replay.GetAsync(Endpoint, HttpCompletionOption.ResponseHeadersRead, token);
        using var stream = await reply.Content.ReadAsStreamAsync(token);
        var buffer = new byte[64];
        Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory(0, 2), token));
        Assert.Equal(9, await stream.ReadAsync(buffer, token));
        Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty, token));
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = stream.ReadAsync(buffer, cancelRead.Token).AsTask();
        Assert.False(cancelled.IsCompleted);
        cancelRead.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await CheckChunk("data: two\n\n"u8.ToArray(), 40);
        await CheckChunk("data: end\n\n"u8.ToArray(), 20);
        Assert.Equal(0, await stream.ReadAsync(buffer, token));

        using var immediate = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal("data: one\n\ndata: two\n\ndata: end\n\n", await immediate.GetStringAsync(Endpoint, token));

        async Task CheckChunk(byte[] expected, double milliseconds)
        {
            Task<int> pending = stream.ReadAsync(buffer, token).AsTask();
            Assert.False(pending.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds * scale - 1));
            Assert.False(pending.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(expected.Length, await pending.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(expected, buffer[..expected.Length]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void RejectsInvalidScales(double factor) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ReplayTiming.Scaled(factor));

    [Fact]
    public void RecordedSpeedDoesNotRoundStoredIntegerTicks()
    {
        // A double cannot represent every integer above 2^53. A speed of one must use
        // the original tick count, including just above that precision boundary.
        const long ticks = (1L << 53) + 1;
        Assert.Equal(ticks, ReplayTiming.Recorded.GetDelay(ticks).Ticks);
    }

    [Fact]
    public async Task TimedReplaySuppliesOneContentLength()
    {
        // RFC 9110 §8.6 defines Content-Length as one decimal byte count.
        // https://www.rfc-editor.org/rfc/rfc9110.html#section-8.6
        using var cassette = new TestCassette();
        var token = TestContext.Current.CancellationToken;
        byte[] wire = "data: one\n\n"u8.ToArray();
        using (var record = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Record,
            RecordTiming = true,
        })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var content = new ByteArrayContent(wire);
                content.Headers.ContentType = new("text/event-stream");
                content.Headers.ContentLength = 11;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }),
        }))
        {
            Assert.Equal(wire, await record.GetByteArrayAsync(Endpoint, token));
        }
        using var replay = new HttpClient(new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Replay,
            ReplayTiming = ReplayTiming.Recorded,
        }));
        using var response = await replay.GetAsync(Endpoint, HttpCompletionOption.ResponseHeadersRead, token);
        Assert.Equal(["11"], response.Content.Headers.NonValidated["Content-Length"]);
        Assert.Equal(wire, await response.Content.ReadAsByteArrayAsync(token));
    }

    [Fact]
    public async Task OneVirtualTimeAdvanceCanSatisfyAPauseBeyondTheTimerLimit()
    {
        // A .NET timer has a 4,294,967,294 ms maximum delay, shorter than 50 days.
        // Advancing a monotonic clock by the full 50 days must release the second byte.
        // https://learn.microsoft.com/dotnet/api/system.threading.tasks.task.delay
        var clock = new FakeTimeProvider();
        var pause = TimeSpan.FromDays(50);
        using var stream = new TimedReplayStream("ab"u8.ToArray(), [new(1, 0), new(1, pause.Ticks)], ReplayTiming.Recorded, clock);
        Assert.Equal('a', stream.ReadByte());
        var token = TestContext.Current.CancellationToken;
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[1];
        var pending = stream.ReadAsync(buffer, readTimeout.Token).AsTask();
        Assert.False(pending.IsCompleted);
        clock.Advance(pause);
        Assert.Equal(1, await pending);
        Assert.Equal((byte)'b', buffer[0]);
    }

    [Fact]
    public async Task SyncReadsWaitOnInjectedTimerAndRejectUseAfterDisposal()
    {
        // The next byte is released by the fake clock, and only after the first byte was consumed.
        var clock = new ObservedClock();
        using var stream = new TimedReplayStream("ab"u8.ToArray(), [new(1, 0), new(1, TimeSpan.TicksPerSecond)],
            ReplayTiming.Recorded, clock);
        Assert.Equal('a', stream.ReadByte());
        var token = TestContext.Current.CancellationToken;
        Task<int> pending = Task.Run(stream.ReadByte, token);
        await clock.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.False(pending.IsCompleted);
        clock.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal('b', await pending.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(-1, stream.ReadByte());
        stream.Dispose();
        Assert.False(stream.CanRead);
        Assert.Throws<ObjectDisposedException>(() => stream.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NdjsonTimingRequiresUnchangedWire(bool redact)
    {
        // The second JSON line starts 40 ms after the first read per the transport clock below.
        // If redaction changes the byte count, those original offsets cannot address the saved body.
        var token = TestContext.Current.CancellationToken;
        using var cassette = new TestCassette();
        const string wire = "\"secret-a\"\n\"second--\"\n";
        var clock = new FakeTimeProvider();
        using var handler = new RepriseHandler(cassette.Pathname, new RepriseOptions
        {
            Mode = RepriseMode.Record,
            RecordTiming = true,
            TimeProvider = clock,
            Redaction = new RedactionOptions { BodyRegexPatterns = redact ? ["secret-a"] : [] },
        })
        {
            InnerHandler = new HandlerTests.FakeProvider((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new TransportStream(clock, System.Text.Encoding.UTF8.GetBytes(wire))),
                };
                response.Content.Headers.ContentType = new("application/x-ndjson");
                return Task.FromResult(response);
            }),
        };
        using var client = new HttpClient(handler);
        Assert.Equal(wire, await client.GetStringAsync(Endpoint, token));
        string disk = await File.ReadAllTextAsync(cassette.Pathname, token);
        var response = JsonElement.Parse(disk).GetProperty("exchanges")[0].GetProperty("response");
        Assert.Equal(!redact, response.TryGetProperty("chunks", out var chunks));
        if (!redact)
        {
            Assert.Equal(400_000L, chunks[1].GetProperty("delayTicks").GetInt64());
        }
        using var replay = HandlerTests.Create(cassette, RepriseMode.Replay);
        Assert.Equal(redact ? "\"[REDACTED]\"\n\"second--\"\n" : wire, await replay.GetStringAsync(Endpoint, token));
    }

    [Theory]
    [InlineData("""[{"length":0,"delayTicks":0}]""")]
    [InlineData("""[{"length":1,"delayTicks":-1}]""")]
    [InlineData("""[{"length":1,"delayTicks":1}]""")]
    [InlineData("""[{"length":2,"delayTicks":0}]""")]
    [InlineData("""[]""")]
    public async Task RejectsInvalidTimingMetadata(string chunks)
    {
        // The wire is one byte and the first read has no inter-read delay.
        using var cassette = new TestCassette();
        Directory.CreateDirectory(Path.GetDirectoryName(cassette.Pathname)!);
        string file = $$$"""
            {"formatVersion":1,"exchanges":[{"request":{"method":"GET","url":"https://api.example.test/v1","headers":{},"contentHeaders":{}},"response":{"statusCode":200,"version":"1.1","reasonPhrase":null,"headers":{},"contentHeaders":{},"trailers":{},"body":{"kind":"text","text":"a"},"chunks":{{{chunks}}}}}]}
            """;
        await File.WriteAllTextAsync(cassette.Pathname, file, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => new RepriseHandler(cassette.Pathname, new RepriseOptions { Mode = RepriseMode.Replay }));
    }

    private sealed class TransportStream(FakeTimeProvider clock, byte[]? wire = null) :
        MemoryStream(wire ?? "data: one\n\ndata: two\n\ndata: end\n\n"u8.ToArray())
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            clock.Advance(TimeSpan.FromMilliseconds(Position == 11 ? 40 : 20));
            return base.ReadAsync(buffer[..Math.Min(11, buffer.Length)], cancellationToken);
        }
    }

    private sealed class ObservedClock : TimeProvider
    {
        public FakeTimeProvider Clock { get; } = new();
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Clock.CreateTimer(callback, state, dueTime, period);
            TimerCreated.SetResult();
            return timer;
        }
    }
}
