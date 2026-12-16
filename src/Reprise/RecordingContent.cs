using System.Buffers;
using System.Net;

namespace Reprise;

internal sealed class RecordingContent : HttpContent
{
    private readonly HttpContent original;
    private readonly Action<byte[], RecordedChunk[]?, CancellationToken> commit;
    private readonly TimeProvider? clock;
    private readonly bool checkChatTerminator;
    private RecordingStream? input;

    public RecordingContent(HttpContent original, Action<byte[], RecordedChunk[]?, CancellationToken> commit, TimeProvider? clock, bool checkChatTerminator)
    {
        this.original = original;
        this.commit = commit;
        this.clock = clock;
        this.checkChatTerminator = checkChatTerminator;
        foreach (var header in original.Headers.NonValidated)
        {
            Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        var originalLength = original.Headers.ContentLength;
        length = originalLength.GetValueOrDefault();
        return originalLength.HasValue;
    }

    protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
        input ??= new RecordingStream(original.ReadAsStream(cancellationToken), commit, clock, checkChatTerminator);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        input ??= new RecordingStream(await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), commit, clock, checkChatTerminator);

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = (RecordingStream)CreateContentReadStream(cancellationToken);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = source.Read(buffer, cancellationToken)) != 0)
            {
                stream.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var source = await CreateContentReadStreamAsync(cancellationToken).ConfigureAwait(false);
        await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                try
                {
                    input?.Dispose();
                }
                finally
                {
                    original.Dispose();
                }
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    private sealed class RecordingStream(Stream original, Action<byte[], RecordedChunk[]?, CancellationToken> commit,
        TimeProvider? clock, bool checkChatTerminator) : Stream
    {
        private readonly MemoryStream captured = new();
        private readonly List<RecordedChunk>? chunks = clock is null ? null : [];
        private long previousTimestamp;
        private int activeReads;
        private int disposed;
        private bool recordingFinished;

        public override bool CanRead => original.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer) => Read(buffer, CancellationToken.None);

        public int Read(Span<byte> buffer, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref activeReads);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = original.Read(buffer);
                cancellationToken.ThrowIfCancellationRequested();
                Capture(buffer, read, cancellationToken);
                return read;
            }
            catch
            {
                recordingFinished = true;
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activeReads);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await original.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Capture(buffer.Span, read, cancellationToken);
                return read;
            }
            catch
            {
                recordingFinished = true;
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }

        private void Capture(ReadOnlySpan<byte> buffer, int read, CancellationToken cancellationToken)
        {
            if (recordingFinished || buffer.IsEmpty)
            {
                return;
            }
            if (read != 0)
            {
                captured.Write(buffer[..read]);
                if (chunks is not null)
                {
                    long timestamp = clock!.GetTimestamp();
                    long delay = chunks.Count == 0 ? 0 : Math.Max(0, clock.GetElapsedTime(previousTimestamp, timestamp).Ticks);
                    chunks.Add(new RecordedChunk(read, delay));
                    previousTimestamp = timestamp;
                }
                return;
            }
            Commit(cancellationToken);
            captured.Dispose();
        }

        private void Commit(CancellationToken cancellationToken)
        {
            recordingFinished = true;
            commit(captured.ToArray(), chunks?.Count > 0 ? chunks.ToArray() : null, cancellationToken);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                try
                {
                    // OpenAI Chat SDKs may stop at the documented terminal event without observing EOF.
                    // https://platform.openai.com/docs/api-reference/chat/create
                    // HttpContent can dispose the stream from a cancellation callback during a read.
                    if (Volatile.Read(ref activeReads) == 0 && !recordingFinished && checkChatTerminator &&
                        SseCodec.Parse(captured.GetBuffer().AsSpan(0, (int)captured.Length)).LastOrDefault()
                            is { Base64: null, Event: "message", Data: "[DONE]" })
                    {
                        Commit(CancellationToken.None);
                    }
                }
                finally
                {
                    captured.Dispose();
                    original.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
