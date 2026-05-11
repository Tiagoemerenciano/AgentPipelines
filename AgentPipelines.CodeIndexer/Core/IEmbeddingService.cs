namespace AgentPipelines.CodeIndexer.Core;

public interface IEmbeddingService
{
    Task<ReadOnlyMemory<float>> GenerateAsync(string content, CancellationToken cancellationToken = default);
    
    Task<IReadOnlyList<ReadOnlyMemory<float>>> GenerateBatchAsync(
        IList<string> contents,
        CancellationToken cancellationToken = default);
}
