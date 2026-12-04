using System.Net;

namespace Reprise;

internal sealed class RecordingContent : HttpContent
{
    private readonly HttpContent original;
    private readonly Action<byte[]> commit;
    private RecordingStream? input;

    public RecordingContent(HttpContent original, Action<byte[]> commit)
    {
        this.original = original;
        this.commit = commit;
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
        input ??= new RecordingStream(original.ReadAsStream(cancellationToken), commit);

    protected override Task<Stream> CreateContentReadStreamAsync() =>
        CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        input ??= new RecordingStream(await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), commit);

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
        if (disposing)
        {
            input?.Dispose();
            original.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class RecordingStream(Stream original, Action<byte[]> commit) : Stream
    {
        private readonly MemoryStream captured = new();
        private bool committed;

        public override bool CanRead => original.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = original.Read(buffer);
            Capture(buffer, read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await original.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Capture(buffer.Span, read);
            return read;
        }

        private void Capture(ReadOnlySpan<byte> buffer, int read)
        {
            if (committed || buffer.IsEmpty)
            {
                return;
            }
            if (read != 0)
            {
                captured.Write(buffer[..read]);
                return;
            }
            commit(captured.ToArray());
            committed = true;
            captured.Dispose();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                captured.Dispose();
                original.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
