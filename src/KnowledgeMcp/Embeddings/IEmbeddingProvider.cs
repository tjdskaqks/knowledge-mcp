namespace KnowledgeMcp.Embeddings;

public interface IEmbeddingProvider
{
    int Dimensions { get; }
    Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default);
    Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default);
}
