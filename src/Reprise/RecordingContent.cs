using System.Net;

namespace Reprise;

internal sealed class RecordingContent : HttpContent
{
    private readonly HttpContent original;
    private readonly Action<byte[], RecordedChunk[]?> commit;
    private readonly TimeProvider? clock;
    private readonly bool checkChatTerminator;
    private RecordingStream? input;

    public RecordingContent(HttpContent original, Action<byte[], RecordedChunk[]?> commit, TimeProvider? clock, bool checkChatTerminator)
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
        CreateContentReadStream(cancellationToken).CopyTo(stream);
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

    private sealed class RecordingStream(Stream original, Action<byte[], RecordedChunk[]?> commit, TimeProvider? clock, bool checkChatTerminator) : Stream
    {
        private readonly MemoryStream captured = new();
        private readonly List<RecordedChunk>? chunks = clock is null ? null : [];
        private long previousTimestamp;
        private bool recordingFinished;
        private bool disposed;

        public override bool CanRead => original.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            try
            {
                int read = original.Read(buffer);
                Capture(buffer, read);
                return read;
            }
            catch
            {
                recordingFinished = true;
                throw;
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                int read = await original.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                Capture(buffer.Span, read);
                return read;
            }
            catch
            {
                recordingFinished = true;
                throw;
            }
        }

        private void Capture(ReadOnlySpan<byte> buffer, int read)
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
            Commit();
            captured.Dispose();
        }

        private void Commit()
        {
            recordingFinished = true;
            commit(captured.ToArray(), chunks?.Count > 0 ? chunks.ToArray() : null);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                try
                {
                    // OpenAI Chat SDKs may stop at the documented terminal event without observing EOF.
                    // https://platform.openai.com/docs/api-reference/chat/create
                    if (!recordingFinished && checkChatTerminator &&
                        SseCodec.Parse(captured.GetBuffer().AsSpan(0, (int)captured.Length)).LastOrDefault()
                            is { Base64: null, Event: "message", Data: "[DONE]" })
                    {
                        Commit();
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
