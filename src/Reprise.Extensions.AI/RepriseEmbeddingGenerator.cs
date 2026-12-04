using Microsoft.Extensions.AI;

namespace Reprise.Extensions.AI;

internal sealed class RepriseEmbeddingGenerator<TInput, TEmbedding>(
    IEmbeddingGenerator<TInput, TEmbedding> inner, CassetteSession session)
    : DelegatingEmbeddingGenerator<TInput, TEmbedding>(inner) where TEmbedding : Embedding
{
    public override async Task<GeneratedEmbeddings<TEmbedding>> GenerateAsync(IEnumerable<TInput> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (session.Mode == RepriseMode.Passthrough)
        {
            return await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var request = values.ToArray();
        var exchange = AiExchange.Begin(session, "embeddings", new { Values = request, Options = options }, cancellationToken);
        if (exchange.Replay is not null)
        {
            var result = exchange.Read<EmbeddingResponse>();
            return new GeneratedEmbeddings<TEmbedding>(result.Embeddings) { Usage = result.Usage, AdditionalProperties = result.AdditionalProperties };
        }
        var response = await base.GenerateAsync(request, options, cancellationToken).ConfigureAwait(false);
        // GeneratedEmbeddings serializes as a collection, which would discard its usage and metadata.
        exchange.Commit(AiExchange.Serialize(new EmbeddingResponse([.. response], response.Usage, response.AdditionalProperties)),
            "application/json", null, cancellationToken);
        return response;
    }

    private sealed record EmbeddingResponse(TEmbedding[] Embeddings, UsageDetails? Usage, AdditionalPropertiesDictionary? AdditionalProperties);
}
