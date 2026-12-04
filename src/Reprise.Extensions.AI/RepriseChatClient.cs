using System.Buffers;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Reprise.Extensions.AI;

internal sealed class RepriseChatClient(IChatClient inner, CassetteSession session) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (session.Mode == RepriseMode.Passthrough)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var request = messages.ToArray();
        var exchange = AiExchange.Begin(session, "chat", ChatRequest.Capture(request, options, session.Protection), cancellationToken);
        if (exchange.Replay is not null)
        {
            return exchange.Read<ChatResponse>();
        }
        var response = await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
        exchange.Commit(AiExchange.Serialize(response), "application/json", null, cancellationToken);
        return response;
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        session.Mode == RepriseMode.Passthrough
            ? base.GetStreamingResponseAsync(messages, options, cancellationToken)
            : StreamAsync(messages, options, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(IEnumerable<ChatMessage> messages, ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = messages.ToArray();
        var exchange = AiExchange.Begin(session, "chat-stream", ChatRequest.Capture(request, options, session.Protection), cancellationToken);
        if (exchange.Replay is { } replay)
        {
            if (replay.Body is not { Kind: "ndjson", Ndjson: not null })
            {
                throw new InvalidDataException("The cassette response does not contain a typed AI stream.");
            }
            byte[] bytes = replay.Body.ToBytes(null);
            using Stream stream = session.ReplayTiming.Enabled && replay.Chunks is { } recorded
                ? new TimedReplayStream(bytes, recorded, session.ReplayTiming, session.Clock)
                : new MemoryStream(bytes, writable: false);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                yield return AiExchange.Deserialize<ChatResponseUpdate>(System.Text.Encoding.UTF8.GetBytes(line));
            }
            yield break;
        }

        var buffer = new ArrayBufferWriter<byte>();
        List<RecordedChunk>? chunks = session.RecordTiming ? [] : null;
        long previousTimestamp = 0;
        await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long timestamp = chunks is null ? 0 : session.Clock.GetTimestamp();
            byte[] json = AiExchange.Serialize(update);
            buffer.Write(json);
            buffer.Write("\n"u8);
            if (chunks is not null)
            {
                chunks.Add(new RecordedChunk(json.Length + 1, chunks.Count == 0 ? 0 :
                    Math.Max(0, session.Clock.GetElapsedTime(previousTimestamp, timestamp).Ticks)));
                previousTimestamp = timestamp;
            }
            yield return update;
        }
        exchange.Commit(buffer.WrittenSpan.ToArray(), "application/x-ndjson", chunks is { Count: > 0 } ? [.. chunks] : null,
            cancellationToken);
    }
}
