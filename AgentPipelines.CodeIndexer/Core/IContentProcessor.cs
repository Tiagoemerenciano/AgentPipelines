namespace AgentPipelines.CodeIndexer.Core;

public interface IContentProcessor
{
    IAsyncEnumerable<CodeChunk> ProcessAsync(string rootPath, CancellationToken cancellationToken = default);
}
