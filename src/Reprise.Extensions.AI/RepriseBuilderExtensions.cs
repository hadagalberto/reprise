using Microsoft.Extensions.AI;

namespace Reprise.Extensions.AI;

/// <summary>Adds Reprise to Microsoft.Extensions.AI chat pipelines.</summary>
public static class RepriseChatClientBuilderExtensions
{
    /// <summary>Records or replays chat requests and responses for each client built by the builder.</summary>
    public static ChatClientBuilder UseReprise(this ChatClientBuilder builder, string cassettePath) =>
        UseReprise(builder, cassettePath, null);

    /// <summary>Records or replays chat requests and responses using the specified cassette options.</summary>
    public static ChatClientBuilder UseReprise(this ChatClientBuilder builder, string cassettePath, RepriseOptions? options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(cassettePath);
        return builder.Use(inner => new RepriseChatClient(inner, new CassetteSession(cassettePath, options)));
    }

    /// <summary>Uses a test fixture's cassette path and miss diagnostics for chat requests.</summary>
    public static ChatClientBuilder UseReprise(this ChatClientBuilder builder, CassetteFixture cassette, RepriseOptions? options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(cassette);
        return builder.Use(inner => new RepriseChatClient(inner, new CassetteSession(cassette.Path, options, cassette.WriteMiss)));
    }
}

/// <summary>Adds Reprise to Microsoft.Extensions.AI embedding pipelines.</summary>
public static class RepriseEmbeddingGeneratorBuilderExtensions
{
    /// <summary>Records or replays embedding requests and responses for each generator built by the builder.</summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseReprise<TInput, TEmbedding>(
        this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder, string cassettePath)
        where TEmbedding : Embedding =>
        UseReprise(builder, cassettePath, null);

    /// <summary>Records or replays embedding requests and responses using the specified cassette options.</summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseReprise<TInput, TEmbedding>(
        this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder, string cassettePath, RepriseOptions? options)
        where TEmbedding : Embedding
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(cassettePath);
        return builder.Use(inner => new RepriseEmbeddingGenerator<TInput, TEmbedding>(inner, new CassetteSession(cassettePath, options)));
    }

    /// <summary>Uses a test fixture's cassette path and miss diagnostics for embedding requests.</summary>
    public static EmbeddingGeneratorBuilder<TInput, TEmbedding> UseReprise<TInput, TEmbedding>(
        this EmbeddingGeneratorBuilder<TInput, TEmbedding> builder, CassetteFixture cassette, RepriseOptions? options)
        where TEmbedding : Embedding
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(cassette);
        return builder.Use(inner => new RepriseEmbeddingGenerator<TInput, TEmbedding>(inner,
            new CassetteSession(cassette.Path, options, cassette.WriteMiss)));
    }
}
