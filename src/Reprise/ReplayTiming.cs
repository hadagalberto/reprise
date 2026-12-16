namespace Reprise;

/// <summary>Controls the delays between recorded stream reads during replay.</summary>
public readonly struct ReplayTiming
{
    private readonly double factor;

    private ReplayTiming(double factor) => this.factor = factor;

    /// <summary>Gets immediate replay, the default.</summary>
    public static ReplayTiming None => default;

    /// <summary>Gets replay at the recorded speed.</summary>
    public static ReplayTiming Recorded => new(1);

    /// <summary>Multiplies each recorded delay by a positive, finite factor.</summary>
    public static ReplayTiming Scaled(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(factor), "The replay timing factor must be finite and positive.");
        }
        return new ReplayTiming(factor);
    }

    internal bool Enabled => factor != 0;

    internal TimeSpan GetDelay(long ticks)
    {
        if (factor == 1)
        {
            return TimeSpan.FromTicks(ticks);
        }
        double scaled = ticks * factor;
        return scaled >= long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)scaled);
    }
}

internal sealed record RecordedChunk(int Length, long DelayTicks);

internal sealed class TimedReplayStream(byte[] bytes, RecordedChunk[] chunks, ReplayTiming timing, TimeProvider clock) : Stream
{
    private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private int position;
    private int chunkIndex;
    private int readInChunk;
    private bool disposed;

    public override bool CanRead => !disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (buffer.IsEmpty || chunkIndex == chunks.Length)
        {
            return 0;
        }
        WaitAsync(CancellationToken.None).GetAwaiter().GetResult();
        return CopyChunk(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty || chunkIndex == chunks.Length)
        {
            return 0;
        }
        await WaitAsync(cancellationToken).ConfigureAwait(false);
        return CopyChunk(buffer.Span);
    }

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (readInChunk != 0)
        {
            return;
        }

        var delay = timing.GetDelay(chunks[chunkIndex].DelayTicks);
        var remaining = delay;
        if (remaining > MaxTimerDelay)
        {
            long start = clock.GetTimestamp();
            do
            {
                await Task.Delay(MaxTimerDelay, clock, cancellationToken).ConfigureAwait(false);
                remaining -= MaxTimerDelay;
                var elapsed = clock.GetElapsedTime(start);
                if (elapsed > delay - remaining)
                {
                    remaining = delay - elapsed;
                }
            }
            while (remaining > MaxTimerDelay);
        }
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private int CopyChunk(Span<byte> buffer)
    {
        int length = chunks[chunkIndex].Length;
        int count = Math.Min(buffer.Length, length - readInChunk);
        bytes.AsSpan(position, count).CopyTo(buffer);
        position += count;
        readInChunk += count;
        if (readInChunk == length)
        {
            chunkIndex++;
            readInChunk = 0;
        }
        return count;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        disposed = true;
        base.Dispose(disposing);
    }
}
